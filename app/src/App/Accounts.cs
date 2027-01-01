using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ProductUploader;

namespace SalesTool
{
    // #1 #2 #3 판매자 계정: api_keys.json 의 naver_commerce / coupang (#1), naver_commerce_2 / coupang_2 (#2), _3 (#3)
    public static class Accounts
    {
        static readonly Dictionary<string, Registrar> cache = new Dictionary<string, Registrar>();
        static readonly Dictionary<string, MarketConfig> configs = new Dictionary<string, MarketConfig>();

        // 쿠팡 필수 구매 옵션(개당 캡슐/정)용: 상품명·용량에 캡슐·정·포 수가 없으면 상세 이미지 글자의 "450mg x 60캡슐"에서 찾아 붙임
        static string SourceWithCount(Job job)
        {
            string name = job.Name ?? "";
            if (Regex.IsMatch(name + " " + (job.Volume ?? ""), @"\d+\s*(정|캡슐|알|포|회분)")) return name;
            var m = Regex.Match(job.OcrText ?? "", @"[xX×]\s*(\d{1,3})\s*(캡슐|정|포)");
            if (m.Success) return name + " " + m.Groups[1].Value + m.Groups[2].Value;
            // "60캡슐", "총 90정" 처럼 x 없이 적힌 것: 상세 글자에서 가장 많이 나온 수 (1일 섭취량 '2캡슐' 같은 작은 수는 뺌)
            var best = Regex.Matches(job.OcrText ?? "", @"(?<![\d.])(\d{2,3})\s*(캡슐|정|포)")
                .Cast<Match>().Where(x => int.Parse(x.Groups[1].Value) >= 10)
                .GroupBy(x => x.Groups[1].Value + x.Groups[2].Value).OrderByDescending(g => g.Count()).FirstOrDefault();
            return best != null ? name + " " + best.Key : name;
        }

        public static string KeyFile { get { return MarketConfig.Locate(Store.Dir); } }

        public static MarketConfig Config(string id)
        {
            string path = KeyFile;
            if (!File.Exists(path)) return null;
            var c = MarketConfig.Load(path, id == "1" ? "" : "_" + id);
            configs[id] = c;
            return c;
        }

        public static void Reset() { cache.Clear(); configs.Clear(); }

        // withTemplates: 틀 상품까지 불러옴 (등록할 때)
        public static Registrar Registrar(string id, AppSettings set, bool withTemplates)
        {
            Registrar r;
            // 틀 번호를 바꾸면 새로 불러옴 (v2.2.9: 설정 칸은 바로 저장되는데 예전 "틀 없음" 상태를 계속 쓰던 문제)
            var pl = set.Accounts.FirstOrDefault(a => a.Id == id);
            string k = id + (withTemplates ? "T|" + (pl == null ? "" : (pl.NaverTemplate ?? "").Trim() + "|" + (pl.CoupangTemplate ?? "").Trim()) : "");
            if (cache.TryGetValue(k, out r)) return r;
            var c = Config(id);
            if (c == null || (!c.HasNaver && !c.HasCoupang)) return null;
            r = new Registrar(c.HasNaver ? new NaverClient(c) : null, c.HasCoupang ? new CoupangClient(c) : null);
            if (withTemplates)
            {
                var plan = set.Accounts.First(a => a.Id == id);
                r.LoadTemplates(c.HasNaver ? plan.NaverTemplate : null, c.HasCoupang ? plan.CoupangTemplate : null);
            }
            // 틀을 못 불러왔으면 기억하지 않음 (틀번호를 고치거나 인터넷이 돌아오면 다음 등록 때 다시 불러옴)
            if (r.NaverTemplateError == null && r.CoupangTemplateError == null) cache[k] = r;
            return r;
        }

        public static string Mask(string id, string text)
        {
            MarketConfig c;
            return configs.TryGetValue(id, out c) && c != null ? c.Mask(text) : text;
        }

        static string Double(string v)
        {
            var m = Regex.Match(v ?? "", @"^(\d+(?:\.\d+)?)\s*(.*)$");
            if (!m.Success) return v;
            return (double.Parse(m.Groups[1].Value) * 2).ToString("0.##") + m.Groups[2].Value;
        }

        // 계정별로: 네이버 스토어 1개·2개 상품 + 쿠팡 옵션 상품 (failedOnly=true 시 실패한 항목만 재시도)
        // 같은 상품을 동시에 두 번 등록하지 않게 (전체 등록 중에 같은 상품 등록 버튼·휴대폰 등록이 겹치면 두 번 올라감)
        static readonly HashSet<string> busy = new HashSet<string>();
        public static bool IsBusy(string code) { lock (busy) return busy.Contains(code ?? ""); }

        // only: null = 네이버·쿠팡 모두, "naver" = 네이버만, "coupang" = 쿠팡만 (다른 마켓의 등록 기록·결과는 그대로 둠)
        public static void Register(Job job, AppSettings set, Action<string> log, bool failedOnly = false, string only = null)
        {
            lock (busy) { if (!busy.Add(job.Code ?? "")) throw new Exception("이 상품은 지금 등록하는 중입니다 (두 번 올라가지 않게 멈춤)"); }
            try { RegisterInner(job, set, log, failedOnly, only); }
            finally { lock (busy) busy.Remove(job.Code ?? ""); }
        }

        static string KeyLabel(string key)
        {
            var m = Regex.Match(key ?? "", @"^n(\w+)_(\d+)$");
            if (m.Success) return "#" + m.Groups[1].Value + " 스토어 " + m.Groups[2].Value + "개";
            return key != null && key.StartsWith("c") ? "#" + key.Substring(1) + " 쿠팡" : key;
        }

        // 상품명에 질병 이름(비대증 등)이 들어가 있으면 등록 직전에 빼고 초안 이름도 고쳐 둠 (21097)
        static string CleanName(Job job, string key, string name, string label, Action<string> log)
        {
            List<string> removed;
            string clean = Naming.StripDisease(name, out removed);
            if (removed.Count == 0) return name;
            job.Names[key] = clean;
            string msg = "– " + label + " 상품명에서 질병 이름·약처럼 들리는 말(~제)을 뺌: " + string.Join(", ", removed);
            job.Results.Add(msg); if (log != null) log(msg);
            return clean;
        }

        static void RegisterInner(Job job, AppSettings set, Action<string> log, bool failedOnly, string only)
        {
            // 대표 사진이 초안 때와 다르면 멈춤: msgood 사진이 비어 있을 때 다른 상품 사진을 잡은 일 (4242-2)
            if (!string.IsNullOrEmpty(job.Url) && Regex.IsMatch(job.MainImageUrl ?? "", @"\.(jpe?g|png|gif|webp)(\?.*)?$", RegexOptions.IgnoreCase))
            {
                string now = null;
                try { string nm; now = RepImages.Msgood.MainImageUrl(job.Url, out nm); }
                catch (Exception ex)
                {
                    if (ex.Message.Contains("대표 사진이 비어")) throw;
                    log("msgood 대표 사진 다시 확인 실패 (그대로 진행): " + ex.Message);
                }
                Func<string, string> norm = u => Regex.Replace(u ?? "", "^https?://(www\\.)?", "", RegexOptions.IgnoreCase).ToLowerInvariant();
                if (now != null && norm(now) != norm(job.MainImageUrl))
                    throw new Exception("msgood 대표 사진이 초안 만들 때와 다릅니다 (초안: " + job.MainImageUrl + " / 지금: " + now + "). 다른 상품 사진으로 올라가지 않게 멈췄습니다. [다시 만들기] 후 등록하세요.");
            }
            // 등록 직전에 msgood 안내를 다시 읽음: 초안 뒤에 '★쿠팡 등록 금지★'가 붙는 일이 있음 (4400-2)
            try
            {
                string url = job.Url ?? ExtraImages.Msgood.FindUrl(job.Code);
                var fresh = ProductUploader.Msgood.Fetch(url);
                if (fresh != null && !string.IsNullOrWhiteSpace(fresh.Name))
                {
                    bool was = job.CoupangBanned;
                    job.Notice = fresh.Notice ?? "";
                    if (job.CoupangBanned && !was) log("msgood 안내가 바뀜: " + job.Notice + " → 쿠팡에는 올리지 않습니다.");
                }
            }
            catch (Exception ex) { log("msgood 안내 다시 읽기 실패 (전에 읽은 안내로 진행): " + ex.Message); }
            // 묶음 상품 용량 ("30포x2박스" → 60포): 검토 화면에서 직접 고친 값은 그대로 둠
            string vol = MsgoodWeb.VolumeFromName(job.Name);
            if (vol.Length > 0 && vol != job.Volume && (job.Volume ?? "") == MsgoodWeb.NaiveVolume(job.Name))
            {
                log("용량을 묶음 기준으로 바꿈: " + job.Volume + " → " + vol);
                job.Volume = vol;
            }
            var facts = job.OcrText != null ? ProductFacts.Extract(job.OcrText, job.Name, job.Volume) : null;
            if (facts != null) facts.HealthFunctional = job.Health;   // 건강기능식품 여부는 검토 화면의 체크(엠굿 분류 기준)를 따름
            var extras = Pipeline.ExtraFiles(job);
            try { Pipeline.EnsureNaverImages(job); } catch (Exception ex) { log("네이버용 대표이미지(상표 그대로) 만들기 실패, 상표 가린 이미지로 등록: " + ex.Message); }
            bool any = false;

            if (job.NaverOnly && only == "coupang") throw new Exception("상품명을 직접 준 네이버 전용 상품이라 쿠팡에는 올리지 않습니다.");
            if (job.NaverOnly && only == null) only = "naver";
            bool doNaver = only != "coupang", doCoupang = only != "naver";
            if (only != null)
            {
                // 한 마켓만: 그 마켓의 실패 메시지만 지우고, 올라가 있던 상품이 지워졌으면 다시 올림. 다른 마켓 기록은 그대로
                bool wantC = only == "coupang";
                Func<string, bool> mine = r => wantC ? r.Contains("쿠팡") : (r.Contains("스토어") || r.Contains("네이버"));
                job.Results.RemoveAll(r => ((r.StartsWith("✖") || r.StartsWith("– #")) && mine(r)) || (r.StartsWith("✖") && (r.Contains("틀 상품") || r.Contains("계정 키"))) || r.StartsWith("– 네이버만 등록") || r.StartsWith("– 쿠팡만 등록"));
                if (!failedOnly)
                    foreach (var kv in job.Registered_Ids.ToList())
                    {
                        bool isC = kv.Key.StartsWith("c");
                        if (isC != wantC) continue;
                        string acc = isC ? kv.Key.Substring(1) : Regex.Match(kv.Key, @"^n(\w+)_").Groups[1].Value;
                        bool? alive = null;
                        try { var r0 = Registrar(acc, set, false); if (r0 != null) alive = r0.StillListed(isC, kv.Value); } catch { }
                        string lbl = KeyLabel(kv.Key);
                        if (alive != false) { log(lbl + " 이미 올라가 있어 건너뜀"); continue; }
                        log(lbl + " 전 상품은 지워져 있어 다시 올립니다");
                        job.Registered_Ids.Remove(kv.Key);
                        job.Results.RemoveAll(r => r.StartsWith("✔ " + lbl));
                    }
                job.Results.Add(wantC ? "– 쿠팡만 등록 (네이버는 이번에 건드리지 않음)" : "– 네이버만 등록 (쿠팡은 이번에 건드리지 않음)");
            }
            else if (failedOnly)
            {
                // 실패한 메시지만 지우고 성공한 메시지는 보존
                job.Results.RemoveAll(r => r.StartsWith("✖"));
            }
            else
            {
                // 다시 등록: 전에 올린 상품이 스토어·쿠팡에 아직 있으면 건너뛰고, 지운 것만 다시 올림 (같은 상품이 두 번 올라가던 문제 21374)
                var old = new Dictionary<string, string>(job.Registered_Ids);
                job.Results.Clear();
                job.Registered_Ids.Clear();
                foreach (var kv in old)
                {
                    bool isC = kv.Key.StartsWith("c");
                    string acc = isC ? kv.Key.Substring(1) : Regex.Match(kv.Key, @"^n(\w+)_").Groups[1].Value;
                    bool? alive = null;
                    try { var r0 = Registrar(acc, set, false); if (r0 != null) alive = r0.StillListed(isC, kv.Value); } catch { }
                    if (alive == false) { log(KeyLabel(kv.Key) + " 전 상품은 지워져 있어 다시 올립니다"); continue; }
                    job.Registered_Ids[kv.Key] = kv.Value;
                    job.Results.Add("✔ " + KeyLabel(kv.Key) + " 이미 올라가 있어 건너뜀: " + kv.Value + (alive == null ? " (있는지 확인 못 함 - 지웠다면 다시 등록)" : ""));
                }
            }

            foreach (var plan in set.Accounts.Where(a => a.Use))
            {
                string a = plan.Id;
                Registrar reg;
                try { reg = Registrar(a, set, true); }
                catch (Exception ex) { job.Results.Add("✖ #" + a + " 틀 상품 불러오기 실패: " + Mask(a, ex.Message)); continue; }
                if (reg == null) { job.Results.Add("✖ #" + a + " 계정 키가 api_keys.json 에 없습니다."); continue; }

                var p = new ProductInput
                {
                    Code = job.Code, Brand = job.Brand ?? "", DetailHtml = job.DetailHtml, Volume = job.Volume, SourceName = SourceWithCount(job),
                    NaverCategory = job.NaverCat, CoupangCategory = job.CoupangCat, Test = set.NaverPaused,
                    CoupangApprove = set.CoupangApprove, NaverSell = set.NaverSell, Facts = facts, HealthFunctional = job.Health, Stock = set.Stock,
                };
                p.ExtraImages.AddRange(extras);
                // 각 쿠팡 샵 계정(a = "1", "2", "3")에 맞춰 맞춤형 검색어 20개 선정
                var targetTags = (a == "2" && job.CoupangTags2 != null && job.CoupangTags2.Count > 0) ? job.CoupangTags2
                               : (a == "3" && job.CoupangTags3 != null && job.CoupangTags3.Count > 0) ? job.CoupangTags3
                               : (job.CoupangTags1 != null && job.CoupangTags1.Count > 0) ? job.CoupangTags1
                               : job.CoupangTags;

                p.SearchTags.Clear();
                p.SearchTags.AddRange(TagClean.Clean(targetTags));

                foreach (int n in plan.Counts(plan.NaverCounts).Where(n => n <= 2 && doNaver))
                {
                    string key = "n" + a + "_" + n;
                    string label = "#" + a + " 스토어 " + n + "개";

                    if (job.Registered_Ids.ContainsKey(key)) continue;

                    if (!reg.HasNaverTemplate) { job.Results.Add("✖ " + label + (!reg.HasNaverKey ? ": 네이버 커머스 API 키가 없습니다 (api_keys.json)" : reg.NaverTemplateError != null ? ": " + Mask(a, reg.NaverTemplateError) : ": 네이버 틀 상품이 없습니다 ([설정] 탭 네이버 틀번호)")); continue; }
                    string name; job.Names.TryGetValue(key, out name);
                    name = CleanName(job, key, name, label, log);
                    var item = new NaverItem
                    {
                        Name = name, ImageFile = FrameImages.For(job, plan, n, log), Price = job.Prices[n], Normal = Pipeline.NormalPrice(job, n),
                        SellerCode = n == 1 ? job.Code : job.Code + "x" + n, Amount = n == 1 ? job.Volume : Double(job.Volume), Packs = n
                    };
                    item.ExtraImages.AddRange(extras);
                    // 브랜드·제조사 칸: 이 상품명에 못 넣은 키워드 2개
                    var left = Naming.Leftover(name, Naming.LeftoverWords(job), 2);
                    if (left.Count > 0) item.BrandName = left[0];
                    if (left.Count > 1) item.MakerName = left[1];
                    any = true;
                    try
                    {
                        string id = reg.RegisterNaver(p, item, log);
                        job.Registered_Ids[key] = id;
                        job.Results.Add("✔ " + label + " 등록: " + id);
                        if (!string.IsNullOrWhiteSpace(set.SharedFolder))
                            SharedNames.Append(set.SharedFolder, job.Code, plan.BusinessId, name, Regex.Split(name ?? "", @"\s+"));
                    }
                    catch (Exception ex) { job.Results.Add("✖ " + label + " 실패: " + Explain(a, ex)); }
                }

                var counts = doCoupang ? plan.Counts(plan.CoupangCounts) : new List<int>();
                if (counts.Count > 0 && job.CoupangBanned)
                    job.Results.Add("– #" + a + " 쿠팡: msgood '쿠팡등록금지' 상품이라 올리지 않았습니다 (네이버만 등록)");
                else if (counts.Count > 0)
                {
                    string key = "c" + a;
                    string label = "#" + a + " 쿠팡 " + string.Join("·", counts) + "개";

                    if (job.Registered_Ids.ContainsKey(key)) continue;

                    if (!reg.HasCoupangTemplate) { job.Results.Add("✖ " + label + (!reg.HasCoupangKey ? ": 쿠팡 API 키가 없습니다 (api_keys.json)" : reg.CoupangTemplateError != null ? ": " + Mask(a, reg.CoupangTemplateError) : ": 쿠팡 틀 상품이 없습니다 ([설정] 탭 쿠팡 틀번호)")); continue; }
                    string cname; job.Names.TryGetValue(key, out cname);
                    cname = CleanName(job, key, cname, label, log);
                    p.CoupangName = cname;
                    foreach (int n in counts) p.CoupangOptions.Add(new CoupangOption { Count = n, Price = job.Prices[n], Normal = Pipeline.NormalPrice(job, n), ImageFile = FrameImages.ForCoupang(job, plan, n, log) });
                    any = true;
                    // 쿠팡이 받지 않는 카테고리 번호면 등록 전에 쓸 수 있는 카테고리로 바꿈
                    if (!string.IsNullOrWhiteSpace(p.CoupangCategory))
                    {
                        try
                        {
                            string leaf = (job.NaverCatName ?? job.CatPath ?? "").Split('>').Last().Trim();
                            var fix = reg.FixCoupangCategory(p.CoupangCategory, job.CoupangCatName, leaf, job.Name);
                            if (fix != null)
                            {
                                job.Results.Add("– #" + a + " 쿠팡 카테고리 " + p.CoupangCategory + "(" + job.CoupangCatName + ")는 쿠팡에 등록할 수 없는 번호라 " + fix.Item1 + "(" + fix.Item2 + ")로 바꿈");
                                p.CoupangCategory = job.CoupangCat = fix.Item1; job.CoupangCatName = fix.Item2;
                            }
                        }
                        catch { }
                    }
                    try
                    {
                        string id = reg.RegisterCoupang(p, null, log);
                        job.Registered_Ids[key] = id;
                        job.Results.Add("✔ " + label + " 등록: " + id);
                        if (!string.IsNullOrWhiteSpace(set.SharedFolder))
                            SharedNames.Append(set.SharedFolder, job.Code, plan.BusinessId, cname, Regex.Split(cname ?? "", @"\s+"));

                        // 마지막 단계: 임시저장된 상품의 상품조회에 쿠팡 검색어가 들어갔는지 확인하고 없으면 넣음
                        var pid = Regex.Match(id ?? "", @"\d{6,}");
                        if (pid.Success && targetTags.Count > 0)
                        {
                            try
                            {
                                int n = reg.EnsureCoupangSearchTags(pid.Value, targetTags, log);
                                job.Results.Add(n > 0 ? "✔ #" + a + " 쿠팡 검색어 " + n + "개 저장" : "✖ #" + a + " 쿠팡 검색어가 저장되지 않았습니다 (윙 상품조회에서 직접 넣어 주세요)");
                            }
                            catch (Exception ex) { job.Results.Add("✖ #" + a + " 쿠팡 검색어 넣기 실패: " + Explain(a, ex)); }
                        }
                    }
                    catch (Exception ex) { job.Results.Add("✖ " + label + " 실패: " + Explain(a, ex)); }
                }
            }
            if (!any && job.Results.Count == 0) job.Results.Add("✖ 등록할 계정이 없습니다. [설정] 탭에서 계정을 켜고 틀 상품을 넣으세요.");
        }

        static string Explain(string id, Exception ex)
        {
            var api = ex as ApiException;
            string body = api != null ? api.Body : ex.Message;
            if (body.Contains("IP_NOT_ALLOWED") || body.Contains("허용되지 않은 IP") || (api != null && api.Status == 403 && body.Contains("IP")))
                body = "이 PC의 인터넷 IP가 등록되어 있지 않습니다. 커머스API센터 / 쿠팡 윙 OPEN API 에서 지금 IP를 추가하세요. " + body;
            body = Mask(id, body);
            return body.Length > 400 ? body.Substring(0, 400) + "…" : body;
        }

        // 프로그램이 만든 초안과 검토 화면에서 고친 결과를 비교해 기억
        public static void Learn(Job job, Learned l)
        {
            var draft = Naming.Words(job.DraftNames.Values);
            var final = Naming.Words(job.Names.Values);
            var tags = new HashSet<string>(job.CoupangTags, StringComparer.OrdinalIgnoreCase);
            var draftTags = new HashSet<string>(job.DraftTags, StringComparer.OrdinalIgnoreCase);
            var notes = new List<string>();
            // 쿠팡 검색어에 직접 넣은 단어 → 다음부터 상품명 대신 쿠팡 검색어로
            foreach (var w in tags.Where(w => !draftTags.Contains(w)))
            {
                string k = w.ToLowerInvariant(); int n; l.TagOnly.TryGetValue(k, out n); l.TagOnly[k] = n + 1;
                l.Preferred.Remove(k); notes.Add("→쿠팡검색어 " + w);
            }
            foreach (var w in draft.Where(w => !final.Contains(w) && !tags.Contains(w)))
            {
                string k = w.ToLowerInvariant(); int n; l.Excluded.TryGetValue(k, out n); l.Excluded[k] = n + 1;
                l.Preferred.Remove(k); notes.Add("-" + w);
            }
            foreach (var w in final.Where(w => !draft.Contains(w)))
            {
                string k = w.ToLowerInvariant(); int n; l.Preferred.TryGetValue(k, out n); l.Preferred[k] = n + 1;
                l.Excluded.Remove(k); notes.Add("+" + w);
            }
            if (!string.IsNullOrEmpty(job.Seed) && job.Seed != job.DraftSeed)
            {
                // 상품명 단어 중 새 시작 단어를 포함하는 단어(없으면 첫 단어)에 연결
                var words = Regex.Split(job.Name ?? "", @"\s+").Where(w => w.Length > 0).ToList();
                var hit = words.FirstOrDefault(w => w.Contains(job.Seed)) ?? words.FirstOrDefault(w => !string.Equals(w, job.Brand, StringComparison.OrdinalIgnoreCase));
                if (hit != null) { l.SeedFor[Regex.Replace(hit, @"[^0-9A-Za-z가-힣]", "").ToLowerInvariant()] = job.Seed; notes.Add("시작단어 " + job.DraftSeed + "→" + job.Seed); }
            }
            if (job.Category != null && job.NaverCat != job.DraftNaverCat && !string.IsNullOrEmpty(job.NaverCat)) { l.NaverCatFor[job.Category] = job.NaverCat; notes.Add("네이버 카테고리 " + job.NaverCat); }
            if (job.Category != null && job.CoupangCat != job.DraftCoupangCat && !string.IsNullOrEmpty(job.CoupangCat)) { l.CoupangCatFor[job.Category] = job.CoupangCat; notes.Add("쿠팡 카테고리 " + job.CoupangCat); }
            if (notes.Count > 0) l.History.Add(DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " [" + job.Code + "] " + string.Join(", ", notes));
            if (l.History.Count > 500) l.History.RemoveRange(0, l.History.Count - 500);
        }
    }
}
