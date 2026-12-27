using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SalesTool
{
    // 사장님이 직접 고른 검색어 사전 (keyword_book.json, 프로그램 폴더). 원본: 키워드 엑셀(검색량·상품수·경쟁비·분류)
    //  - 같은 상품번호 묶음의 검색어: 그대로 후보에 (사장님이 이 상품에 고른 말)
    //  - 다른 상품 묶음의 검색어: 시작 단어(유산균)가 든 조합어만, 붙은 말(공복·저녁·장용성100억·가세리)이 이 상품에 맞을 때만
    //    (숫자·원료·균 이름은 이 상품 상품명·상세에 있어야 함, 시간대·일반 대상 말은 그대로)
    //  - 오타 분류: 실제 검색량이 있는 오타(가르니시아·콘드레이친)는 넣음. 해시태그 분류(살빼는약 등)는 안 씀
    //  사전 파일은 깃허브·업데이트 파일에 안 들어감 (PC마다 그 사장님 자료). 다른 사장님 PC에 복사하지 말 것 — 각자 [내 판매 자료 넣기]로 자기 엑셀을 넣음
    //  - 광고 분류: 쿠팡 광고로 실제 주문이 난 검색어(o = 주문수). 검증된 말이라 맨 앞. 광고브랜드(경쟁 브랜드 검색어)는 광고 입찰용으로만 두고 상품명에는 안 씀
    public class BookKw { public string w; public long v; public long t = -1; public string c; public int o; }
    public class BookTopic { public string m; public string mk; public List<string> codes = new List<string>(); public string cat; public List<BookKw> kws = new List<BookKw>(); public List<string> names = new List<string>(); public Dictionary<string, int> nameOrders; }  // nameOrders: 판매 자료의 상품명 → 주문수
    public class BookData { public string source; public List<BookTopic> topics = new List<BookTopic>(); }

    public static class KeywordBook
    {
        static BookData data; static DateTime loadedAt = DateTime.MinValue;
        public static string PathOf { get { return Path.Combine(Store.Dir, "keyword_book.json"); } }
        static string Key(string s) { return Regex.Replace(s ?? "", @"[^0-9A-Za-z가-힣]", "").ToLowerInvariant(); }

        public static BookData Data
        {
            get
            {
                try
                {
                    var t = File.Exists(PathOf) ? File.GetLastWriteTime(PathOf) : DateTime.MinValue;
                    if (data == null || t != loadedAt) { data = t == DateTime.MinValue ? new BookData() : Store.Load<BookData>(PathOf); loadedAt = t; }
                }
                catch { data = new BookData(); }
                return data ?? new BookData();
            }
        }

        // 다른 상품 묶음의 조합어에서 그대로 써도 되는 붙은 말 (시간대·일반 대상)
        static readonly Regex General = new Regex("^(공복|저녁|아침|식전|식후|자기전|취침전|하루한번|하루한알|매일|데일리|국산|국내산|고함량|고용량|순수|프리미엄)+$");
        // 대상 말: 상품명에 있을 때만 (어린이 상품에 어르신유산균이 붙지 않게). 대상이 안 정해진 상품엔 일반 성인 대상만
        static readonly Regex Persona = new Regex("(아이|어린이|키즈|유아|아기|영유아|초등|임산부|임신|산모|수유|여성|여자|우먼|남성|남자|맨|어르신|노인|시니어|실버|부모님|중년|청소년|수험생|학생|중학생|고등학생|대학생|직장인|성인|온가족|가족|[2-7]0대)");
        static readonly Regex AdultPersona = new Regex("^(직장인|성인|온가족|가족|[3-5]0대)+$");   // 어르신·중년은 상품명에 있을 때만 (다이어트 상품에 어르신유산균이 붙지 않게)
        static readonly Regex SpecificPersona = new Regex("키즈|어린이|아이|유아|임산부|임신|산모|우먼|여성|맨|남성|시니어|실버|청소년|수험생|학생");

        static string BaseCode(string c) { return Regex.Replace(c ?? "", @"-\d+$", ""); }

        // 이 PC 사장님 키워드 세팅의 쿠팡 검색어 중 이 상품번호 것 (판매 자료 넣기의 쿠팡 시트, 넣은 순서대로)
        public static List<string> CoupangTerms(Job job)
        {
            var res = new List<string>();
            var d = Data; if (d.topics == null) return res;
            string code = job.Code ?? "";
            foreach (var t in d.topics.Where(x => x.mk == "c"))
            {
                bool mine = t.codes != null && t.codes.Any(c => c == code || (BaseCode(code).Length >= 4 && BaseCode(c) == BaseCode(code)));
                if (!mine) continue;
                foreach (var kw in t.kws ?? new List<BookKw>()) if (!string.IsNullOrWhiteSpace(kw.w) && !res.Contains(kw.w)) res.Add(kw.w);
            }
            return res;
        }

        // 엑셀에 이미 재어 둔 상품수·검색량 (네이버를 다시 읽지 않아도 됨)
        static Dictionary<string, BookKw> index; static BookData indexOf;
        public static BookKw Find(string word)
        {
            var d = Data;
            if (index == null || !ReferenceEquals(indexOf, d))
            {
                var ix = new Dictionary<string, BookKw>();
                foreach (var k in (d.topics ?? new List<BookTopic>()).SelectMany(t => t.kws ?? new List<BookKw>())) if (k.v > 0 && k.t >= 0) ix[Key(k.w)] = k;
                index = ix; indexOf = d;
            }
            BookKw r; return index.TryGetValue(Key(word), out r) ? r : null;
        }

        // 키워드 정리 엑셀에서 이 상품번호에 직접 적은 상품명의 낱말과 이웃한 두 낱말을 붙인 말 (잦은 방귀 → 잦은방귀, 람노스 유산균 → 람노스유산균)
        public static List<string> NameWords(Job job)
        {
            var res = new List<string>(); var pairs = new List<string>(); string code = job.Code ?? "";
            foreach (var t in (Data.topics ?? new List<BookTopic>()).Where(x => x.m == SalesBookImport.Mark && x.mk == "n" && x.codes != null && x.codes.Any(c => c == code || (BaseCode(code).Length >= 4 && BaseCode(c) == BaseCode(code)))))
                foreach (var n in t.names ?? new List<string>())
                {
                    var w = Regex.Split(n.Trim(), @"\s+").Where(x => x.Length > 0).ToList();
                    for (int i = 0; i < w.Count; i++) { res.Add(w[i]); if (i + 1 < w.Count) pairs.Add(w[i] + w[i + 1]); }
                }
            return res.Concat(pairs).Where(x => Key(x).Length >= 3 && Key(x).Length <= 12 && Regex.IsMatch(x, "[가-힣]")).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        // 이 상품에 쓸 사전 검색어 (FromBook = true, 같은 상품번호 묶음이면 BookMine)
        public static List<KwRow> Candidates(Job job, string seed, string coreWord)
        {
            var res = new Dictionary<string, KwRow>();
            var d = Data; if (d.topics == null || d.topics.Count == 0) return new List<KwRow>();
            string text = Key((job.Name ?? "") + " " + (job.OcrText ?? ""));
            var cores = new[] { coreWord, (seed ?? "").Split(' ')[0] }.Where(x => !string.IsNullOrEmpty(x)).Select(Key).Where(x => x.Length >= 2).Distinct().ToList();
            string code = job.Code ?? "";
            string nameKey = Key(job.Name);
            bool specific = SpecificPersona.IsMatch(job.Name ?? "");
            Action<BookKw, bool, bool> add = (k, mine, sheet) =>
            {
                string kk = Key(k.w);
                if (kk.Length < 2 || k.c == "해시태그" || k.c == "광고브랜드" || Naming.IsKnownBrand(k.w ?? "")) return;
                // 띄어 쓴 한글 문구(쿠팡 검색어 '50대 여성 유산균'·'장에 가스 유산균')는 네이버 상품명 후보로 안 씀 (쿠팡 검색어로만)
                if (Regex.IsMatch((k.w ?? "").Trim(), @"[가-힣]\S*\s+\S")) return;
                KwRow r;
                if (!res.TryGetValue(kk, out r)) { r = new KwRow { Word = (k.w ?? "").Trim(), Volume = k.v, Total = k.t, Mentioned = true, FromBook = true }; res[kk] = r; }
                if (mine) r.BookMine = true;
                if (mine && sheet) r.Picked = true;
                if (k.c == "오타" || (sheet && mine && Naming.IsNearTypo(k.w ?? "", seed ?? ""))) r.Typo = true;   // 키워드 정리 엑셀은 분류가 없어 시작 단어와 견줘 봄
                if (k.c == "광고" && k.o > 0) r.BookProven = true;
                if (k.v > r.Volume) r.Volume = k.v;
                if (r.Total < 0 && k.t >= 0) r.Total = k.t;
                r.BookCount++;
            };
            foreach (var t in d.topics)
            {
                bool mine = t.codes != null && t.codes.Any(c => c == code || (BaseCode(code).Length >= 4 && BaseCode(c) == BaseCode(code)));
                bool sheet = t.m == SalesBookImport.Mark;
                if (sheet && t.mk == "c" && (!mine || (t.kws ?? new List<BookKw>()).All(k => string.IsNullOrEmpty(k.c)))) continue;   // 나열한 쿠팡 검색어(남의 상표가 섞임)는 쿠팡 검색어로만, 상품명 후보로는 안 씀
                foreach (var k in t.kws ?? new List<BookKw>())
                {
                    if (mine) { add(k, true, sheet); continue; }
                    string kk = Key(k.w);
                    if (k.c == "오타") { if (Naming.IsNearTypo(k.w ?? "", seed ?? "")) add(k, false, sheet); continue; }
                    string core = cores.FirstOrDefault(c => kk.Contains(c) && kk != c);
                    if (core == null) continue;
                    string mod = kk.Replace(core, "");
                    if (mod.Length == 0 || mod == "간장") continue;   // 간장: 글자 인식이 '간·장'을 붙여 읽은 말
                    bool ok;
                    if (Persona.IsMatch(mod)) ok = nameKey.Contains(mod) || (!specific && AdultPersona.IsMatch(mod));   // 대상 말: msgood 상품명에 있거나, 대상이 정해지지 않은 상품의 일반 성인 대상만
                    else if (Regex.IsMatch(mod, @"\d") && !Regex.IsMatch(mod, "^([2-7]0대)+$")) ok = mod.Length >= 2 && text.Contains(mod);   // 숫자 든 말(100억·1200)은 상품에 그대로 있어야
                    else ok = (mod.Length >= 2 && text.Contains(mod)) || General.IsMatch(mod);                         // 균 이름·원료(두 글자 이상)는 상품에 있어야, 시간대 말은 그대로
                    if (ok) add(k, false, sheet);
                }
            }
            // 다른 상품 묶음에서만 온 말은 여러 묶음에 나온 것·경쟁비 좋은 것 순으로 20개까지
            var mineList = res.Values.Where(r => r.BookMine).ToList();
            var others = res.Values.Where(r => !r.BookMine).OrderByDescending(r => r.BookCount).ThenBy(r => r.Ratio).Take(20).ToList();
            return mineList.Concat(others).ToList();
        }
    }
}
