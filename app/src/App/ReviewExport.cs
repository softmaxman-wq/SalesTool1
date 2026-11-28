using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SalesTool
{
    // 검토 대기 상품을 엑셀(xlsx)로: 상품번호·상품명(네이버 #1~#3 1·2개, 쿠팡 #1~#3)·쿠팡 검색어(#1~#3)·가격·카테고리
    public static class ReviewExport
    {
        public static string Export(IEnumerable<Job> jobs, string path)
        {
            var list = jobs.Where(j => j.Status == "검토 대기").OrderBy(j => j.Code.Length).ThenBy(j => j.Code).ToList();
            Func<Job, string, string> nm = (j, k) => { string v; return j.Names != null && j.Names.TryGetValue(k, out v) ? v : ""; };
            Func<List<string>, string> tags = l => string.Join(", ", l ?? new List<string>());
            var head = new List<string> { "상품번호", "msgood 상품명", "시작 단어", "건강기능식품", "쿠팡 등록금지",
                "네이버 카테고리", "쿠팡 카테고리", "msgood 판매가", "도매가", "배송비",
                "1개 가격", "2개 가격", "3개 가격", "4개 가격", "5개 가격", "6개 가격",
                "#1 스토어 1개", "#1 스토어 2개", "#2 스토어 1개", "#2 스토어 2개", "#3 스토어 1개", "#3 스토어 2개",
                "#1 쿠팡 상품명", "#2 쿠팡 상품명", "#3 쿠팡 상품명",
                "#1 쿠팡 검색어", "#2 쿠팡 검색어", "#3 쿠팡 검색어", "만든 날" };
            var rows = new List<List<object>>();
            foreach (var j in list)
            {
                var r = new List<object> { j.Code, j.Name, j.Seed, j.Health ? "예" : "아니오", j.CoupangBanned ? "금지" : "",
                    j.NaverCatName ?? "", j.CoupangCatName ?? "", j.SalePrice, j.Wholesale, j.Shipping };
                for (int n = 1; n <= 6; n++) r.Add(j.Prices != null && j.Prices.Length > n && j.Prices[n] > 0 ? (object)j.Prices[n] : "");
                foreach (var k in new[] { "n1_1", "n1_2", "n2_1", "n2_2", "n3_1", "n3_2", "c1", "c2", "c3" }) r.Add(nm(j, k));
                var t1 = j.CoupangTags1 != null && j.CoupangTags1.Count > 0 ? j.CoupangTags1 : j.CoupangTags;
                r.Add(tags(t1)); r.Add(tags(j.CoupangTags2)); r.Add(tags(j.CoupangTags3));
                r.Add(j.Added ?? "");
                rows.Add(r);
            }
            var widths = new[] { 9, 40, 12, 10, 10, 30, 30, 11, 10, 8, 10, 10, 10, 10, 10, 10, 50, 50, 50, 50, 50, 50, 60, 60, 60, 70, 70, 70, 16 };
            Write(path, "검토 대기", head, rows, widths);
            return path + " (" + list.Count + "개)";
        }

        static string X(string s)
        {
            s = Regex.Replace(s ?? "", @"[\x00-\x08\x0B\x0C\x0E-\x1F]", "");
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }
        static string Col(int i) { string s = ""; i++; while (i > 0) { int m = (i - 1) % 26; s = (char)('A' + m) + s; i = (i - 1) / 26; } return s; }

        static void Write(string path, string sheetName, List<string> head, List<List<object>> rows, int[] widths)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");
            sb.Append("<sheetViews><sheetView workbookViewId=\"0\"><pane xSplit=\"1\" ySplit=\"1\" topLeftCell=\"B2\" activePane=\"bottomRight\" state=\"frozen\"/></sheetView></sheetViews>");
            sb.Append("<cols>");
            for (int i = 0; i < head.Count; i++) sb.Append("<col min=\"" + (i + 1) + "\" max=\"" + (i + 1) + "\" width=\"" + (i < widths.Length ? widths[i] : 14) + "\" customWidth=\"1\"/>");
            sb.Append("</cols><sheetData>");
            Action<int, IList<object>, int> row = (ri, cells, style) =>
            {
                sb.Append("<row r=\"" + ri + "\">");
                for (int c = 0; c < cells.Count; c++)
                {
                    string refc = Col(c) + ri; object v = cells[c];
                    if (v is long || v is int) sb.Append("<c r=\"" + refc + "\" s=\"" + (style == 1 ? 1 : 2) + "\"><v>" + v + "</v></c>");
                    else sb.Append("<c r=\"" + refc + "\" t=\"inlineStr\" s=\"" + style + "\"><is><t xml:space=\"preserve\">" + X(Convert.ToString(v)) + "</t></is></c>");
                }
                sb.Append("</row>");
            };
            row(1, head.Cast<object>().ToList(), 1);
            for (int i = 0; i < rows.Count; i++) row(i + 2, rows[i], 0);
            sb.Append("</sheetData><autoFilter ref=\"A1:" + Col(head.Count - 1) + (rows.Count + 1) + "\"/></worksheet>");

            if (File.Exists(path)) File.Delete(path);
            using (var fs = new FileStream(path, FileMode.CreateNew))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                Action<string, string> put = (name, text) => { var e = zip.CreateEntry(name); using (var w = new StreamWriter(e.Open(), new UTF8Encoding(false))) w.Write(text); };
                put("[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/><Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/></Types>");
                put("_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
                put("xl/workbook.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"" + X(sheetName) + "\" sheetId=\"1\" r:id=\"rId1\"/></sheets><definedNames><definedName name=\"_xlnm._FilterDatabase\" localSheetId=\"0\" hidden=\"1\">'" + X(sheetName) + "'!$A$1:$" + Col(head.Count - 1) + "$" + (rows.Count + 1) + "</definedName></definedNames></workbook>");
                put("xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/></Relationships>");
                // 0 = 보통(줄바꿈 없음), 1 = 머리줄(굵게·파란 바탕·흰 글자), 2 = 숫자(천 단위 쉼표)
                put("xl/styles.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><fonts count=\"2\"><font><sz val=\"10\"/><name val=\"맑은 고딕\"/></font><font><b/><sz val=\"10\"/><color rgb=\"FFFFFFFF\"/><name val=\"맑은 고딕\"/></font></fonts><fills count=\"3\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill><fill><patternFill patternType=\"solid\"><fgColor rgb=\"FF2F5597\"/><bgColor indexed=\"64\"/></patternFill></fill></fills><borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs><cellXfs count=\"3\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/><xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"0\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\"/></xf><xf numFmtId=\"3\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/></cellXfs></styleSheet>");
                put("xl/worksheets/sheet1.xml", sb.ToString());
            }
        }
    }
}
