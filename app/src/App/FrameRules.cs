using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SalesTool
{
    // 쿠팡 대표이미지 띠 문구 규칙 (frame_rules.json 에 저장, 손으로 고쳐도 됨)
    //  띠 = [쓰임새] + 상품 종류 이름 (위 유산균, 여성 멀티비타민) 또는 핵심 숫자 + 종류 (100억 유산균, 비타민D 4000IU)
    //  처음 보는 상품 종류는 시작 단어에서 이름을 뽑아 규칙에 더해 둠 (학습)
    public class FrameKind
    {
        public string Match = "";     // 상품명·시작 단어에 이 말이 있으면 이 종류
        public string Core = "";      // 띠에 쓸 종류 이름
        public string Num = "";       // 핵심 숫자 찾기 (포장 글자·상품명에서, 첫 묶음이 숫자)
        public string Head = "";      // 숫자가 있을 때 띠 문구 ({n} = 숫자). 비우면 띠는 종류 이름, 숫자는 아래 작은 글자
        public string Sub = "";       // 숫자를 아래 작은 글자로 쓸 때 ({n})
        public List<string[]> Adds = new List<string[]>();   // [상품명·포장 글자에 이 말이 있으면, 종류 이름 뒤에 붙일 말] (루테인 지아잔틴)
        public List<string[]> Alts = new List<string[]>();   // [먼저 찾을 숫자, 아래 작은 글자, 꼭 있어야 할 말(기능성), 있으면 안 쓰는 말(부원료)] (빌베리 150mg). {n} 숫자, {u} 단위
        public string Need = "";      // 이 종류로 보려면 상세·포장 글자에 꼭 있어야 할 말 (빌베리: 기능성 원료일 때만)
        public string NotIf = "";     // 이 말이 있으면 이 종류로 안 봄 (빌베리가 부원료)
        public bool Learned;          // 프로그램이 처음 보는 상품에서 배운 것
    }

    public class FrameRuleBook
    {
        public int Version;
        public List<string[]> Uses = new List<string[]>();     // [상품명에 있는 말, 띠에 쓸 말]
        public List<FrameKind> Kinds = new List<FrameKind>();
        public List<string> Never = new List<string>();        // 숫자 바로 뒤에 오면 안 쓰는 말 (투입: 넣은 수이지 보장 수가 아님)
    }

    public static class FrameRules
    {
        const int Ver = 7;   // 6: EPA·DHA 숫자 앞에 쉼표·점이 붙은 조각('1,100'이 ',100'으로 읽힘)은 안 씀
        public static string FilePath { get { return Path.Combine(Store.Dir, "frame_rules.json"); } }
        static FrameRuleBook book;
        static readonly object gate = new object();

        static FrameKind K(string match, string core, string num = "", string head = "", string sub = "")
        { return new FrameKind { Match = match, Core = core, Num = num, Head = head, Sub = sub }; }

        // 눈 건강 제품: 루테인 + 지아잔틴·아스타잔틴 같이 들었으면 이름에 함께 (루테인 지아잔틴), 빌베리가 있으면 빌베리 양을 먼저
        static FrameKind Eye(FrameKind k)
        {
            k.Adds.Add(new[] { "지아잔틴|제아잔틴", "지아잔틴" });
            k.Adds.Add(new[] { "아스타잔틴", "아스타잔틴" });
            k.Adds.Add(new[] { "빌베리", "빌베리", BilberryFn });   // 기능성 원료인 빌베리추출물은 띠 이름에도 (루테인 지아잔틴 빌베리)
            k.Alts.Add(new[] { @"빌베리[^\n\d]{0,20}(\d[\d,.]*)\s*(mg|㎎|g)\b", "빌베리 {n}{u}", BilberryFn, SubIngredient("빌베리") });
            return k;
        }

        // 빌베리는 기능성 원료(눈의 피로도 개선)로 들었을 때만 띠에 씀. 부원료로 조금 넣은 것은 안 씀
        const string BilberryFn = @"기능성\s*(원료|성분|내용)?[^\n]{0,60}빌베리|빌베리[^\n]{0,40}(기능성|눈의\s*피로)";
        static string SubIngredient(string w) { return @"부\s*원료[^\n]{0,80}" + w + "|" + w + @"[^\n]{0,6}\(\s*부\s*원료"; }   // "부원료: 빌베리", "빌베리분말(부원료)"
        static FrameKind Bilberry(FrameKind k) { k.Need = BilberryFn; k.NotIf = SubIngredient("빌베리"); return k; }

        // 기능성 확인: need 가 있으면 꼭 맞아야 하고, notIf 가 맞으면 안 됨
        public static bool Allowed(string all, string need, string notIf)
        {
            try
            {
                if (!string.IsNullOrEmpty(notIf) && Regex.IsMatch(all ?? "", notIf, RegexOptions.IgnoreCase)) return false;
                if (!string.IsNullOrEmpty(need) && !Regex.IsMatch(all ?? "", need, RegexOptions.IgnoreCase)) return false;
            }
            catch { }
            return true;
        }

        // 포장·상세 글자의 "기능성 원료: A, B" 에서 원료 이름 (추출물·분말 떼고, 마리골드 → 루테인, 헤마토코쿠스 → 아스타잔틴)
        public static List<string> Functional(string all)
        {
            var list = new List<string>();
            Action<string> add = t =>
            {
                string paren = Regex.Match(t, @"\(([^)]*)\)").Groups[1].Value;
                t = Regex.Replace(t, @"\(.*?\)|\[.*?\]", "");
                t = Regex.Replace(t, @"(복합)?(추출물|추출분말|분말|농축액|추출액|오일)$", "").Trim();
                if (Regex.IsMatch(t, "마리골드|메리골드")) t = "루테인";
                else if (t.Contains("헤마토코쿠스")) t = "아스타잔틴";
                else if (paren != "" && Regex.IsMatch(paren, "루테인|아스타잔틴|지아잔틴") && t.Length > 6) t = paren.Trim();
                t = Regex.Replace(t, @"\s+", "");
                if (t.Length >= 2 && t.Length <= 12 && !Regex.IsMatch(t, @"\d|내용|함량|원료|도움|개선|건강") && !list.Contains(t)) list.Add(t);
            };
            try
            {
                foreach (Match m in Regex.Matches(all ?? "", @"기능성\s*(?:원료|성분)\s*(?:명)?\s*[\]:：)]?\s*([^\n]{2,90})"))
                    foreach (var t in Regex.Split(Regex.Split(m.Groups[1].Value, @"기능성|부\s*원료|섭취|\s{3,}")[0], @"[,·/、+]|\s및\s"))
                        add(t.Trim());
                foreach (Match m in Regex.Matches(all ?? "", @"([가-힣A-Za-z]{2,12}?)(?:복합)?추출물[^\n]{0,30}(?:기능성|눈의\s*피로)"))
                    add(m.Groups[1].Value + "추출물");
            }
            catch { }
            return list;
        }

        // 종류 이름 만들기: 기본 이름 + 같이 든 성분 (루테인이 없으면 같이 든 성분만: 아스타잔틴)
        public static string CoreFor(FrameKind k, string text, string all = null, bool health = true)
        {
            if (k.Adds == null || k.Adds.Count == 0) return k.Core;
            var words = new List<string>();
            if (text.IndexOf(k.Core, StringComparison.OrdinalIgnoreCase) >= 0) words.Add(k.Core);
            foreach (var a in k.Adds)
                try
                {
                    string need = a.Length > 2 && health ? a[2] : null;   // 일반 식품은 기능성 확인 없이 (부원료만 빼고)   // 기능성이어야 붙는 것(빌베리)은 상세 글자 전체에서 찾음
                    if (Regex.IsMatch(need != null ? (all ?? text) : text, a[0], RegexOptions.IgnoreCase) && Allowed(all ?? text, need, SubIngredient(a[1])) && !words.Contains(a[1])) words.Add(a[1]);
                }
                catch { }   // 부원료로 든 것은 이름에 안 붙임
            if (words.Count == 0 && all != null && all != text) return CoreFor(k, all, all, health);   // 상품명에 성분 이름이 없으면 기능성 원료 글자에서 (블루베리 아이 → 아스타잔틴)
            return words.Count > 0 ? string.Join(" ", words) : k.Core;
        }

        static FrameRuleBook Defaults()
        {
            var b = new FrameRuleBook { Version = Ver };
            // [상품명에 있는 말, 띠에 쓸 말, 상세·포장 글자에 있어야 할 기능성 내용]. "대상" = 먹는 사람 말이라 건강기능식품에는 안 씀
            foreach (var u in new[] {
                new[] { "갱년기", "갱년기", @"갱년기\s*(여성|남성)?\s*의?\s*건강" }, new[] { @"위\s*(케어|건강|편|보호)", "위", @"위\s*(건강|점막)" },
                new[] { "혈당", "혈당", @"혈당\s*(상승|조절|건강|개선)|식후\s*혈당" },
                new[] { "다이어트|체지방|슬림", "다이어트", @"체지방\s*(감소|개선)" }, new[] { "기억력", "기억력", @"기억력\s*(개선|향상|에\s*도움)" },
                new[] { "인지력", "인지력", @"인지\s*(력|기능)\s*(개선|향상|에\s*도움)" },
                new[] { "면역", "면역", @"면역\s*(기능|력)?\s*(증진|개선|에\s*(필요|도움))" }, new[] { "배변", "배변", @"배변\s*활동" },
                new[] { "임산부|임신", "임산부", "대상" }, new[] { "여성|우먼|woman", "여성", "대상" }, new[] { "남성|맨즈|men", "남성", "대상" },
                new[] { "키즈|어린이|아기|베이비", "어린이", "대상" }, new[] { "시니어|실버", "시니어", "대상" } })
                b.Uses.Add(u);
            b.Never.AddRange(new[] { "투입", "투 입", "넣", "원" });   // 500억 투입 = 넣은 수(보장 수 아님), 1억원 = 돈
            b.Kinds.AddRange(new[] {
                K("유산균|프로바이오틱스|락토바실러스|비피더스|probiotic", "유산균"),   // 숫자: 보장·함유 억 CFU, 종 수 (따로 처리)
                K("크릴", "크릴오일", @"인지질\D{0,6}(\d{2})\s*%", "", "인지질 {n}%"),
                K("rTG|알티지", "rTG 오메가3", @"(?:EPA|DHA)[^\d]{0,15}(?<![\d,;])(\d[\d,]{2,})\s*mg", "", "EPA·DHA {n}mg"),
                K("오메가|omega|피쉬오일|어유", "오메가3", @"(?:EPA|DHA)[^\d]{0,15}(?<![\d,;])(\d[\d,]{2,})\s*mg", "", "EPA·DHA {n}mg"),
                K("홍화씨", "홍화씨유"), K("아마씨", "아마씨유"), K("달맞이|감마리놀렌", "감마리놀렌산"),
                K(@"비타민\s*D|vitamin\s*D", "비타민D", @"(\d[\d,]{2,})\s*IU", "비타민D {n}IU"),
                K(@"비타민\s*C|vitamin\s*C", "비타민C", @"(\d[\d,]{2,})\s*mg", "비타민C {n}mg"),
                K("멀티비타민|종합비타민|멀티 비타민", "멀티비타민", @"(\d{2})\s*종", "{n}종 멀티비타민"),
                K(@"비타민\s*B|활성비타민", "비타민B"),
                Eye(K("루테인|지아잔틴|아스타잔틴", "루테인", @"루테인\D{0,8}(\d{2})\s*mg", "", "루테인 {n}mg")),
                Bilberry(Eye(K("빌베리", "빌베리"))),
                K("밀크씨슬|밀크시슬|실리마린", "밀크씨슬", @"실리마린\D{0,8}(\d{2,3})\s*mg", "", "실리마린 {n}mg"),
                K("저분자.{0,6}콜라겐", "저분자 콜라겐", @"(\d[\d,]*)\s*(?:달톤|Da\b)", "", "{n}달톤"),
                K("콜라겐", "콜라겐", @"(\d[\d,]*)\s*(?:달톤|Da\b)", "", "{n}달톤 저분자"),
                K("홍삼", "홍삼", @"진세노사이드[^\n]{0,30}?(\d+(?:\.\d+)?)\s*mg", "", "진세노사이드 {n}mg"),
                K("프로폴리스", "프로폴리스", @"플라보노이드\D{0,10}(\d+(?:\.\d+)?)\s*mg", "", "플라보노이드 {n}mg"),
                K("코엔자임|코큐텐|Q10", "코엔자임Q10"),
                K("쏘팔메토|소팔메토", "쏘팔메토", @"로르산\D{0,8}(\d{2,3})\s*mg", "", "로르산 {n}mg"),
                K("맥주효모", "맥주효모"), K("마그네슘", "마그네슘"), K("아연", "아연"), K("철분", "철분"), K("칼슘", "칼슘"), K("엽산", "엽산"), K("비오틴", "비오틴"),
                K("글루코사민", "글루코사민"), K(@"MSM|엠에스엠", "MSM"), K("보스웰리아", "보스웰리아"), K("초록입홍합", "초록입홍합"),
                K("가르시니아", "가르시니아"), K("차전자피", "차전자피"), K("프로틴|단백질", "단백질"),
                K("흑마늘", "흑마늘"), K("석류", "석류"), K("노니", "노니"), K("스피루리나", "스피루리나"), K("클로렐라", "클로렐라"),
            });
            return b;
        }

        public static FrameRuleBook Book
        {
            get
            {
                lock (gate)
                {
                    if (book != null) return book;
                    var d = Defaults();
                    var b = File.Exists(FilePath) ? Store.Load<FrameRuleBook>(FilePath) : null;
                    if (b == null || b.Kinds == null || b.Kinds.Count == 0) b = d;
                    else if (b.Version < Ver)   // 프로그램이 새 규칙을 가져오면 기본 규칙은 새것으로, 배운 것·직접 더한 종류는 그대로 둠
                    {
                        var mine = b.Kinds.Where(x => x.Learned || !d.Kinds.Any(y => y.Core == x.Core) && x.Core != "루테인 지아잔틴").ToList();
                        b.Kinds = d.Kinds.Concat(mine).ToList();
                        b.Uses = d.Uses.Concat((b.Uses ?? new List<string[]>()).Where(x => x.Length > 1 && !d.Uses.Any(y => y[1] == x[1]))).ToList();
                        foreach (var n in d.Never) if (!b.Never.Contains(n)) b.Never.Add(n);
                        b.Version = Ver;
                    }
                    book = b;
                    try { if (!File.Exists(FilePath) || b == d || b.Version == Ver) Store.Save(FilePath, b); } catch { }
                    return book;
                }
            }
        }

        // 띠 앞말 (위·갱년기…). 건강기능식품은 상세·포장에 그 기능성 내용이 있을 때만, 먹는 사람 말(여성·어린이)은 안 씀
        public static string Use(string name, string all = "", bool health = false)
        {
            foreach (var u in Book.Uses)
                try
                {
                    if (!Regex.IsMatch(name ?? "", u[0], RegexOptions.IgnoreCase)) continue;
                    string need = u.Length > 2 ? u[2] : "";
                    if (health && need == "대상") continue;
                    if (health && need != "" && need != "대상" && !Regex.IsMatch(all ?? "", need, RegexOptions.IgnoreCase)) continue;
                    return u[1];
                }
                catch { }
            return null;
        }

        // 상품 종류. 규칙에 없으면 시작 단어에서 뽑아 배워 둠
        //  건강기능식품: 기능성 원료만 띠에. 일반 식품: 주원료나 상품 소구점 (누룽지, 결명자차, 크릴오일)
        public static FrameKind KindFor(string name, string seed, string all = "", bool health = true)
        {
            string text = (name ?? "") + " " + (seed ?? "");
            foreach (var k in Book.Kinds)
                try
                {
                    if (k.Match == "" || !Regex.IsMatch(text, k.Match, RegexOptions.IgnoreCase) || !(health ? Allowed(all, k.Need, k.NotIf) : Allowed(all, null, k.NotIf))) continue;
                    if (!health && k.Core != "유산균")   // 일반 식품은 상품 이름 꼴 그대로 (석류 → 석류즙)
                    {
                        string sd = Regex.Replace((seed ?? "").Trim(), @"\s*(캡슐|분말|정제|정|포|스틱|젤리|구미|환|병)$", "").Trim();
                        if (sd.Contains(k.Core) && sd.Length > k.Core.Length && sd.Length <= 12)
                            return new FrameKind { Match = k.Match, Core = sd, Num = k.Num, Head = k.Head, Sub = k.Sub, Alts = k.Alts };
                    }
                    return k;
                }
                catch { }
            string core = Regex.Replace((seed ?? "").Trim(), @"\s*(캡슐|분말|정제|정|포|스틱|젤리|구미|환|액|병)$", "").Trim();
            if (core == "") core = Regex.Split((name ?? "").Trim(), @"\s+").FirstOrDefault() ?? "";
            if (!health)   // 일반 식품: 시작 단어(상품 소구점) 그대로. "차"·"즙" 처럼 너무 넓은 말이면 원재료명 첫 원료를 붙임 (결명자 + 차)
            {
                if (Regex.IsMatch(core, @"^(차|티|즙|음료|분말|환|과자|간식|스낵|식품|세트|선물세트)$"))
                {
                    var r = Regex.Match(all ?? "", @"원재료\s*명?\s*(?:및\s*(?:함량|원산지))?\s*[:：]?\s*([가-힣]{2,10}?)(?:\s*\(|\s*\d|\s*,|\s*추출|\s*분말|\s*$)", RegexOptions.Multiline);
                    if (r.Success) core = r.Groups[1].Value + core;
                    else core = Regex.Split((name ?? "").Trim(), @"\s+").Where(w => w.Contains(core) && w.Length > core.Length).FirstOrDefault() ?? core;
                    return new FrameKind { Core = core };
                }
                if (core == "" || core.Length > 12) return new FrameKind { Core = core };
                var gk = new FrameKind { Match = Regex.Escape(core), Core = core, Learned = true };
                lock (gate) { Book.Kinds.Add(gk); try { Store.Save(FilePath, Book); } catch { } }
                return gk;
            }
            // 띠에는 기능성 원료만: 기능성 원료가 적혀 있으면 이름 낱말 중 기능성인 것만 남김 (빌베리 블루베리인데 블루베리가 기능성 아니면 블루베리 안 씀)
            var fn = Functional(all);
            string original = core;
            var keep = Regex.Split(core, @"\s+").Where(w => w != "" && (fn.Count > 0 ? fn.Any(f => f.Contains(w) || w.Contains(f)) : Allowed(all, null, SubIngredient(Regex.Escape(w))))).ToList();
            core = string.Join(" ", keep);
            if (core == "" && fn.Count > 0)   // 이름 낱말이 기능성이 아니면 기능성 원료 이름으로 (마리골드 → 루테인 종류)
            {
                string ft = string.Join(" ", fn);
                foreach (var k in Book.Kinds)
                    try { if (k.Match != "" && !k.Learned && Regex.IsMatch(ft, k.Match, RegexOptions.IgnoreCase) && Allowed(all, k.Need, k.NotIf)) return k; } catch { }
                return new FrameKind { Core = fn[0] };
            }
            if (core == "") return new FrameKind { Core = "" };   // 기능성인 말이 없으면 띠에 아무것도 안 씀
            if (core != original) return new FrameKind { Core = core };   // 일부만 남은 것은 배우지 않음
            // 조건이 안 맞아 빠진 종류(부원료 빌베리)는 이름에서 지우고, 배우지도 않음
            var blocked = Book.Kinds.Where(k => (!string.IsNullOrEmpty(k.Need) || !string.IsNullOrEmpty(k.NotIf)) && k.Core != "" && core.Contains(k.Core)).ToList();
            if (blocked.Count > 0)
            {
                foreach (var k in blocked) core = core.Replace(k.Core, " ");
                core = Regex.Replace(core, @"\s+", " ").Trim();
                return new FrameKind { Core = core };
            }
            if (core == "" || core.Length > 12) return new FrameKind { Core = core };
            var nk = new FrameKind { Match = Regex.Escape(core), Core = core, Learned = true };
            lock (gate) { Book.Kinds.Add(nk); try { Store.Save(FilePath, Book); } catch { } }
            return nk;
        }

        // 숫자 바로 뒤에 "투입" 같은 말이 오면 그 숫자는 안 씀
        public static bool Banned(string text, int end)
        {
            string after = text.Substring(end, Math.Min(14, text.Length - end));
            after = Regex.Replace(after, @"^\s*(마리|개|CFU|cfu|유산균|균|의|를|을)?\s*(를|을)?\s*", "");
            foreach (var n in Book.Never) if (n.Trim() != "" && after.StartsWith(n.Trim())) return true;
            string before = text.Substring(Math.Max(0, end - 30), Math.Min(30, end));
            return Regex.IsMatch(before, @"(최대|원료\s*기준|총)[^\d\n]{0,12}[\d,.()]*\s*\d[\d,]*\s*억?$");   // "최대 100억 CFU"(법 기준 문구), "총 800억"
        }
    }
}
