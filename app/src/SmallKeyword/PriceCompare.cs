using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SmallKeyword
{
    public class PageResult
    {
        public long Total = -1;   // "전체 N" (검색 결과 없음 = 0, 못 읽음 = -1)
        public List<string> Titles = new List<string>();
        public List<bool> Ads = new List<bool>();
        public List<string> Brands = new List<string>(); // 필터의 브랜드·제조사 이름 (키워드에서 뺄 때 씀)
        public List<string> Categories = new List<string>(); // 상품마다 카테고리 경로 (식품>건강식품>홍삼>홍삼액)
    }

    // 네이버가 짧은 시간에 너무 많이 읽었다고 잠시 막은 경우
    public class NaverBlocked : Exception
    {
        public NaverBlocked() : base("네이버가 쇼핑 접속을 잠시 막았습니다 (짧은 시간에 너무 많이 읽음). " + NaverPace.BlockedUntil.ToString("HH:mm") + "쯤 막힌 곳부터 자동으로 이어서 합니다. 프로그램은 켜 두세요.") { }
    }

    // 네이버 쇼핑을 읽는 속도 조절: 읽은 시각을 기억해 간격과 한 시간 횟수를 지키고, 막히면 그만큼 더 천천히 읽음
    public static class NaverPace
    {
        public class Block { public long At; public int In10, In60, InDay; }
        public class State
        {
            public List<long> Reads = new List<long>();   // 최근 24시간에 읽은 시각 (UTC 초)
            public List<Block> Blocks = new List<Block>();
            public int HourCap = MaxCap; public double Slow = 1; public long Until; public int Streak;
        }
        public const int MaxCap = 150, MinCap = 40;       // 한 시간에 읽는 최대 횟수
        public static string FilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "naver_pace.json");
        public static Func<DateTime> Clock = () => DateTime.UtcNow;
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        static readonly Random rnd = new Random();
        static readonly object gate = new object();
        static State st;
        static long Now { get { return (long)(Clock() - Epoch).TotalSeconds; } }

        public static void Reload() { lock (gate) st = null; }
        static State S()
        {
            if (st != null) return st;
            try { if (File.Exists(FilePath)) st = new JavaScriptSerializer().Deserialize<State>(File.ReadAllText(FilePath, System.Text.Encoding.UTF8)); } catch { }
            if (st == null) st = new State();
            if (st.Reads == null) st.Reads = new List<long>();
            if (st.Blocks == null) st.Blocks = new List<Block>();
            return st;
        }
        static void Save()
        {
            try
            {
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(st), new System.Text.UTF8Encoding(false));
                if (File.Exists(FilePath)) File.Delete(FilePath);
                File.Move(tmp, FilePath);
            }
            catch { }
        }

        public static DateTime BlockedUntil { get { lock (gate) return Epoch.AddSeconds(S().Until).ToLocalTime(); } }
        public static bool IsBlocked { get { lock (gate) return S().Until > Now; } }
        public static void ClearBlock() { lock (gate) { S().Until = 0; Save(); } }

        static double DaysSinceBlock(State s) { return s.Blocks.Count == 0 ? 0 : Math.Max(0, (Now - s.Blocks.Last().At) / 86400.0); }
        // 막힌 뒤 줄인 횟수는 막히지 않고 하루가 지날 때마다 조금씩 되돌림
        public static int Cap { get { lock (gate) { var s = S(); return Math.Max(MinCap, Math.Min(MaxCap, s.HourCap + (int)(10 * Math.Floor(DaysSinceBlock(s))))); } } }
        static double SlowNow(State s) { return Math.Max(1, s.Slow - 0.1 * Math.Floor(DaysSinceBlock(s))); }

        // 다음에 읽기 전 기다릴 초
        public static int WaitSeconds()
        {
            lock (gate)
            {
                var s = S(); long now = Now;
                if (s.Reads.Count == 0) return 0;
                double gap = (6 + rnd.NextDouble() * 4) * SlowNow(s);
                double wait = s.Reads.Last() + gap - now;
                var hour = s.Reads.Where(t => t > now - 3600).ToList();
                int cap = Cap;
                if (hour.Count >= cap) wait = Math.Max(wait, hour[hour.Count - cap] + 3600 - now + 1);
                return (int)Math.Max(0, Math.Min(3600, Math.Ceiling(wait)));
            }
        }
        public static void Record()
        {
            lock (gate) { var s = S(); long now = Now; s.Reads.RemoveAll(t => t < now - 86400 || t > now); s.Reads.Add(now); Save(); }
        }
        // 막힘: 45분 쉼. 다시 시작하자마자 또 막히면 90분, 3시간으로 늘림
        public static void OnBlocked()
        {
            lock (gate)
            {
                var s = S(); long now = Now;
                var b = new Block { At = now, In10 = s.Reads.Count(t => t > now - 600), In60 = s.Reads.Count(t => t > now - 3600), InDay = s.Reads.Count };
                bool again = s.Blocks.Count > 0 && s.Reads.Count(t => t > s.Blocks.Last().At) <= 10;
                int cap = Cap; double slow = SlowNow(s);
                s.Streak = again ? Math.Min(2, s.Streak + 1) : 0;
                if (!again) { s.HourCap = Math.Max(MinCap, Math.Min(cap, (int)(Math.Min(cap, b.In60) * 0.7))); s.Slow = Math.Min(2.5, slow * 1.3); }
                else { s.HourCap = cap; s.Slow = slow; }
                s.Blocks.Add(b); if (s.Blocks.Count > 30) s.Blocks.RemoveAt(0);
                s.Until = now + 45 * 60 * (1 << s.Streak);
                Save();
            }
        }
        public static async Task Wait(Action<string> report, Func<bool> cancelled)
        {
            int w = WaitSeconds();
            for (int left = w; left > 0 && !cancelled(); left--)
            {
                if (w > 20 && report != null && (left == w || left % 10 == 0))
                    report("네이버에 막히지 않게 쉬는 중 (" + (left >= 60 ? (left + 59) / 60 + "분" : left + "초") + " 뒤 이어서)");
                await Task.Delay(1000);
            }
        }
    }

    // 네이버 가격비교 검색 화면 (search.shopping.naver.com/search/all) 을 프로그램 안 브라우저로 열어 읽음
    public class PriceCompare
    {
        const string Host = "search.shopping.naver.com";

        // 전체 상품 수 + 상품명 (광고 포함, 화면 순서대로). 보안 확인 화면이면 state = captcha
        const string ReadJs = @"(() => {
  const body = document.body ? document.body.innerText : '';
  if (body.slice(0, 600).indexOf('보안 확인') >= 0) return { state: 'captcha' };
  if (body.indexOf('접속이 일시적으로 제한') >= 0) return { state: 'blocked' };
  let total = -1;
  for (const a of document.querySelectorAll('[class*=""subFilter_filter""]')) {
    const t = (a.innerText || '').replace(/\s+/g, '');
    if (t.indexOf('전체') === 0) { const n = a.querySelector('[class*=""subFilter_num""]'); if (n) { total = parseInt(n.innerText.replace(/[^0-9]/g, ''), 10); break; } }
  }
  const noResult = /검색결과가 없습니다|검색 결과가 없습니다/.test(body);
  if (total < 0 && noResult) total = 0;
  const items = [...document.querySelectorAll('[class*=""product_title__""], [class*=""adProduct_title__""]')].map(el => ({
    t: el.innerText.replace(/^\s*예약\s*/, '').replace(/\s+/g, ' ').trim(),
    ad: (el.className || '').indexOf('adProduct') >= 0
  })).filter(x => x.t);
  const brands = [];
  for (const col of document.querySelectorAll('[class*=""filterWrapper_finder_col__""]')) {
    const h = col.querySelector('[class*=""filterWrapper_finder_tit__""]');
    if (!h || !/브랜드|제조사/.test(h.innerText)) continue;
    for (const a of col.querySelectorAll('a, button, label, li')) { const t = (a.innerText || '').trim(); if (t && t.length <= 20 && !/더보기|브랜드|제조사/.test(t)) brands.push(t); }
  }
  const cats = [...document.querySelectorAll('[class*=""product_depth__""]')].map(d => [...d.querySelectorAll('[class*=""product_category__""]')].map(x => x.innerText.trim()).filter(x => x).join('>')).filter(x => x);
  const inp = document.querySelector('input[name=""query""], input[type=""search""]');
  const q = new URLSearchParams(location.search).get('query') || '';
  return { state: total >= 0 || items.length > 0 ? 'ok' : 'loading', total: total, items: items, brands: [...new Set(brands)], cats: cats, q: q, input: inp ? inp.value : null };
})()";

        readonly WebView2 view;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        public PriceCompare(WebView2 view) { this.view = view; }

        // 상품명 키워드 추출기와 같은 브라우저 저장소를 써서 네이버 로그인을 함께 씀
        public static string ProfileDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProductKeyword", "WebView2"); }
        }

        public bool Ready { get { return view.CoreWebView2 != null; } }

        public async Task Init()
        {
            if (Ready) return;
            var env = await CoreWebView2Environment.CreateAsync(null, ProfileDir);
            await view.EnsureCoreWebView2Async(env);
        }

        // catId: 네이버 쇼핑 카테고리 번호 (스마트스토어 카테고리와 같은 번호). 주면 그 카테고리 안에서만 검색
        public static string SearchUrl(string query, string catId = null, int pageIndex = 1)
        {
            string url = "https://" + Host + "/search/all?query=" + Uri.EscapeDataString(query);
            if (!string.IsNullOrEmpty(catId)) url += "&catId=" + Uri.EscapeDataString(catId);
            if (pageIndex > 1) url += "&pagingIndex=" + pageIndex;
            return url;
        }

        public void OpenLogin()
        {
            view.CoreWebView2.Navigate("https://nid.naver.com/nidlogin.login?url=" + Uri.EscapeDataString("https://shopping.naver.com/"));
        }

        // withTitles: 1페이지 상품명까지 (아래로 내려가며 40개를 다 불러옴). 아니면 전체 상품 수만
        // needCats: 상품마다 카테고리 경로까지 (5개 이상 보일 때까지 조금 기다리고 내림)
        // ── 조회 결과 저장 (7일): 같은 검색어를 상품마다 다시 열지 않아 네이버 보안 확인이 덜 뜸 ──
        //  상품수·카테고리만 본 결과는 잘 안 바뀌므로 30일, 상품명까지 읽은 1~3페이지는 14일
        public static int CacheDays = 30, TitleDays = 14;
        const int CacheMax = 4000;
        static bool Fresh(CacheEntry e, bool withTitles) { return (DateTime.Now - e.At).TotalDays < (withTitles ? TitleDays : CacheDays); }
        public static int CacheHits;   // 이번 실행에서 저장된 결과를 다시 쓴 횟수
        public bool LastCached;        // 방금 Read 가 저장된 결과였는지 (그러면 다음 조회 전 기다릴 필요 없음)
        public class CacheEntry { public DateTime At; public PageResult Page; public bool Titles, Cats, CatsTried; }   // CatsTried = 카테고리를 찾아 끝까지 내려 봤음 (적게 나와도 다시 열지 않음)
        static Dictionary<string, CacheEntry> cache;
        static readonly object cacheLock = new object();
        static string CachePath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "naver_cache.json"); } }

        static string CacheKey(string query, string catId, int pageIndex)
        {
            string q = System.Text.RegularExpressions.Regex.Replace((query ?? "").Trim().ToLowerInvariant(), @"\s+", " ");
            return q + "|" + (catId ?? "") + "|" + pageIndex;
        }

        static void LoadCache()
        {
            if (cache != null) return;
            cache = new Dictionary<string, CacheEntry>();
            try
            {
                if (!File.Exists(CachePath)) return;
                var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var d = js.Deserialize<Dictionary<string, CacheEntry>>(File.ReadAllText(CachePath, System.Text.Encoding.UTF8));
                if (d != null) foreach (var kv in d) if (kv.Value != null && (kv.Value.At = kv.Value.At.ToLocalTime()) != DateTime.MinValue && kv.Value.Page != null && (DateTime.Now - kv.Value.At).TotalDays < CacheDays) cache[kv.Key] = kv.Value;
            }
            catch { cache = new Dictionary<string, CacheEntry>(); }
        }

        static void SaveCache()
        {
            try
            {
                var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                string tmp = CachePath + ".tmp";
                File.WriteAllText(tmp, js.Serialize(cache), new System.Text.UTF8Encoding(false));
                if (File.Exists(CachePath)) File.Delete(CachePath);
                File.Move(tmp, CachePath);
            }
            catch { }
        }

        public static void ClearCache()
        {
            lock (cacheLock) { cache = new Dictionary<string, CacheEntry>(); try { File.Delete(CachePath); } catch { } }
        }

        public async Task<PageResult> Read(string query, bool withTitles, Action<string> report, Func<bool> cancelled, string catId = null, bool needCats = false, int pageIndex = 1)
        {
            LastCached = false;
            string key = CacheKey(query, catId, pageIndex);
            lock (cacheLock)
            {
                LoadCache();
                CacheEntry e;
                // 저장된 결과가 이번에 필요한 만큼(상품명·카테고리) 들어 있으면 네이버를 열지 않고 그대로 씀
                if (cache.TryGetValue(key, out e) && Fresh(e, withTitles)
                    && (!withTitles || e.Titles) && (!needCats || e.Cats || e.CatsTried || e.Page.Total == 0))
                {
                    CacheHits++; LastCached = true;
                    if (report != null) report("'" + query + "' 은 " + (int)Math.Max(0, (DateTime.Now - e.At).TotalDays) + "일 전에 찾은 결과를 다시 씀");
                    return e.Page;
                }
            }
            var page = await ReadLive(query, withTitles, report, cancelled, catId, needCats, pageIndex);
            if (page != null && page.Total >= 0)
            {
                lock (cacheLock)
                {
                    CacheEntry old;
                    bool hasCats = page.Categories.Count >= 3;
                    // 이미 더 많이 읽어 둔 결과(상품명·카테고리 포함)가 있으면 덮어쓰지 않음
                    if (!(cache.TryGetValue(key, out old) && Fresh(old, true) && (old.Titles && !withTitles) && (old.Cats || !hasCats)))
                    {
                        // 상품명을 쓰지 않는 조회는 상품명을 빼고 저장 (저장 파일이 커지지 않게)
                        var keep = withTitles ? page : new PageResult { Total = page.Total, Brands = page.Brands, Categories = page.Categories };
                        cache[key] = new CacheEntry { At = DateTime.Now, Page = keep, Titles = withTitles, Cats = hasCats, CatsTried = needCats || withTitles };
                        if (cache.Count > CacheMax) foreach (var k in cache.OrderBy(kv => kv.Value.At).Take(cache.Count - CacheMax).Select(kv => kv.Key).ToList()) cache.Remove(k);
                        SaveCache();
                    }
                }
            }
            return page;
        }

        // 휴대폰 앱에서 네이버 로그인 중이면 작업 화면을 쓰지 않고 기다림 (같은 작업 화면에서 로그인함)
        public static volatile bool LoginHold;
        public static async Task WaitLogin(Action<string> report)
        {
            for (int i = 0; LoginHold && i < 600; i++)   // 최대 10분
            {
                if (i % 10 == 0 && report != null) report("네이버 로그인 중이라 잠시 기다립니다...");
                await Task.Delay(1000);
            }
        }

        async Task<PageResult> ReadLive(string query, bool withTitles, Action<string> report, Func<bool> cancelled, string catId, bool needCats, int pageIndex)
        {
            int catTries = 0;
            await WaitLogin(report);
            if (NaverPace.IsBlocked) throw new NaverBlocked();   // 막힌 동안에는 열지 않음 (열면 더 오래 막힘)
            await NaverPace.Wait(report, cancelled);
            if (cancelled()) return null;
            await WaitLogin(report);
            await Navigate(SearchUrl(query, catId, pageIndex));
            DateTime giveUp = DateTime.Now.AddMinutes(10);
            int lastCount = -1, still = 0, waits = 0, stale = 0;
            while (true)
            {
                if (cancelled()) return null;
                if (LoginHold)
                {
                    await WaitLogin(report);
                    await Navigate(SearchUrl(query, catId, pageIndex));
                    giveUp = DateTime.Now.AddMinutes(10); waits = 0; stale = 0;
                    continue;
                }
                if (DateTime.Now > giveUp) throw new Exception("10분 동안 화면이 나오지 않아 멈췄습니다.");
                var r = await Eval(ReadJs);
                string state = r == null ? "loading" : Convert.ToString(r["state"]);
                if (state == "captcha")
                {
                    report("네이버 보안 확인이 나왔습니다. 왼쪽 아래 작업 화면에서 풀어 주세요 ([크게]를 누르면 크게 보입니다).");
                    await Task.Delay(1000);
                    continue;
                }
                if (state == "blocked") { NaverPace.OnBlocked(); throw new NaverBlocked(); }
                if (state != "ok") { if (++waits > 40) throw new Exception("'" + query + "' 화면을 읽지 못했습니다."); await Task.Delay(500); continue; }
                // 화면이 정말 이 검색어 결과인지 (주소·검색창이 다르면 이전 검색 화면이 남아 있는 것 → 기다렸다가 다시 열기)
                string shownQ = Convert.ToString(r.ContainsKey("q") ? r["q"] : ""), shownInput = r.ContainsKey("input") && r["input"] != null ? Convert.ToString(r["input"]) : null;
                if (!SameQuery(shownQ, query) || (shownInput != null && shownInput.Length > 0 && !SameQuery(shownInput, query)))
                {
                    if (++stale > 6) throw new Exception("'" + query + "' 검색 화면으로 바뀌지 않습니다.");
                    await Task.Delay(800);
                    if (stale % 3 == 0) await NaverPace.Wait(report, cancelled);
                    if (stale % 3 == 0) await Navigate(SearchUrl(query, catId, pageIndex));
                    continue;
                }

                var page = new PageResult { Total = Convert.ToInt64(r["total"]) };
                object bl;
                if (r.TryGetValue("brands", out bl) && bl is IEnumerable) foreach (var b in (IEnumerable)bl) page.Brands.Add(Convert.ToString(b));
                if (r.TryGetValue("cats", out bl) && bl is IEnumerable) foreach (var c in (IEnumerable)bl) page.Categories.Add(Convert.ToString(c));
                foreach (var o in ((IEnumerable)r["items"]).Cast<Dictionary<string, object>>())
                {
                    page.Titles.Add(Convert.ToString(o["t"]));
                    page.Ads.Add(Convert.ToBoolean(o["ad"]));
                }
                // 카테고리는 10개 이상 보일 때까지 내리며 읽음 (몇 개만 보고 판단하면 틀리기 쉬움)
                if (!withTitles && needCats && page.Total > 0 && page.Categories.Count < 10 && catTries++ < 20)
                {
                    await Eval("window.scrollBy(0, 700)");
                    await Task.Delay(500);
                    continue;
                }
                if (!withTitles || page.Total == 0) return page;

                int organic = page.Ads.Count(a => !a);
                if (organic >= 40) { await Eval("window.scrollTo(0, 0)"); return page; }
                if (organic == lastCount) still++; else { still = 0; lastCount = organic; }
                if (still >= 8) { await Eval("window.scrollTo(0, 0)"); return page; } // 상품이 40개보다 적은 검색어
                await Eval("window.scrollBy(0, 1500)");
                await Task.Delay(500);
            }
        }

        static bool SameQuery(string a, string b)
        {
            Func<string, string> k = x => System.Text.RegularExpressions.Regex.Replace(x ?? "", @"\s+", "").ToLowerInvariant();
            return k(a) == k(b);
        }

        async Task Navigate(string url)
        {
            NaverPace.Record();
            var done = new TaskCompletionSource<bool>();
            EventHandler<CoreWebView2NavigationCompletedEventArgs> h = (s, e) => done.TrySetResult(true);
            view.CoreWebView2.NavigationCompleted += h;
            try
            {
                view.CoreWebView2.Navigate(url);
                await Task.WhenAny(done.Task, Task.Delay(30000));
            }
            finally { view.CoreWebView2.NavigationCompleted -= h; }
        }

        async Task<Dictionary<string, object>> Eval(string js)
        {
            return json.DeserializeObject(await view.CoreWebView2.ExecuteScriptAsync(js)) as Dictionary<string, object>;
        }
    }
}
