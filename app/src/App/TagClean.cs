using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SalesTool
{
    // 쿠팡 검색어 마지막 정리 (두 PC 모두)
    //  - '추천'·'효과'·'효능'이 든 검색어는 뺌 (유산균 추천, 유산균효과, 약사추천 …: 너무 뻔해서 경쟁만 많음)
    //  - 띄어쓰기만 다른 검색어(유산균효과 / 유산균 효과, 장용성유산균 / 장용성 유산균)는 먼저 나온 하나만 남김
    public static class TagClean
    {
        static readonly Regex Drop = new Regex("추천|효과|효능");

        public static string Key(string t) { return Regex.Replace(t ?? "", @"\s+", "").ToLowerInvariant(); }
        public static bool Ok(string t) { return !string.IsNullOrWhiteSpace(t) && !Drop.IsMatch(Key(t)); }

        public static List<string> Clean(IEnumerable<string> tags)
        {
            var seen = new HashSet<string>();
            var outp = new List<string>();
            foreach (var raw in tags ?? Enumerable.Empty<string>())
            {
                string t = Regex.Replace(raw ?? "", @"\s+", " ").Trim();
                if (!Ok(t)) continue;
                if (seen.Add(Key(t))) outp.Add(t);
            }
            return outp;
        }

        // 정리하고, 줄어든 만큼 다른 후보(pool)로 20개까지 채움
        public static List<string> Clean(IEnumerable<string> tags, IEnumerable<string> pool, int max = 20)
        {
            var outp = Clean(tags);
            var seen = new HashSet<string>(outp.Select(Key));
            foreach (var raw in pool ?? Enumerable.Empty<string>())
            {
                if (outp.Count >= max) break;
                string t = Regex.Replace(raw ?? "", @"\s+", " ").Trim();
                if (t.Length < 2 || t.Length > 20 || !Ok(t)) continue;
                if (seen.Add(Key(t))) outp.Add(t);
            }
            return outp.Take(max).ToList();
        }

        // 이미 만들어 둔 초안의 검색어도 정리. 바뀌었으면 true
        public static bool Fix(Job j)
        {
            bool ch = false;
            Func<List<string>, List<string>> f = l =>
            {
                if (l == null) return l;
                var n = Clean(l);
                if (!n.SequenceEqual(l)) ch = true;
                return n;
            };
            j.CoupangTags = f(j.CoupangTags); j.CoupangTags1 = f(j.CoupangTags1);
            j.CoupangTags2 = f(j.CoupangTags2); j.CoupangTags3 = f(j.CoupangTags3);
            return ch;
        }
    }
}
