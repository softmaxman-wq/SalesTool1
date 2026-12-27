using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SalesTool
{
    // 내 판매 자료(엑셀) 넣기: 이 PC 사장님 사업자에서 팔린 상품명·팔린 검색어를 이 PC의 검색어 사전(keyword_book.json)에 넣음
    //  - 학습 자료는 PC마다 따로 (깃허브·업데이트 파일에 안 들어감) → 다른 사장님 PC의 학습에 영향 없음
    //  - 엑셀 양식: 머리줄에 '상품명' 또는 '검색어'(키워드) 열. 있으면 '상품번호'(상품코드·판매자관리코드)·'검색량'·'상품수'·'주문수'(판매수) 열도 읽음
    //    시트 이름에 '쿠팡'이 있으면 쿠팡 자료, 아니면 네이버 자료
    //  - 팔린 검색어는 '실제로 팔린 말'(광고 분류)로 넣어 상품명 앞쪽에 씀. 팔린 상품명의 단어는 상품명 단어 순서에 반영
    //  - 같은 엑셀 파일 이름으로 다시 넣으면 그 파일에서 넣었던 것만 바꿈
    public static class SalesBookImport
    {
        public const string Mark = "sold";

        public static string Import(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) return Import(Path.GetFileName(path), fs);
        }

        public static string Import(string src, Stream xlsx)
        {
            var topics = new Dictionary<string, BookTopic>();
            int nameN = 0, kwN = 0, orderN = 0, codeSheets = 0;
            foreach (var sheet in ReadSheets(xlsx))
            {
                if (IsCodeSheet(sheet.Item2)) { ReadCodeSheet(sheet.Item2, src, topics, ref nameN, ref kwN); codeSheets++; continue; }
                string market = sheet.Item1.Contains("쿠팡") || sheet.Item1.ToLowerInvariant().Contains("coupang") ? "c" : "n";
                Dictionary<string, int> col = null;
                foreach (var cells in sheet.Item2)
                {
                    if (col == null)
                    {
                        if (cells.Values.Any(v => Regex.IsMatch(v ?? "", "상품명|검색어|키워드")))
                            col = cells.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).GroupBy(kv => kv.Value.Trim()).ToDictionary(g => g.Key, g => g.First().Key);
                        continue;
                    }
                    Func<string, string> get = re =>
                    {
                        var k = col.Keys.FirstOrDefault(x => Regex.IsMatch(x, re)); string v;
                        return k != null && cells.TryGetValue(col[k], out v) ? (v ?? "").Trim() : "";
                    };
                    Func<string, long> num = re => { double d; return double.TryParse(get(re).Replace(",", ""), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out d) ? (long)Math.Round(d) : -1; };
                    string code = get("상품번호|상품코드|관리코드|^코드");
                    var m = Regex.Match(code, @"^\d{4,5}(-\d)?"); code = m.Success ? m.Value : "";
                    if (code == "") { var m2 = Regex.Match(get("^상품명|판매.*상품명|팔린.*상품명"), @"^(\d{4,5}(-\d)?)\s"); if (m2.Success) code = m2.Groups[1].Value; }
                    string key = market + ":" + code;
                    BookTopic t;
                    if (!topics.TryGetValue(key, out t)) { t = new BookTopic { m = Mark, mk = market, cat = src }; if (code != "") t.codes.Add(code); topics[key] = t; }
                    string name = get("^상품명|판매.*상품명|팔린.*상품명");
                    if (name.Length >= 4)
                    {
                        if (!t.names.Contains(name)) { t.names.Add(name); nameN++; }
                        // 주문수가 있으면 많이 팔린 상품명일수록 단어 점수를 크게
                        long on = num("주문수|판매수|판매량|판매건수");
                        if (on > 0) { if (t.nameOrders == null) t.nameOrders = new Dictionary<string, int>(); int prev; t.nameOrders.TryGetValue(name, out prev); t.nameOrders[name] = prev + (int)on; orderN += (int)on; }
                    }
                    foreach (var w in Regex.Split(get("검색어|키워드"), @"\s*[,/|]\s*").Select(x => x.Trim()).Where(x => x.Length >= 2))
                    {
                        if (t.kws.Any(k => k.w == w)) continue;
                        long orders = num("주문수|판매수|판매량"), vol = num("검색량"), tot = num("상품수");
                        t.kws.Add(new BookKw { w = w, v = Math.Max(0, vol), t = tot, c = "광고", o = (int)Math.Max(1, orders) });
                        kwN++;
                    }
                }
            }
            if (nameN + kwN == 0) throw new Exception("읽을 줄이 없습니다. 첫 줄(머리줄)에 '상품명' 또는 '검색어' 열이 있어야 합니다.");
            var book = File.Exists(KeywordBook.PathOf) ? (Store.Load<BookData>(KeywordBook.PathOf) ?? new BookData()) : new BookData();
            if (book.topics == null) book.topics = new List<BookTopic>();
            book.topics.RemoveAll(x => x.m == Mark && x.cat == src);
            book.topics.AddRange(topics.Values.Where(x => x.kws.Count > 0 || x.names.Count > 0));
            if (string.IsNullOrEmpty(book.source)) book.source = src;
            Store.Save(KeywordBook.PathOf, book);
            if (codeSheets > 0)
            {
                int codes = topics.Values.SelectMany(x => x.codes).Distinct().Count();
                return src + ": 상품번호 " + codes + "개의 상품명 " + nameN + "개, 검색어 " + topics.Values.Where(x => x.mk == "n").Sum(x => x.kws.Count) + "개, 쿠팡 검색어 " + topics.Values.Where(x => x.mk == "c").Sum(x => x.kws.Count) + "개를 이 PC 학습 자료에 넣었습니다.";
            }
            return src + ": 팔린 상품명 " + nameN + "개, 팔린 검색어 " + kwN + "개를 이 PC 학습 자료에 넣었습니다 (상품 묶음 " + topics.Count + "개" + (orderN > 0 ? ", 주문 " + orderN + "건만큼 무게를 줌" : "") + ").";
        }

        // ── 상품번호별 키워드 정리 엑셀 (머리줄 없음)
        //   A열 '21638'·'법인 21638'·'21638 2묶음' + B열 상품명, 그 아래 C 검색어·D 검색량·E 상품수, B열에 쉼표로 나열한 쿠팡 검색어
        static readonly Regex CodeCell = new Regex(@"^(법인\s*)?(\d{3,5}(-\d)?)(?!\d)");
        static string Cell(Dictionary<int, string> r, int i) { string v; return r.TryGetValue(i, out v) ? (v ?? "").Trim() : ""; }
        static bool IsTermList(string b) { return b.Count(ch => ch == ',') >= 2; }
        static bool IsCategory(string b) { return Regex.IsMatch(b, @"^\S*(식품|생활|화장품|출산)\S*$") && b.Length >= 5; }

        static bool IsCodeSheet(List<Dictionary<int, string>> rows)
        {
            // 머리줄(상품명·검색어 칸)이 있으면 원래 양식
            if (rows.Take(10).Any(r => r.Values.Any(v => Regex.IsMatch((v ?? "").Trim(), "^(판매\\s*|팔린\\s*)?(상품명|검색어|키워드)$")))) return false;
            return rows.Count(r => CodeCell.IsMatch(Cell(r, 0)) && Cell(r, 1).Contains(" ") && Cell(r, 1).Length >= 8) >= 10;
        }

        class Block { public string Code = ""; public List<string> Names = new List<string>(); public List<BookKw> Kws = new List<BookKw>(); public List<string> Terms = new List<string>(); }

        static void ReadCodeSheet(List<Dictionary<int, string>> rows, string src, Dictionary<string, BookTopic> topics, ref int nameN, ref int kwN)
        {
            Func<string, string> key = s => Regex.Replace(s ?? "", @"[^0-9A-Za-z가-힣]", "").ToLowerInvariant();
            Func<string, long> num = s => { double d; return double.TryParse(s.Replace(",", ""), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out d) ? (long)Math.Round(d) : -1; };
            var blocks = new List<Block>(); Block cur = null;
            foreach (var r in rows)
            {
                string a = Cell(r, 0), b = Cell(r, 1), c = Cell(r, 2);
                var m = CodeCell.Match(a);
                bool terms = IsTermList(b), name = b.Contains(" ") && b.Length >= 8 && !terms && !IsCategory(b);
                if (m.Success || name)
                {
                    // 번호 없는 상품명 줄은 다른 상품이므로 앞 상품번호에 붙이지 않음
                    string code = m.Success ? m.Groups[2].Value.PadLeft(4, '0') : "";   // 엑셀이 앞자리 0을 지운 번호 (696 → 0696)
                    if (cur == null || cur.Code != code || cur.Kws.Count > 0 || cur.Terms.Count > 0) { cur = new Block { Code = code }; blocks.Add(cur); }
                    if (name) cur.Names.Add(b);
                }
                if (cur == null) continue;
                long vol = num(Cell(r, 3)), tot = num(Cell(r, 4));
                if (c.Length >= 2 && vol >= 0) cur.Kws.Add(new BookKw { w = c, v = vol, t = tot, c = "" });
                if (terms) cur.Terms.AddRange(b.Split(',').Select(x => Regex.Replace(x, @"\s+", " ").Trim()).Where(x => x.Length >= 2 && x.Length <= 30));
            }
            // 검색어가 이 상품명에는 없고 바로 다음 상품명에만 있으면 다음 상품 것
            for (int i = 0; i + 1 < blocks.Count; i++)
            {
                string here = key(string.Concat(blocks[i].Names)), next = key(string.Concat(blocks[i + 1].Names));
                var move = blocks[i].Kws.Where(k => !here.Contains(key(k.w)) && next.Contains(key(k.w))).ToList();
                foreach (var k in move) { blocks[i].Kws.Remove(k); blocks[i + 1].Kws.Add(k); }
            }
            foreach (var bl in blocks)
            {
                foreach (var mk in new[] { "n", "c" })
                {
                    if (mk == "n" ? bl.Kws.Count + bl.Names.Count == 0 : bl.Terms.Count == 0) continue;
                    BookTopic t; string tk = mk + ":" + bl.Code;
                    if (!topics.TryGetValue(tk, out t)) { t = new BookTopic { m = Mark, mk = mk, cat = src }; if (bl.Code != "") t.codes.Add(bl.Code); topics[tk] = t; }
                    if (mk == "n")
                    {
                        foreach (var n in bl.Names) if (!t.names.Contains(n)) { t.names.Add(n); nameN++; }
                        foreach (var k in bl.Kws) if (!t.kws.Any(x => x.w == k.w)) { t.kws.Add(k); kwN++; }
                    }
                    else foreach (var w in bl.Terms) if (!t.kws.Any(x => x.w == w)) { t.kws.Add(new BookKw { w = w, v = 0, t = -1, c = "" }); kwN++; }
                }
            }
        }

        // 넣은 판매 자료의 상품명 단어 → 나온 횟수 (상품명 단어 순서에 반영)
        static Dictionary<string, int> words; static DateTime wordsAt = DateTime.MinValue;
        public static int NameWordScore(string w)
        {
            try
            {
                var t = File.Exists(KeywordBook.PathOf) ? File.GetLastWriteTime(KeywordBook.PathOf) : DateTime.MinValue;
                if (words == null || t != wordsAt)
                {
                    words = new Dictionary<string, int>();
                    foreach (var tp in KeywordBook.Data.topics.Where(x => x.m == Mark))
                        foreach (var n in tp.names ?? new List<string>())
                        {
                            int wgt; if (tp.nameOrders == null || !tp.nameOrders.TryGetValue(n, out wgt) || wgt < 1) wgt = 1;   // 주문수만큼 (없으면 1)
                            foreach (var x in Regex.Split(n, @"\s+").Select(s => s.Trim().ToLowerInvariant()).Where(s => s.Length >= 2 && !Regex.IsMatch(s, "^[0-9]")).Distinct())
                            { int c; words.TryGetValue(x, out c); words[x] = c + wgt; }
                        }
                    wordsAt = t;
                }
                int r; return words.TryGetValue((w ?? "").ToLowerInvariant(), out r) ? r : 0;
            }
            catch { return 0; }
        }

        static List<Tuple<string, List<Dictionary<int, string>>>> ReadSheets(Stream fs)
        {
            var res = new List<Tuple<string, List<Dictionary<int, string>>>>();
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                XNamespace rns = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
                XNamespace pr = "http://schemas.openxmlformats.org/package/2006/relationships";
                var shared = new List<string>();
                var se = zip.GetEntry("xl/sharedStrings.xml");
                if (se != null) using (var s = se.Open()) shared = XDocument.Load(s).Root.Elements(ns + "si").Select(si => string.Concat(si.Descendants(ns + "t").Select(t => t.Value))).ToList();
                var rels = new Dictionary<string, string>();
                var re = zip.GetEntry("xl/_rels/workbook.xml.rels");
                if (re != null) using (var s = re.Open()) foreach (var r in XDocument.Load(s).Root.Elements(pr + "Relationship")) rels[(string)r.Attribute("Id")] = ((string)r.Attribute("Target") ?? "").TrimStart('/').Replace("xl/", "");
                var sheets = new List<Tuple<string, string>>();
                var wbE = zip.GetEntry("xl/workbook.xml");
                if (wbE != null) using (var s = wbE.Open())
                    foreach (var sh in XDocument.Load(s).Descendants(ns + "sheet"))
                    { string id = (string)sh.Attribute(rns + "id"), tg; if (id != null && rels.TryGetValue(id, out tg)) sheets.Add(Tuple.Create((string)sh.Attribute("name") ?? "", "xl/" + tg)); }
                if (sheets.Count == 0) sheets = zip.Entries.Where(x => x.FullName.StartsWith("xl/worksheets/sheet")).Select(x => Tuple.Create("", x.FullName)).ToList();
                foreach (var sh in sheets)
                {
                    var e = zip.GetEntry(sh.Item2); if (e == null) continue;
                    XDocument doc; using (var s = e.Open()) doc = XDocument.Load(s);
                    var rows = new List<Dictionary<int, string>>();
                    foreach (var r in doc.Descendants(ns + "row"))
                    {
                        var cells = new Dictionary<int, string>();
                        foreach (var c in r.Elements(ns + "c"))
                        {
                            var m = Regex.Match((string)c.Attribute("r") ?? "", "^[A-Z]+"); if (!m.Success) continue;
                            int ci = 0; foreach (char ch in m.Value) ci = ci * 26 + (ch - 'A' + 1);
                            string t = (string)c.Attribute("t"); var v = c.Element(ns + "v");
                            cells[ci - 1] = t == "s" && v != null ? shared[int.Parse(v.Value)] : t == "inlineStr" ? string.Concat(c.Descendants(ns + "t").Select(x => x.Value)) : v != null ? v.Value : "";
                        }
                        rows.Add(cells);
                    }
                    res.Add(Tuple.Create(sh.Item1, rows));
                }
            }
            return res;
        }
    }
}
