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

        // 정보를 찾는 말(유산균종류·먹는시간·복용법·구매1위제품)과 영어 조각(PRO)
        static readonly Regex Junk = new Regex("종류|먹는시간|복용시간|섭취시간|복용법|먹는법|섭취법|먹는방법|부작용|가격|순위|후기|차이|1위|최저가|고르는법|파는곳|판매처|비교|성분|분양|스타터|먹이|홈쇼핑|요구르트|요거트");
        // 질병·약 말 (#1·#3 샵 검색어에서 뺌)
        static readonly Regex DiseaseRe = new Regex("변비|설사|장염|아토피|과민성|증후군|치료|처방|약국|알약|질염|비염|염증|당뇨|혈당|혈압|탈모|다이어트|통증|증상|위염|역류|궤양|헬리코박터|콜레스테롤");

        // 이름만 같은 딴 물건 (v2.6.7): 오메가 시계, 노르딕 이불·신발, '캐나다'에서 잘린 '나다'가 든 책
        static readonly Regex OtherGoods = new Regex("시계|워치|스와치|드빌|스피드마스터|씨마스터|컨스텔레이션|성교육|나다움|나다운|동화책|수면양말|퍼부츠|노르딕슬립|크리스마스리본");
        static readonly Regex Supplement = new Regex("오메가(3|쓰리)|영양제|보충제|건강식품|캡슐|유산균|비타민|미네랄|알티지|초임계|[쏘소]팔|옥타코|로르산|루테인|지아잔틴|마그네슘|칼슘|아연|셀레늄|엽산|프로폴리스|밀크씨슬|코큐텐|코엔자임|비오틴|홍삼|콜라겐|글루코사민|콘드로이친|가르시니아");

        // 짧은 핵심어(오메가·나다·노르딕: 3글자 이하)는 딴 물건 이름에도 들어감 → 핵심어를 뺀 나머지가 이 상품에 적힌 말이거나 영양제 말일 때만 인정
        //  brand: #2 샵 브랜드·유명인 검색어는 핵심어로 끝나면(여에스더 오메가) 원래 규칙대로 둠
        public static bool OffTopic(string t, IEnumerable<string> cores, string productText, bool brand)
        {
            string k = Key(t), text = Key(productText);
            var hit = (cores ?? Enumerable.Empty<string>()).Select(Key).Where(c => c.Length >= 2 && k.Contains(c)).Distinct().OrderByDescending(c => c.Length).ToList();
            if (hit.Count == 0 || hit[0].Length > 3 || Supplement.IsMatch(k)) return false;
            if (brand) return !hit.Any(c => k.EndsWith(c));
            string rest = k; foreach (var c in hit) rest = rest.Replace(c, "");
            return rest != "" && !(rest.Length >= 2 && text.Contains(rest)) && !text.Contains(k);
        }

        public static string Key(string t) { return Regex.Replace(t ?? "", @"\s+", "").ToLowerInvariant(); }
        public static bool Ok(string t)
        {
            if (string.IsNullOrWhiteSpace(t)) return false;
            string k = Key(t);
            if (Drop.IsMatch(k) || Junk.IsMatch(k) || OtherGoods.IsMatch(k)) return false;
            if (Regex.IsMatch(k, "^[a-z]{1,3}$")) return false;   // PRO 같은 짧은 영어 조각
            return true;
        }
        public static bool Disease(string t) { return DiseaseRe.IsMatch(Key(t)) || Regex.IsMatch(" " + (t ?? "") + " ", @"\s약\s"); }
        // 유명인·의사·약사 말 (#2 샵 몫이라 #1·#3 에는 안 넣음)
        static readonly Regex PersonRe = new Regex("유재석|강호동|남진|신동엽|이만기|송가인|임영웅|정동원|장민호|영탁|이찬원|김종국|아이유|여에스더|오은영|이경제|이시형|서재걸|권오중|남재현|박용우|유태우|홍혜걸|고약사|약들약|리틀약사|정세연|김연아|박서준|차승원|조승우|이병헌|김혜수|전지현|이영애|공유|현빈|마동석|조정석|남궁민|안정환|추성훈|김동현|하정우|성동일|김소형|김오곤|이승남|한가인|오한진|이은지|의사|약사|한의사|닥터|원장|교수|박사|명의");
        public static bool Person(string t) { return PersonRe.IsMatch(Key(t)); }

        // 영어+숫자 낱말(bnr17)의 한 글자 틀린 꼴(bmr17)을 찾음: 덜 나온 쪽을 오타로
        public static HashSet<string> TypoTokens(IEnumerable<string> texts, string productText)
        {
            var cnt = new Dictionary<string, int>();
            foreach (var t in texts ?? Enumerable.Empty<string>())
                foreach (Match m in Regex.Matches((t ?? "").ToLowerInvariant(), @"[a-z]+-?\d+[a-z]*"))
                { int c; cnt.TryGetValue(m.Value, out c); cnt[m.Value] = c + 1; }
            string pt = (productText ?? "").ToLowerInvariant();
            var bad = new HashSet<string>();
            var toks = cnt.Keys.ToList();
            foreach (var a in toks) foreach (var b in toks)
            {
                if (a == b || a.Length != b.Length || a.Zip(b, (x, y) => x != y).Count(z => z) != 1) continue;
                bool aIn = pt.Contains(a), bIn = pt.Contains(b);
                if (aIn && !bIn) bad.Add(b);
                else if (!aIn && !bIn && cnt[a] > cnt[b]) bad.Add(b);
            }
            return bad;
        }
        public static bool HasToken(string t, HashSet<string> toks)
        {
            if (toks == null || toks.Count == 0) return false;
            return Regex.Matches((t ?? "").ToLowerInvariant(), @"[a-z]+-?\d+[a-z]*").Cast<Match>().Any(m => toks.Contains(m.Value));
        }

        // 한 샵 검색어 만들기: start 를 정리(keep 통과·avoid 에 없는 것) → pool 에서 avoid 에 없는 말로 채움 → 그래도 모자라면 avoid 도 허용
        public static List<string> Build(IEnumerable<string> start, Func<string, bool> keep, IEnumerable<string> pool, HashSet<string> avoid, int max = 20)
        {
            avoid = avoid ?? new HashSet<string>();
            var outp = Clean(start).Where(t => keep(t) && !avoid.Contains(Key(t))).Take(max).ToList();
            var seen = new HashSet<string>(outp.Select(Key));
            var pl = (pool ?? Enumerable.Empty<string>()).Select(x => Regex.Replace(x ?? "", @"\s+", " ").Trim())
                .Where(t => t.Length >= 2 && t.Length <= 20 && Ok(t) && keep(t)).ToList();
            foreach (var t in pl) { if (outp.Count >= max) break; if (!avoid.Contains(Key(t)) && seen.Add(Key(t))) outp.Add(t); }
            foreach (var t in pl) { if (outp.Count >= max) break; if (seen.Add(Key(t))) outp.Add(t); }
            return outp;
        }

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
