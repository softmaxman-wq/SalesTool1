using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SalesTool
{
    // 사장님 키워드 엑셀(키워드_품절.xlsx) 방식의 상품명 (v2.7.0)
    //  고르기: 손님이 실제로 치는 복합 검색어를 배율(상품수 ÷ 월간검색량) 낮은 순으로. 1페이지에서 쪼갠 흔한 낱말은 이름이 짧을 때만
    //  역할: 오타 · 경쟁력(원료·스펙) · 기능(고민·상황) · 대상 · 부위
    //  네이버: 공통 낱말을 한 번만 씀 (흰머리영양제+머리카락영양제+새치영양제 → 흰머리 머리카락 새치 영양제)
    //  쿠팡: 복합어 그대로, 역할별로 사업자끼리 나눠 씀. 나이대·성별 고정 나열 없음
    public static class SheetNames
    {
        public enum Role { Typo, Spec, Function, Audience, Body }
        public class Cand { public string Word; public double Ratio = double.MaxValue; public long Volume; public Role Role; public int Tier; }

        const int NaverMax = 50, NaverEnough = 30, CoupangTarget = 50, CoupangMax = 75;
        static string Key(string s) { return Regex.Replace(s ?? "", @"[^0-9A-Za-z가-힣]", "").ToLowerInvariant(); }

        static readonly Regex AudienceRe = new Regex("(청소년|수험생|학생|중[1-3]|고[1-3]|직장인|교대근무|중년|장년|노인|어르신|시니어|실버|부모님|군인|군대|px|[1-7]0대|남성|남자|여성|여자|임산부|임신|산모|산후|출산|수유|어린이|키즈|아이|유아|아기)");
        static readonly Regex BodyRe = new Regex("(눈|손|발톱|머리|모발|새치|뼈|관절|무릎|연골|치아|잇몸|두뇌|뇌|혈관|간영양|간건강|위건강|피부|피지|망막|신경|근육|다리)");
        static readonly Regex FunctionRe = new Regex("(다이어트|혈행|순환|피로|피곤|면역|기억력|집중력|생리|숙면|수면|스트레스|체지방|뱃살|술배|붓기|쾌변|숙변|배변|부스터|공복|식후|혈당|활력|정력)");
        public static Role RoleOf(string w, bool typo)
        {
            if (typo) return Role.Typo;
            string k = Key(w);
            if (AudienceRe.IsMatch(k)) return Role.Audience;
            if (Naming.IsConcern(w) || Regex.IsMatch(k, "(할때|날때|일때|올때|음식|만들기|짓기|에좋은)")) return Role.Function;
            if (BodyRe.IsMatch(k)) return Role.Body;
            return FunctionRe.IsMatch(k) ? Role.Function : Role.Spec;
        }

        // 종류 이름에 붙어도 되는 일반 말 (상품에 안 적혀 있어도 사실과 어긋나지 않음)
        public static readonly Regex GenericRest = new Regex("^(영양제|보조제|보충제|다이어트|음식|많은음식|먹는|하루한알|아침|저녁|공복|식전|식후|자기전|취침전|수험생|청소년|고[1-3]|직장인|중년|노인|부모님|군대|군대px|[2-7]0대|성인|교대근무)+$");

        // 배율 묶음: 엑셀에서 고른 말의 절반이 2.7 이하, 75%가 10 이하, 90%가 30 이하
        public static int TierOf(double ratio) { return ratio <= 3 ? 0 : ratio <= 10 ? 1 : ratio <= 30 ? 2 : ratio <= 100 ? 3 : ratio < double.MaxValue ? 5 : 4; }

        // ── 공통 낱말로 쪼개기
        static readonly string[] CommonRoots = { "영양제", "보조제", "보충제", "철분제", "다이어트", "음식", "유산균", "분말", "가루", "파우더", "캡슐", "스틱", "젤리", "오일", "추출물", "효소", "고함량", "식물성", "프리미엄", "떨림", "저림" };
        public static bool IsCommon(string key) { return CommonRoots.Contains(key); }
        const string OneLetter = "눈손발뼈간위뇌";

        public static List<string> Split(string word, IList<string> roots, HashSet<string> real, Func<string, bool> keepWhole)
        {
            foreach (var r in roots)   // 긴 것부터
            {
                if (word.Length <= r.Length) continue;
                string rest = null; bool tail = false;
                if (word.EndsWith(r, StringComparison.OrdinalIgnoreCase)) { rest = word.Substring(0, word.Length - r.Length); tail = true; }
                else if (word.StartsWith(r, StringComparison.OrdinalIgnoreCase)) rest = word.Substring(r.Length);
                if (rest == null || !(rest.Length >= 2 && Regex.IsMatch(rest, "[가-힣A-Za-z]") && !Regex.IsMatch(rest, "^[0-9]") || rest.Length == 1 && tail && OneLetter.Contains(rest))) continue;
                if (keepWhole != null && (keepWhole(rest) || keepWhole(r))) continue;
                // 뜻 없는 조각이 안 나오게: 남는 말도 실제 검색어일 때만 자름 (초등학생유산균 → 초등학+생유산균 X, 쏘팔메토 → 쏘팔+메토 X)
                if (!CommonRoots.Contains(r) && !real.Contains(Key(rest))) continue;
                var a = Split(rest, roots, real, keepWhole);
                if (tail) a.Add(r); else a.Insert(0, r);
                return a;
            }
            return new List<string> { word };
        }

        // 복합어 묶음 → 공통 낱말을 한 번만 쓴 상품명. shift = 묶음 순서를 돌림 (같은 말로 다른 상품명)
        public static string Compress(IEnumerable<string> words, IList<string> roots, HashSet<string> real, ICollection<string> whole, Func<string, bool> keepWhole, int shift)
        {
            var groups = new List<KeyValuePair<string, List<string>>>();
            foreach (var w in words)
            {
                var toks = whole.Contains(Key(w)) ? new List<string> { w } : Regex.Split(w.Trim(), @"\s+").SelectMany(x => Split(x, roots, real, keepWhole)).ToList();
                string head = toks.Last();
                int gi = groups.FindIndex(g => Key(g.Key) == Key(head));
                if (gi < 0) { groups.Add(new KeyValuePair<string, List<string>>(head, new List<string>())); gi = groups.Count - 1; }
                groups[gi].Value.AddRange(toks.Take(toks.Count - 1));
            }
            if (shift > 0 && groups.Count > 1) groups = groups.Skip(shift % groups.Count).Concat(groups.Take(shift % groups.Count)).ToList();
            var seen = new HashSet<string>(); var res = new List<string>();
            foreach (var g in groups)
            {
                var mods = g.Value;
                if (shift > 0 && mods.Count > 1) mods = Enumerable.Reverse(mods).ToList();
                foreach (var t in mods.Concat(new[] { g.Key })) if (seen.Add(Key(t))) res.Add(t);
            }
            // 다른 낱말을 이어 붙이면 되는 말은 뺌 (옥타 코사놀 옥타코사놀 → 옥타 코사놀)
            foreach (var t in res.Where(x => !whole.Contains(Key(x))).OrderByDescending(x => x.Length).ToList())
                if (res.Count > 2 && Covers(string.Join(" ", res.Where(x => x != t)), t)) res.Remove(t);
            return string.Join(" ", res);
        }

        // 그 복합어를 이 이름으로 찾을 수 있는지 (낱말을 이어 붙이면 되는지)
        public static bool Covers(string name, string word)
        {
            string k = Key(word); var toks = Regex.Split(name, @"\s+").Select(Key).Where(x => x.Length > 0).ToList();
            var ok = new bool[k.Length + 1]; ok[0] = true;
            for (int i = 0; i < k.Length; i++) if (ok[i]) foreach (var t in toks) if (string.CompareOrdinal(k, i, t, 0, t.Length) == 0 && i + t.Length <= k.Length) ok[i + t.Length] = true;
            return ok[k.Length];
        }

        static string Bag(string w) { return new string(Key(w).OrderBy(c => c).ToArray()); }   // 콤부차다이어트 = 다이어트콤부차

        // 역할별로 사업자끼리 나눔: 말이 넉넉하면 셋으로, 아니면 둘로 나누고 세 번째 사업자는 반씩 섞음
        static List<Cand> Share(List<Cand> all, int g)
        {
            int parts = all.Count(c => c.Tier <= 3) >= 30 ? 3 : 2;
            return all.GroupBy(c => c.Role).SelectMany(r => r.Where((c, i) => parts == 3 ? i % 3 == g : g < 2 ? i % 2 == g : (i / 2 + i) % 2 == 0)).ToList();
        }

        // cands: 배율 좋은 순으로 이미 거른 말. reserve: 이름이 짧을 때만 쓰는 말(배율 모름·나쁨)
        public static void Apply(Job job, List<Cand> cands, List<string> reserve, IEnumerable<string> known, HashSet<string> taken)
        {
            if (job.Names == null || string.IsNullOrEmpty(job.Seed)) return;
            string seed = Regex.Split(job.Seed.Trim(), @"\s+")[0]; if (Naming.IsSeedBrand(seed))   // 상표가 시작 단어면 그 말 대신 상품명에 있는 종류 이름(오메가3)
            {
                string leaf = (job.CatPath ?? "").Split('>').Last();
                seed = leaf.Length >= 2 && Key(job.Name).Contains(Key(leaf)) ? leaf : "";
            }
            string sk = Key(seed);
            bool pro = StoreStyle.Applies(job);
            Func<string, bool> keepWhole = rest => Naming.BannedFragments.Contains(rest) || pro && (StoreStyle.Drift(rest, job) || StoreStyle.Weak.Contains(rest));   // 체지방감소유산균: 체지방감소만 떼면 다른 카테고리
            cands = cands.GroupBy(c => Bag(c.Word)).Select(g => g.OrderBy(c => c.Tier).ThenBy(c => c.Ratio).First())
                         .OrderBy(c => c.Tier).ThenBy(c => c.Ratio).ThenByDescending(c => c.Volume).ToList();
            var whole = new HashSet<string>(cands.Where(c => c.Role == Role.Typo).Select(c => Key(c.Word))) { sk };
            var roots = CommonRoots.Concat(new[] { seed, Pipeline.CategoryCoreWord(job) }).Concat(known.Where(w => w.Length >= 3 && !whole.Contains(Key(w))))
                                   .Where(r => !string.IsNullOrEmpty(r) && r.Length >= 2 && !Regex.IsMatch(r, @"\s|^바이오틱스$|^\d")).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(r => r.Length).ToList();
            var real = new HashSet<string>(roots.Concat(known).Concat(cands.Where(c => c.Role != Role.Typo).Select(c => c.Word)).Select(Key).Where(k => k.Length >= 2 && !Naming.BannedFragments.Contains(k)));
            // 상품명·상세에 따로 적힌 말도 잘라 씀 (초임계쏘팔메토 → 초임계 쏘팔메토)
            string text = (job.Name ?? "") + " " + (job.OcrText ?? "");
            foreach (var c in cands.Where(c => c.Role != Role.Typo))
                foreach (var r in roots.Where(r => r.Length >= 3 && c.Word.Length >= r.Length + 2))
                {
                    string rest = c.Word.EndsWith(r, StringComparison.OrdinalIgnoreCase) ? c.Word.Substring(0, c.Word.Length - r.Length) : c.Word.StartsWith(r, StringComparison.OrdinalIgnoreCase) ? c.Word.Substring(r.Length) : null;
                    if (rest != null && !real.Contains(Key(rest)) && Regex.IsMatch(text, "(?<![가-힣A-Za-z0-9])" + Regex.Escape(rest) + "(?![가-힣A-Za-z0-9])")) real.Add(Key(rest));
                }
            taken = taken ?? new HashSet<string>();
            var made = new HashSet<string>();

            foreach (var key in job.Names.Keys.Where(k => Regex.IsMatch(k, @"^n\d+_1$|^c\d+$")).OrderBy(k => k).ToList())
            {
                int a = int.Parse(Regex.Match(key, @"\d+").Value), g = (a - 1 + Naming.PcStyle) % 3;   // PC마다 나눈 몫을 돌림
                var mine = Share(cands, g); var others = cands.Where(c => !mine.Contains(c)).ToList();
                if (key[0] == 'c') { string c0 = Coupang(mine, others, reserve, seed, g), c = c0; for (int t = 1; (made.Contains("c" + c) || taken.Contains(c)) && t < 14; t++) c = Rotate(c0, t); made.Add("c" + c); job.Names[key] = c; continue; }

                var use = new List<string>();
                Func<List<string>, int, string> make = (ws, sh) => Naming.LimitRepeats(Compress(ws.Any(w => Key(w).Contains(sk)) ? ws : ws.Concat(new[] { seed }), roots, real, whole, keepWhole, sh), seed);
                Func<string, bool> hasSeed = n => sk.Length == 0 || Regex.Split(n, @"\s+").Any(t => Key(t).Contains(sk)) || Covers(n, seed);
                Func<string, bool> add = w =>
                {
                    if (use.Any(u => Key(u) == Key(w))) return false;
                    var next = use.Concat(new[] { w }).ToList(); string n = make(next, 0);
                    // 50자 안이고, 새 말 때문에 앞에 넣은 말이 반복 정리로 빠지지 않을 때만
                    if (n.Length > NaverMax || !next.All(x => Covers(n, x)) || !hasSeed(n)) return false;
                    use.Add(w); return true;
                };
                var cap = new Dictionary<Role, int> { { Role.Typo, 3 }, { Role.Spec, 7 }, { Role.Function, 4 }, { Role.Audience, 3 }, { Role.Body, 4 } };
                foreach (var c in mine.OrderBy(c => c.Tier).ThenBy(c => c.Ratio)) if (cap[c.Role] > 0 && add(c.Word)) cap[c.Role]--;
                foreach (var c in others) if (make(use, 0).Length < NaverEnough && cap[c.Role] > 0 && add(c.Word)) cap[c.Role]--;
                foreach (var w in reserve) if (make(use, 0).Length < NaverEnough) add(w);
                string n1 = make(use, 0);
                for (int t = 1; (made.Contains(n1) || taken.Contains(n1)) && t < 14; t++) n1 = Rotate(make(use, 0), t);
                made.Add(n1); job.Names[key] = n1;
                string k2 = key.Substring(0, key.Length - 1) + "2";
                if (!job.Names.ContainsKey(k2)) continue;
                string n2 = make(use, 1);
                if (n2.Length > NaverMax || !hasSeed(n2) || !use.All(x => Covers(n2, x))) n2 = Rotate(n1, 1);
                for (int t = 1; made.Contains(n2) && t < 14; t++) n2 = Rotate(n1, t);
                made.Add(n2); job.Names[k2] = n2;
            }
        }

        static string Rotate(string n, int t)
        {
            var w = Regex.Split(n, @"\s+").ToList(); if (w.Count < 2) return n;
            if (t / w.Count % 2 == 1) w.Reverse();
            return string.Join(" ", w.Skip(t % w.Count).Concat(w.Take(t % w.Count)));
        }

        // 쿠팡: 오타 2 · 경쟁력 4 · 기능 2 · 대상 2 · 부위 2 (엑셀 쿠팡 시트의 칸)
        static string Coupang(List<Cand> mine, List<Cand> others, List<string> reserve, string seed, int g)
        {
            string sk = Key(seed);
            var quota = new Dictionary<Role, int> { { Role.Typo, 2 }, { Role.Spec, 4 }, { Role.Function, 2 }, { Role.Audience, 2 }, { Role.Body, 2 } };
            var picks = new List<Cand>();
            Func<int> len = () => string.Join(" ", picks.Select(c => c.Word)).Length;
            Func<Cand, bool> add = c =>
            {
                if (picks.Any(p => Key(p.Word) == Key(c.Word) || Key(p.Word).Contains(Key(c.Word)) && Key(c.Word) != sk) || len() + 1 + c.Word.Length > CoupangMax - seed.Length - 1) return false;
                picks.Add(c); return true;
            };
            foreach (var c in mine.OrderBy(c => c.Tier).ThenBy(c => c.Ratio)) if (quota[c.Role] > 0 && add(c)) quota[c.Role]--;
            foreach (var c in mine.Concat(others)) if (len() < CoupangTarget && (c.Role != Role.Typo || quota[Role.Typo] > 0) && add(c)) quota[c.Role]--;
            foreach (var w in reserve) if (len() < CoupangTarget - 15) add(new Cand { Word = w, Role = RoleOf(w, false), Tier = 9 });
            var res = picks.OrderBy(c => (int)c.Role).ThenBy(c => c.Tier).ThenBy(c => c.Ratio).Select(c => c.Word).ToList();
            if (!res.Any(w => Key(w).Contains(sk))) res.Insert(Math.Min(res.Count, picks.Count(c => c.Role == Role.Typo)), seed);
            return string.Join(" ", res.SelectMany(w => Regex.Split(w, @"\s+")).Distinct(StringComparer.OrdinalIgnoreCase));
        }
    }
}
