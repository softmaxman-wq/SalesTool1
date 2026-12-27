using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using RepImages;

namespace SalesTool
{
    // 계정(사업자)마다 다른 네이버 대표이미지 틀 (설정 [계정별 등록]의 "대표이미지 틀")
    //  비워 두면: 이 PC 상품명 번호가 0 인 PC(사장님) = 가운데 띠 / 위쪽 머리띠 / 테두리 액자,
    //            다른 PC(장 대표) = 이름표+수량 / 대각선 리본 / 좌우 나눔
    public static class FrameImages
    {
        public const string Auto = "자동";
        static readonly string[] Mine = { "가운데 띠", "위쪽 머리띠", "테두리 액자" };
        static readonly string[] Other = { "이름표+수량", "대각선 리본", "좌우 나눔" };

        public static string StyleFor(AccountPlan plan)
        {
            string s = plan.ImageFrame;
            if (string.IsNullOrWhiteSpace(s) || s == Auto)
            {
                int i; if (!int.TryParse(plan.Id, out i) || i < 1 || i > 3) i = 1;
                return (Naming.PcStyle == 0 ? Mine : Other)[i - 1];
            }
            return s;
        }

        // 네이버 스토어 대표이미지: 틀 없이 원래 사진(1개) / 원래 사진 + 1+1 표시(2개) = naver_n. 틀은 쿠팡에만
        public static string For(Job job, AccountPlan plan, int n, Action<string> log = null)
        {
            return Pipeline.NaverImagePath(job, n);
        }

        // 쿠팡 대표이미지(1~6개). 네이버와 같은 원래 상품 사진(naver_1, 라벨 글자를 바꾸지 않은 것)에 같은 계정 틀을 씌움
        //  (rep_1 은 라벨을 "유산균 캡슐" 같은 시작 단어로 바꾼 사진이라 글자 조각이 남음 → 틀에는 쓰지 않음). "기본"이거나 실패하면 원래 rep_n
        public static string ForCoupang(Job job, AccountPlan plan, int n, Action<string> log = null)
        {
            string plain = Pipeline.ImagePath(job, "naver", n); if (!File.Exists(plain)) plain = Pipeline.ImagePath(job, "rep", n);   // 기본(사진만)도 상표 그대로 사진 (예전 상품만 rep_n)
            return Build(job, plan, n, plain, new[] { Pipeline.ImagePath(job, "naver", 1), Pipeline.ImagePath(job, "rep", 1) }, "cframe", "쿠팡", log);
        }

        static readonly object gate = new object();
        static readonly DateTime Built = Fn(() => File.GetLastWriteTimeUtc(System.Reflection.Assembly.GetExecutingAssembly().Location));
        static DateTime Fn(Func<DateTime> f) { try { return f(); } catch { return DateTime.MinValue; } }   // 글꼴·GDI+를 여러 곳(화면·휴대폰·등록)에서 동시에 쓰지 않게

        // 틀 이름을 파일 이름에 넣어 두고, 원본 사진이 바뀌지 않았으면 만들어 둔 것을 다시 씀 (화면·휴대폰 미리보기와 등록이 같은 파일)
        static string Build(Job job, AccountPlan plan, int n, string plain, string[] sources, string prefix, string where, Action<string> log)
        {
            string style = StyleFor(plan);
            if (!Frames.Names.Contains(style)) style = Frames.Plain;   // 기본(사진만)도 쿠팡은 "n개" 표시를 붙여 만듦
            try
            {
                string src = sources.FirstOrDefault(File.Exists);
                if (src == null) return plain;
                string path = Path.Combine(Store.JobDir(job.Code), prefix + plan.Id + "_" + Array.IndexOf(Frames.Names, style) + "_" + n + ".jpg");
                lock (gate)
                {
                    var made = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;   // 원본 사진이나 프로그램(틀 모양)이 바뀌었으면 다시 만듦
                    if (made < File.GetLastWriteTimeUtc(src) || made < Built) Make(job, style, src, n, path);
                }
                return path;
            }
            catch (Exception ex) { if (log != null) log("#" + plan.Id + " " + where + " 대표이미지 틀 만들기 실패, 원래 사진으로 등록: " + ex.Message); return plain; }
        }

        public static List<int> NaverCounts(AccountPlan plan) { return plan.Counts(plan.NaverCounts).Where(n => n <= 2).OrderBy(n => n).ToList(); }
        public static List<int> CoupangCounts(Job job, AccountPlan plan) { return job.CoupangBanned ? new List<int>() : plan.Counts(plan.CoupangCounts).OrderBy(n => n).ToList(); }

        public static void Make(Job job, string style, string srcFile, int n, string outFile)
        {
            var info = Info(job);
            using (var src = new Bitmap(srcFile))
            using (var cut = Frames.Cutout(src))
            using (var bmp = Frames.Render(style, cut, info, n))
            {
                var enc = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid);
                var q = new EncoderParameters(1); q.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 93L);
                bmp.Save(outFile, enc, q);
            }
        }

        static readonly string[] Countries = { "캐나다", "미국", "독일", "호주", "뉴질랜드", "일본", "덴마크", "이탈리아", "스위스", "프랑스", "영국", "노르웨이", "스페인", "벨기에", "네덜란드" };
        static readonly Dictionary<string, string> English = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        { { "canada", "캐나다" }, { "usa", "미국" }, { "u.s.a", "미국" }, { "germany", "독일" }, { "australia", "호주" }, { "new zealand", "뉴질랜드" }, { "japan", "일본" },
          { "denmark", "덴마크" }, { "italy", "이탈리아" }, { "switzerland", "스위스" }, { "france", "프랑스" }, { "norway", "노르웨이" }, { "spain", "스페인" } };

        // 유산균 억 숫자: "보장·함유·CFU"가 붙은 수만 (가장 많이 나온 것). "500억 투입"은 넣은 수라 안 씀.
        //  보장 수가 안 보이면 상품명의 수 (투입이 아닐 때만). 그래도 없으면 숫자 안 씀
        internal static string Billion(string name, string rep, string ocr)
        {
            var found = new List<int>();
            foreach (var t in new[] { rep, ocr, name })
                foreach (Match x in Regex.Matches(t, @"(?<![\d~∼,.-])([1-9]\d{0,2}(?:,\d{3})?)\s*억(?!\s*[~∼-])"))
                {
                    int end = x.Index + x.Length;
                    if (FrameRules.Banned(t, end)) continue;
                    string after = t.Substring(end, Math.Min(20, t.Length - end));
                    if (Regex.IsMatch(after, @"^\s*(?:\)\s*)?(?:CFU|cfu|\(?FU|CFIJ|C\s*F\s*U|마리|개|균|의)?\s*(?:유산균\s*)?(?:수\s*)?(?:이상\s*)?(?:생균\s*)?(?:수가\s*|가\s*|를\s*|을\s*)?(?:보장|보증|함유|CFU|cfu)"))
                        found.Add(int.Parse(x.Groups[1].Value.Replace(",", "")));
                }
            found.RemoveAll(v => v < 10);   // 1억 CFU 같은 최소 기준 수는 안 씀
            if (found.Count > 0) return found.GroupBy(v => v).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).First().Key.ToString("#,0") + "억";
            foreach (Match x in Regex.Matches(name, @"(?<![\d~∼,.-])([1-9]\d{0,2}(?:,\d{3})?)\s*억"))
                if (!FrameRules.Banned(name, x.Index + x.Length) && int.Parse(x.Groups[1].Value.Replace(",", "")) >= 10) return int.Parse(x.Groups[1].Value.Replace(",", "")).ToString("#,0") + "억";
            return null;
        }

        // EPA 와 DHA 의 합(mg). "합 1,200mg"·"EPA+DHA 1,200mg" 처럼 합으로 적힌 수와 "EPA 860mg · DHA 340mg" 을 더한 수 중 가장 많이 나온 것.
        //  하나의 양만 보이면 0 (띠에 숫자를 안 씀)
        internal static int OmegaSum(string text)
        {
            string t = Regex.Replace(text ?? "", @"(?<![\d.,;])(\d)\s?[,.]\s?(\d{3})(?![\d.])", "$1$2");   // 1 ,200 · 1.200 → 1200
            const string mg = @"(?<![\d,.;~∼])(\d{3,4})\s*(?:mg|㎎)";
            var strong = new List<int>(); var weak = new List<int>();
            foreach (Match m in Regex.Matches(t, @"(?:EPA|DHA)[^\d]{0,8}?(?:DHA|EPA)(?:21)?([^\d]{0,25})" + mg, RegexOptions.IgnoreCase))
            {
                string mid = Regex.Replace(m.Groups[1].Value, @"\s+", "");
                if (Regex.IsMatch(mid, "EPA|DHA|비타민|캡슐|VITAMIN", RegexOptions.IgnoreCase)) continue;
                if (mid.Contains("합") || Regex.IsMatch(mid, @"^[^\p{L}]*$")) strong.Add(int.Parse(m.Groups[2].Value));
                else if (Regex.IsMatch(mid, @"^[^\p{L}]*함유유지[^\p{L}]*$")) weak.Add(int.Parse(m.Groups[2].Value));
            }
            foreach (var p in new[] { new[] { "EPA", "DHA" }, new[] { "DHA", "EPA" } })
                foreach (Match m in Regex.Matches(t, p[0] + @"[^\d\p{L}]{0,6}(\d{2,4})\s*(?:mg|㎎)(?:[^\d\p{L}]|VITAMIN){0,8}" + p[1] + @"[^\d\p{L}]{0,6}(\d{2,4})\s*(?:mg|㎎)", RegexOptions.IgnoreCase))
                    strong.Add(int.Parse(m.Groups[1].Value) + int.Parse(m.Groups[2].Value));
            foreach (var l in new[] { strong, weak })
            {
                var ok = l.Where(v => v >= 200 && v <= 3000).GroupBy(v => v).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).FirstOrDefault();
                if (ok != null) return ok.Key;
            }
            return 0;
        }

        // 시작 단어가 상품명 맨 앞 낱말(브랜드 자리, 예: "네츄럴메이드 플랙씨드앤햄프씨드")과 같으면 띠에 브랜드가 들어가므로
        //  상품 종류 말(TypeWord)로 바꿈. 종류 말이 없으면 상품명 두 번째 낱말에서 숫자·단위를 뗀 것 (5181)
        public static string NotBrand(string name, string seed, string typeWord)
        {
            var words = Regex.Split((name ?? "").Trim(), @"\s+").Where(w => w != "").ToList();
            string core = Regex.Replace(seed ?? "", @"\s*(캡슐|분말|정제|정|포|스틱|젤리|구미|환|액|병)$", "").Trim();
            if (words.Count < 2 || core == "" || core.Contains(" ")) return seed;
            if (!string.Equals(words[0], core, StringComparison.OrdinalIgnoreCase)) return seed;
            string t = (typeWord ?? "").Trim();
            if (t == "" || string.Equals(t, core, StringComparison.OrdinalIgnoreCase))
                t = Regex.Replace(words[1], @"[\d,.]+\s*(캡슐|정|포|알|mg|g|ml|개|병|박스|일분|회분)?.*$", "", RegexOptions.IgnoreCase).Trim();
            return t.Length >= 2 ? t : seed;
        }

        // 상품명·포장 글자·상세 글자에서 틀에 넣을 말을 뽑음 (질병·효능 말과 기간 말은 넣지 않음)
        public static FrameInfo Info(Job job)
        {
            var f = new FrameInfo();
            string name = job.Name ?? "", rep = job.RepText ?? "", ocr = job.OcrText ?? "";
            string all = name + "\n" + rep + "\n" + ocr;
            // 상품 종류 이름: "유산균 캡슐" 대신 손님이 찾는 말 (위 유산균, 갱년기 유산균, 100억 유산균, 여성 멀티비타민, 비타민D 4000IU)
            //  규칙은 frame_rules.json (처음 보는 종류는 배워서 더함)
            string seed = (job.Seed ?? "").Trim();
            seed = NotBrand(name, seed, job.TypeWord);
            var kind = FrameRules.KindFor(name, seed, all, job.Health);
            string core = FrameRules.CoreFor(kind, name + " " + rep, all, job.Health);
            bool pro = core == "유산균";
            string use = job.Health ? FrameRules.Use(name, all, true) : null;   // 일반 식품은 위·다이어트 같은 기능 말을 안 씀 (주원료만)
            string billion = pro ? Billion(name, rep, ocr) : null;
            // 여성 유산균 (v2.2.8): 포장·상세에 "여성의 질에서 유래", "질 건강", "여성 유산균"이 있으면 띠를 "여성 유산균"으로
            bool women = pro && use == null && Regex.IsMatch(all, @"여성\s*의?\s*질(?!환)|(?<![가-힣])질\s*(건강|유래|내\s*유익균)|여성\s*(전용\s*)?유산균");
            if (women) use = "여성";
            string kindNum = null;
            if (pro && !women)
                foreach (var t in new[] { name, rep })
                {
                    var k = Regex.Match(t, @"(?<!균주\s*)(\d{1,2})\s*종");   // "특허 균주 2종"은 유산균 종류 수가 아님
                    int kn; if (k.Success && int.TryParse(k.Groups[1].Value, out kn) && kn >= 2) { kindNum = kn + "종"; break; }
                }
            string numHead = null, numSub = null;
            if (!pro)   // 먼저 찾을 숫자(빌베리 150mg)부터, 없으면 기본 숫자(루테인 20mg)
            {
                var tries = (kind.Alts ?? new List<string[]>()).Where(a => FrameRules.Allowed(all, a.Length > 2 && job.Health ? a[2] : null, a.Length > 3 ? a[3] : null))
                    .Select(a => new[] { a[0], "", a[1] }).ToList();   // 빌베리는 기능성 원료일 때만 (부원료면 안 씀)
                if (kind.Num != "") tries.Add(new[] { kind.Num, kind.Head, kind.Sub });
                foreach (var tr in tries)
                {
                    if (tr[0].Contains("EPA"))   // 오메가3: EPA 하나나 DHA 하나의 양이 아니라 반드시 둘의 합 (4109 는 860mg 이 아니라 1,200mg)
                    {
                        int sum = OmegaSum(all);
                        if (sum > 0) numSub = tr[2].Replace("{n}", sum.ToString("#,0"));
                        if (numSub != null) break; else continue;
                    }
                    foreach (var t in new[] { name, rep, ocr })
                    {
                        Match k = null; try { k = Regex.Match(t, tr[0], RegexOptions.IgnoreCase); } catch { }
                        if (k == null || !k.Success || FrameRules.Banned(t, k.Index + k.Length)) continue;
                        string n = k.Groups[1].Value, unit = k.Groups.Count > 2 ? k.Groups[2].Value : "";
                        if (tr[1] != "") numHead = tr[1].Replace("{n}", n).Replace("{u}", unit); else if (tr[2] != "") numSub = tr[2].Replace("{n}", n).Replace("{u}", unit);
                        break;
                    }
                    if (numHead != null || numSub != null) break;
                }
            }
            if (core == "") use = null;   // 종류 이름이 없으면 앞말도 안 씀
            f.Head = use != null ? use + " " + core
                   : pro ? (billion != null ? billion + " " + core : kindNum != null ? kindNum + " " + core : core)
                   : numHead ?? core;

            var bigParts = new List<string>();
            if (billion != null) f.Pairs.Add(new[] { billion, "CFU 보장" });
            if (billion != null && !f.Head.StartsWith(billion)) bigParts.Add(billion);
            var kinds = Regex.Matches(all, @"(\d{1,2})\s*종(?:의)?\s*(유산균|균주|프로바이오틱스|비타민|미네랄|아미노산|복합|혼합)?").Cast<Match>()
                .Where(x => { int k; return int.TryParse(x.Groups[1].Value, out k) && k >= 2; }).OrderByDescending(x => x.Groups[2].Success).FirstOrDefault();
            if (kinds != null)
            {
                string what = !kinds.Groups[2].Success ? core : (kinds.Groups[2].Value == "혼합" || kinds.Groups[2].Value == "복합") ? kinds.Groups[2].Value + " " + core : kinds.Groups[2].Value;
                f.Pairs.Add(new[] { kinds.Groups[1].Value + "종", what });
            }
            if (kindNum != null && !f.Head.StartsWith(kindNum)) bigParts.Add(kindNum);
            foreach (var t in new[] { name, rep, ocr })
            {
                var c = Regex.Match(t, @"(\d{2,3})\s*(캡슐|정|포|스틱|구미|환|봉)(?![가-힣])");
                if (c.Success) { f.Count = c.Groups[1].Value + c.Groups[2].Value; break; }
            }
            if (f.Pairs.Count < 2 && f.Count != null) { var c = Regex.Match(f.Count, @"(\d+)(.+)"); f.Pairs.Add(new[] { c.Groups[1].Value, c.Groups[2].Value }); }
            f.Big = bigParts.Count > 0 ? string.Join(" ", bigParts) + " " + core : f.Head;
            if (!pro) f.Big = numSub ?? numHead ?? f.Head;   // 종류 이름에 없는 숫자 (갱년기 유산균 → 100억 17종 유산균)

            // 나라: "캐나다 완제품", "원산지: 미국", "Made in CANADA"
            string country = null;
            var o = Regex.Match(all, "(" + string.Join("|", Countries) + @")\s*(완제품|직수입|수입|제조|생산)");   // "영국산/해조분말" 같은 원료 원산지는 제품 원산지가 아님
            if (o.Success) country = o.Groups[1].Value;
            if (country == null) { o = Regex.Match(all, "원산지\\s*[:：]?\\s*(" + string.Join("|", Countries) + ")"); if (o.Success) country = o.Groups[1].Value; }
            if (country == null) { o = Regex.Match(all, @"made\s*in\s*(canada|u\.?s\.?a|germany|australia|new\s*zealand|japan|denmark|italy|switzerland|france|norway|spain)", RegexOptions.IgnoreCase); if (o.Success) country = English[Regex.Replace(o.Groups[1].Value, @"\s+", " ")]; }
            if (country != null)
            {
                f.Origin = country;
                f.Chips.Add(country + (Regex.IsMatch(all, country + @"\s*완제품") ? " 완제품" : Regex.IsMatch(all, country + @"\s*(직수입|수입)") ? " 직수입" : " 제조"));
            }
            if (Regex.IsMatch(all, "장용성")) f.Chips.Add("장용성 캡슐");
            else if (Regex.IsMatch(all, @"식물성\s*캡슐")) f.Chips.Add("식물성 캡슐");
            if (Regex.IsMatch(all, "동결\\s*건조")) f.Chips.Add("동결건조");
            if (Regex.IsMatch(all, @"rTG|알티지", RegexOptions.IgnoreCase)) f.Chips.Add("rTG");
            var dose = Regex.Match(all, @"(?:1일|하루)\s*(1|한|2|두)\s*(캡슐|정|포|알|스틱)");
            if (dose.Success) f.Chips.Add("하루 " + (dose.Groups[1].Value == "1" ? "한" : dose.Groups[1].Value == "2" ? "두" : dose.Groups[1].Value) + " " + dose.Groups[2].Value);
            if (f.Count != null) f.Chips.Add(f.Count);
            if (job.Health) f.Chips.Add("건강기능식품");
            f.Chips = f.Chips.Where(x => !TagClean.Disease(x) && !Regex.IsMatch(x, @"개월|일분")).Distinct().ToList();

            var u = Regex.Match(name, @"(병|통|박스|box|BOX|팩|봉|개입)");
            f.Unit = u.Success ? (u.Value.ToLowerInvariant() == "box" ? "박스" : u.Value == "개입" ? "박스" : u.Value)
                   : (job.Health || Regex.IsMatch(name + rep, "캡슐|정제")) ? "박스" : "개";
            return f;
        }
    }
}
