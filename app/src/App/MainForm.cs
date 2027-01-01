using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using SmallKeyword;

namespace SalesTool
{
    public class MainForm : Form
    {
        static readonly string[] NameKeys = { "n1_1", "n1_2", "c1", "n2_1", "n2_2", "c2", "n3_1", "n3_2", "c3" };

        AppSettings set;
        Learned learned;
        List<Job> jobs;
        Pipeline pipeline;
        MsgoodWeb msgood;
        bool pumping, paused;
        Job current;

        TextBox codesBox;
        Label todayLabel, statusLabel;
        ComboBox orderBox;
        ListView list;
        // 왼쪽 목록 보기: 작업 중(대기·검토·오류…) / 등록 완료 — 등록 완료 상품이 쌓여도 작업 목록이 길어지지 않게
        TabControl listTabs;
        TabPage workListTab, doneListTab;
        Button registerAllReviewButton, reRegisterDoneButton;
        bool ShowingDone { get { return listTabs != null && listTabs.SelectedTab == doneListTab; } }
        TabControl tabs;
        TabPage reviewTab, msgoodTab, settingsTab, learnTab, stockTab;
        TextBox stockLog;
        readonly System.Windows.Forms.Timer stockTimer = new System.Windows.Forms.Timer { Interval = 6 * 60 * 60 * 1000 };
        bool stockBusy, orderBusy;
        readonly MobileServer mobile = new MobileServer();
        readonly List<string> recentLog = new List<string>();
        void Phone(string m) { AppEvents.Add(m); TelegramNotify.Send(m); }   // 휴대폰 앱 알림 (+ 텔레그램)
        // 자동 발주 시각: msgood 발주 마감(1차 09:30, 2차 11:00, 3차 14:00) 5분 전에 모아서 발주, 송장은 19:00 한 번에
        static readonly (TimeSpan At, string Name, bool Track)[] OrderSlots = {
            (new TimeSpan(9, 25, 0), "1차 발주", false), (new TimeSpan(10, 55, 0), "2차 발주", false),
            (new TimeSpan(13, 55, 0), "3차 발주", false), (new TimeSpan(19, 0, 0), "송장 입력", true) };
        public const string OrderScheduleText = "평일 1차 09:25 · 2차 10:55 · 3차 13:55 발주 · 송장 19:00 · 적립금 부족 알림: 적립(09:15·10:30·11:30·13:30) 10분 전 · 매일 08:50 점검 알림";
        readonly System.Windows.Forms.Timer orderTimer = new System.Windows.Forms.Timer { Interval = 30 * 1000 };
        readonly HashSet<string> slotsDone = new HashSet<string>();   // "날짜 시각" (오늘 이미 한 차수)
        // msgood 적립금 적립 시각(1차 09:15 · 2차 10:30 · 3차 11:30 · 4차 13:30). 10분 전에 대기 주문을 미리보기로 올려 보고
        // 적립금이 모자라면 알림 (발주는 하지 않음)
        static readonly (TimeSpan At, string Name)[] CreditSlots = {
            (new TimeSpan(9, 15, 0), "1차 적립"), (new TimeSpan(10, 30, 0), "2차 적립"), (new TimeSpan(11, 30, 0), "3차 적립"), (new TimeSpan(13, 30, 0), "4차 적립") };

        // 다음 발주 차수 이름과 시각 (알림 문구용)
        static bool Weekend(DateTime d) { return d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday; }   // msgood 은 주말 발주 안 받음

        // 발주(-15분~+25분)·적립금 확인(-20분~적립 시각) 근처인지
        static bool NearOrderSlot(DateTime now)
        {
            var t = now.TimeOfDay;
            if (OrderSlots.Any(s => t >= s.At - TimeSpan.FromMinutes(15) && t < s.At + TimeSpan.FromMinutes(25))) return true;
            return CreditSlots.Any(c => t >= c.At - TimeSpan.FromMinutes(20) && t < c.At + TimeSpan.FromMinutes(5));
        }

        DateTime orderRetryAt = DateTime.MinValue;
        // 끝낸 차수는 파일에도 적음: 껐다 켜도 같은 차수를 다시 하지 않고, 놓친 차수를 알 수 있게
        void SlotDone(string key) { slotsDone.Add(key); SlotStarted(key); }
        static void SlotStarted(string key)
        {
            var r = OrderSync.LoadRecord(); if (r.Slots.Contains(key)) return;
            r.Slots.Add(key); while (r.Slots.Count > 20) r.Slots.RemoveAt(0); OrderSync.SaveRecord(r);
        }
        static DateTime LastOrderSlot(DateTime now)
        {
            for (var d = now.Date; ; d = d.AddDays(-1))
                if (!Weekend(d)) foreach (var s in OrderSlots.Where(x => !x.Track).Reverse()) if (d.Add(s.At) <= now) return d.Add(s.At);
        }
        // 발주 시각에 프로그램이 꺼져 있었거나 PC가 절전이면 그 차수를 통째로 놓침 → 대기 주문이 있으면 알림
        async Task MissedSlots(DateTime now)
        {
            if (orderBusy) return;
            var rec = OrderSync.LoadRecord();
            var missed = OrderSlots.Where(s => !s.Track && now.TimeOfDay >= s.At + TimeSpan.FromMinutes(20) && !rec.Slots.Contains(now.ToString("yyyy-MM-dd") + " " + s.At)).ToList();
            if (missed.Count == 0) return;
            foreach (var s in missed) SlotDone(now.ToString("yyyy-MM-dd") + " " + s.At);
            string names = string.Join(", ", missed.Select(s => s.Name + " " + now.Date.Add(s.At).ToString("HH:mm")));
            StockLog("※ 놓친 차수: " + names + " (그 시각에 판매도구가 꺼져 있었거나 PC가 절전이었음)");
            orderBusy = true;
            try
            {
                var problems = new List<string>(); var held = new List<StoreOrder>();
                var orders = await Task.Run(() => OrderSync.FetchNew(set, StockLog, problems, held));
                ReportMissing(orders, held, problems);
                int n = orders.Count(o => o.Problem == null);
                if (n > 0) OrderAlert("missed" + names, "발주 시각을 놓쳤습니다", names + "에 판매도구가 꺼져 있었거나 PC가 절전 상태였습니다.\n대기 주문 " + n + "건은 " + NextOrderSlot() + "에 발주합니다.");
            }
            catch (Exception ex) { StockLog("주문 확인 오류: " + ex.Message); }
            finally { orderBusy = false; }
        }

        static string NextOrderSlot()
        {
            var now = DateTime.Now;
            if (!Weekend(now)) foreach (var s in OrderSlots.Where(x => !x.Track)) if (now.TimeOfDay < s.At) return s.Name + " " + now.Date.Add(s.At).ToString("HH:mm");
            var d = now.Date.AddDays(1);
            while (Weekend(d)) d = d.AddDays(1);
            return (d == now.Date.AddDays(1) ? "내일" : d.ToString("M/d") + "(" + "일월화수목금토"[(int)d.DayOfWeek] + ")") + " 1차 발주 09:25";
        }
        SplitContainer leftSplit;   // 왼쪽: 위 = 대기열, 아래 = 작업 화면(네이버 쇼핑을 읽는 브라우저)
        bool workBig;
        WebView2 msgoodView, naverView;
        DateTime lastCaptchaAlert = DateTime.MinValue;
        Panel review;
        Button continueButton;
        SplitContainer split;

        public MainForm()
        {
            Text = "판매도구";
            Font = new Font("맑은 고딕", 9.5f);
            ClientSize = new Size(1400, 900);
            MinimumSize = new Size(1100, 700);
            StartPosition = FormStartPosition.CenterScreen;

            set = Store.LoadSettings();
            learned = Store.Load<Learned>(Store.LearnPath);
            jobs = Store.LoadJobs();
            // 예전 규칙으로 만든 초안(아직 등록 전)은 프로그램이 알아서 새 규칙으로 다시 만듦
            foreach (var j in jobs.Where(j => j.Status == "검토 대기" && j.RulesVersion < Pipeline.RulesVersion))
            { j.Status = "대기"; j.Pending = null; j.Stage = 0; j.Step = "새 규칙으로 다시 만듦"; Store.SaveJob(j); }
            // 이미 만든 초안의 쿠팡 검색어도 정리 (추천·효과·효능 빼기, 띄어쓰기만 다른 것 하나만)
            foreach (var j in jobs.Where(j => j.Status != "등록 완료")) { if (TagClean.Fix(j)) Store.SaveJob(j); }

            // ── 위: 상품번호 넣기
            var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(8, 8, 8, 0), WrapContents = false };
            codesBox = new TextBox { Width = 300, Margin = new Padding(0, 3, 6, 0) };
            codesBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; AddCodes(); } };
            orderBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, Margin = new Padding(0, 3, 6, 0) };
            orderBox.Items.AddRange(Orders.All);
            orderBox.SelectedItem = set.OrderMode;
            orderBox.SelectedIndexChanged += (s, e) => { set.OrderMode = (string)orderBox.SelectedItem; Store.Save(Store.SettingsPath, set); };
            todayLabel = new Label { AutoSize = true, Margin = new Padding(8, 7, 12, 0), ForeColor = Color.DimGray };
            continueButton = Btn("계속", async () => { Unpause(); await QueuePriceIfLoggedIn(); Pump(); });
            continueButton.Visible = false;
            var naverLogin = Btn("네이버 로그인", async () =>
            {
                if (naverView.CoreWebView2 == null) return;
                // 이미 로그인돼 있으면 다시 로그인 화면을 열지 않음 (네이버 로그인 쿠키 NID_AUT 가 있으면 로그인 상태)
                var cookies = await naverView.CoreWebView2.CookieManager.GetCookiesAsync("https://nid.naver.com");
                if (cookies.Any(c => c.Name == "NID_AUT" && !string.IsNullOrEmpty(c.Value)))
                {
                    UpdateNaverLoginButton(true);
                    Status("네이버에 이미 로그인돼 있습니다.");
                    MessageBox.Show(this, "네이버에 이미 로그인돼 있습니다.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                WorkBig(true);
                naverView.CoreWebView2.Navigate("https://nid.naver.com/nidlogin.login?url=" + Uri.EscapeDataString("https://shopping.naver.com/"));
                Status("왼쪽 아래 작업 화면에서 네이버에 로그인하세요. 로그인 상태는 저장됩니다. 다 되면 [작게]를 누르세요.");
            });
            naverLoginBtn = naverLogin;
            naverLogin.Font = new Font(naverLogin.Font, FontStyle.Bold);
            // 로그인 상태를 버튼에 표시 (1분마다 확인)
            var naverLoginTimer = new System.Windows.Forms.Timer { Interval = 60000 };
            naverLoginTimer.Tick += async (s, e) => await RefreshNaverLoginButton();
            naverLoginTimer.Start();
            var msgoodLogin = Btn("msgood4u 로그인", () =>
            {
                if (msgoodView.CoreWebView2 == null) return;
                tabs.SelectedTab = msgoodTab;
                var cred = MsgoodCred.Load("1") ?? MsgoodCred.Load("2") ?? MsgoodCred.Load("3");
                if (cred != null && cred.HasMember) { var t = msgood.AutoLogin(Status, cred).ContinueWith(_ => BeginInvoke(new Action(async () => await QueuePriceIfLoggedIn()))); return; }
                msgoodView.CoreWebView2.Navigate(MsgoodWeb.Home);
                Status("[msgood4u] 탭에서 로그인하세요. [설정]에 계정별 아이디·비밀번호를 저장해 두면 다음부터 자동으로 로그인합니다.");
            });
            top.Controls.AddRange(new Control[] { Lbl("msgood4u 상품번호"), codesBox, Btn("대기열에 추가", AddCodes), todayLabel, Lbl("키워드 순서"), orderBox, naverLogin, msgoodLogin, continueButton });

            statusLabel = new Label { Dock = DockStyle.Bottom, Height = 26, Padding = new Padding(8, 5, 0, 0), BackColor = Color.FromArgb(245, 245, 245),
                Text = "상품번호를 넣고 Enter (여러 개는 띄어쓰기나 쉼표로). 하나씩 순서대로 초안을 만들고, 검토 대기가 되면 확인 후 [등록]을 누르세요." };

            // ── 왼쪽: 대기열
            list = new CheckList { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, CheckBoxes = true };
            list.Columns.Add("☐ 상품번호", 100); list.Columns.Add("상태", 140); list.Columns.Add("상품명", 260);
            list.SelectedIndexChanged += (s, e) => { if (refreshingList || list.SelectedItems.Count == 0) return; var sj = (Job)list.SelectedItems[0].Tag; if (sj != current || review.Controls.Count == 0) ShowJob(sj); };
            list.ItemChecked += (s, e) =>
            {
                if (refreshingList || e.Item.Tag == null) return;
                string c = ((Job)e.Item.Tag).Code;
                if (e.Item.Checked) checkedCodes.Add(c); else checkedCodes.Remove(c);
                UpdateRemoveButton();
            };
            // 맨 앞 칸 제목을 누르면 보이는 상품 모두 체크 / 모두 풀기
            list.ColumnClick += (s, e) => { if (e.Column == 0) CheckAll(!(list.Items.Count > 0 && list.Items.Cast<ListViewItem>().All(x => x.Checked))); };
            listTabs = new TabControl { Dock = DockStyle.Top, Height = 24 };
            workListTab = new TabPage("작업 중"); doneListTab = new TabPage("등록 완료");
            listTabs.TabPages.AddRange(new[] { workListTab, doneListTab });
            listTabs.SelectedIndexChanged += (s, e) => { checkedCodes.Clear(); RefreshList(); UpdateListButtons(); };
            var leftButtons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 36, Padding = new Padding(4) };
            registerAllReviewButton = Btn("검토 대기 전체 등록", async () => { await RegisterAllReview(true); });
            reRegisterDoneButton = Btn("등록 완료 전체 다시 등록", async () => { await ReRegisterAllDone(true); });
            reRegisterDoneButton.Visible = false;
            naverOnlyLeft = Btn("검토대기 전체 네이버만 등록", async () => { await RegisterAllReview(true, "naver"); });
            naverOnlyLeft.BackColor = Color.FromArgb(225, 245, 228); naverOnlyLeft.ForeColor = Color.FromArgb(0, 110, 40);
            coupangOnlyLeft = Btn("검토대기 전체 쿠팡만 등록", async () => { await RegisterAllReview(true, "coupang"); });
            coupangOnlyLeft.BackColor = Color.FromArgb(255, 236, 230); coupangOnlyLeft.ForeColor = Color.FromArgb(190, 50, 20);
            leftButtons.Controls.AddRange(new Control[] {
                registerAllReviewButton, reRegisterDoneButton, naverOnlyLeft, coupangOnlyLeft,
                Btn("쿠팡 반려 고치기", async () => { await FixRejectedCoupang(true); }),
                Btn("다시 만들기", () => { var j = Selected(); if (j != null && j.Status != "진행 중") { ResetJob(j); Pump(); } }),
                removeButton = Btn("목록에서 지우기", RemoveSelected),
                Btn("폴더 열기", () => { var j = Selected(); string d = j != null ? Store.JobDir(j.Code) : Store.JobsDir; Directory.CreateDirectory(d); Process.Start("explorer.exe", "\"" + d + "\""); }),
                Btn("검토 대기 엑셀로", () =>
                {
                    try
                    {
                        string f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "검토대기_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".xlsx");
                        string r = ReviewExport.Export(jobs, f);
                        Status("검토 대기 상품을 엑셀로 저장했습니다: " + r);
                        Process.Start("explorer.exe", "/select,\"" + f + "\"");
                    }
                    catch (Exception ex) { MessageBox.Show(this, "엑셀로 저장하지 못했습니다: " + ex.Message, Text); }
                }) });
            // 작업 화면: 프로그램이 네이버 쇼핑·쿠팡을 읽는 브라우저 (가격비교 화면은 보여야 읽히므로 늘 보이는 곳에 둠)
            naverView = new WebView2 { Dock = DockStyle.Fill };
            var workHead = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 30, Padding = new Padding(4, 3, 4, 0), WrapContents = false, BackColor = Color.FromArgb(240, 244, 250) };
            Button bigButton = null;
            bigButton = Btn("크게", () => { WorkBig(!workBig); bigButton.Text = workBig ? "작게" : "크게"; });
            workHead.Controls.Add(new Label { AutoSize = true, Margin = new Padding(2, 6, 6, 0), Text = "작업 화면 (보안 확인이 나오면 여기서 풀어 주세요)", ForeColor = Color.FromArgb(30, 60, 120) });
            workHead.Controls.Add(bigButton);
            leftSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
            // 버튼이 많아 두 줄로 넘어가면 줄 수만큼 높이를 늘림 (36px 고정이면 둘째 줄 버튼이 가려져 안 보임)
            EventHandler fitButtons = null;
            fitButtons = (s, e) =>
            {
                if (leftButtons.Width <= 0) return;
                int b0 = 0; foreach (Control x in leftButtons.Controls) if (x.Visible) b0 = Math.Max(b0, x.Bottom + x.Margin.Bottom);
                int h = Math.Max(36, b0 + leftButtons.Padding.Bottom + 2);
                if (Math.Abs(leftButtons.Height - h) > 1) leftButtons.Height = h;
            };
            leftButtons.SizeChanged += fitButtons; leftButtons.Layout += (s, e) => fitButtons(s, e);
            leftButtons.ControlAdded += (s, e) => fitButtons(s, e);
            foreach (Control c in leftButtons.Controls) c.VisibleChanged += fitButtons;
            leftSplit.Panel1.Controls.Add(list); leftSplit.Panel1.Controls.Add(listTabs); leftSplit.Panel1.Controls.Add(leftButtons);
            leftSplit.Panel2.Controls.Add(naverView); leftSplit.Panel2.Controls.Add(workHead);
            var left = new Panel { Dock = DockStyle.Fill };
            left.Controls.Add(leftSplit);

            // ── 오른쪽: 검토 / 브라우저 / 설정 / 학습
            tabs = new TabControl { Dock = DockStyle.Fill };
            reviewTab = new TabPage("검토");
            review = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(10) };
            reviewTab.Controls.Add(review);
            msgoodTab = new TabPage("msgood4u");
            msgoodView = new WebView2 { Dock = DockStyle.Fill };
            msgoodTab.Controls.Add(msgoodView);
            settingsTab = new TabPage("설정");
            learnTab = new TabPage("학습 내역");
            stockTab = new TabPage("품절·판매");
            tabs.TabPages.AddRange(new[] { reviewTab, msgoodTab, settingsTab, learnTab, stockTab });
            tabs.SelectedIndexChanged += (s, e) => { if (tabs.SelectedTab == learnTab) BuildLearnTab(); };

            split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1 };
            split.Panel1.Controls.Add(left);
            split.Panel2.Controls.Add(tabs);
            Controls.Add(split);
            Controls.Add(statusLabel);
            Controls.Add(top);

            BuildSettingsTab();
            BuildStockTab();
            stockTimer.Tick += async (s, e) => { if (set.AutoStock) await StockRun(true); };
            stockTimer.Start();
            // 쿠팡 광고 키워드: 1시간마다 새 광고 보고서가 있는지 보고 있으면 목록을 만듦
            var adTimer = new System.Windows.Forms.Timer { Interval = 60 * 60 * 1000 };
            adTimer.Tick += async (s, e) => { if (set.AutoAdKw) { try { await Task.Run(() => AdKeywords.RunIfNew(set, StockLog)); } catch (Exception ex) { StockLog("광고 키워드 목록 오류: " + ex.Message); } } };
            adTimer.Start();
            // 자동 발주: 정해진 시각(1·2·3차 마감 5분 전)에만 모아서 발주, 송장은 19시에 한 번에
            // 30초마다 시각을 보고, 그 시각부터 20분 안이면 실행 (PC가 조금 늦게 켜져도). 같은 차수는 하루 한 번
            orderTimer.Tick += async (s, e) =>
            {
                var now = DateTime.Now;
                // 매일 점검 알림: 08:50 이후 하루 한 번 (발주·적립금 확인 시각 근처는 피함)
                if (set.DailyCheckDate != now.ToString("yyyy-MM-dd") && now.TimeOfDay >= new TimeSpan(8, 50, 0) && !orderBusy && !NearOrderSlot(now))
                {
                    set.DailyCheckDate = now.ToString("yyyy-MM-dd"); Store.Save(Store.SettingsPath, set);
                    await DailyCheck();
                }
                if (!set.AutoOrder) return;
                if (Weekend(now)) return;   // 주말: 발주·송장 모두 쉼 (월요일 1차에 모아서)
                foreach (var slot in OrderSlots)
                {
                    string key = now.ToString("yyyy-MM-dd") + " " + slot.At;
                    if (slotsDone.Contains(key) || now.TimeOfDay < slot.At || now.TimeOfDay >= slot.At + TimeSpan.FromMinutes(20)) continue;
                    if (orderBusy || now < orderRetryAt) continue;   // 다른 확인이 끝나면 바로 이어서 (그냥 건너뛰지 않음)
                    StockLog("── " + slot.Name + " (" + now.Date.Add(slot.At).ToString("HH:mm") + ") ──");
                    if (slot.Track) { SlotDone(key); await TrackRun(); }
                    else
                    {
                        orderRetryAt = now.AddMinutes(4);   // 못 읽었으면 마감 시간 안에서 4분 뒤 다시
                        bool ok = await OrderRun(true);
                        SlotStarted(key); if (ok) { SlotDone(key); orderRetryAt = DateTime.MinValue; }
                    }
                }
                await MissedSlots(now);
                foreach (var cs in CreditSlots)
                {
                    var at = cs.At - TimeSpan.FromMinutes(10);
                    string key = now.ToString("yyyy-MM-dd") + " credit " + cs.At;
                    if (slotsDone.Contains(key) || now.TimeOfDay < at || now.TimeOfDay >= cs.At || orderBusy) continue;
                    slotsDone.Add(key);
                    await CreditCheck(cs.Name + " " + now.Date.Add(cs.At).ToString("HH:mm"));
                }
            };
            {
                var r0 = OrderSync.LoadRecord();
                foreach (var k in r0.Slots) slotsDone.Add(k);
                // 이 버전을 처음 켠 때: 이미 지나간 발주 차수 전에 결제된 주문은 물어보고 발주 (손으로 발주한 주문이 두 번 나가지 않게)
                if (r0.HoldBefore == null) { r0.HoldBefore = LastOrderSlot(DateTime.Now).ToString("yyyy-MM-dd HH:mm"); OrderSync.SaveRecord(r0); }
            }
            orderTimer.Start();
            if (string.IsNullOrEmpty(set.MobileKey)) { set.MobileKey = NewKey(); Store.Save(Store.SettingsPath, set); }
            if (set.DailyLimit == 20) { set.DailyLimit = 9999; Store.Save(Store.SettingsPath, set); }   // 예전 기본값 20 → 제한 없음
            if (set.PcStyle < 0) { set.PcStyle = new Random().Next(1, 1000); Store.Save(Store.SettingsPath, set); }
            if (string.IsNullOrWhiteSpace(set.GithubRepo)) { set.GithubRepo = "softmaxman-wq/SalesTool1"; Store.Save(Store.SettingsPath, set); }
            Naming.PcStyle = set.PcStyle;
            if (set.MobileOn) mobile.Start(set.MobilePort, () => set.MobileKey, OnMobile, StockLog);
            msgood = new MsgoodWeb(msgoodView);
            pipeline = new Pipeline(msgood, naverView, () => set, () => learned, ShowTab);

            KeyPreview = true;
            KeyDown += (s, e) =>
            {
                if (e.Control && e.KeyCode == Keys.V && Clipboard.ContainsImage())
                {
                    var cur = Selected();
                    if (cur != null)
                    {
                        if (AiImageGen.PasteFromClipboard(cur, learned, Status))
                        {
                            ShowJob(cur);
                            Status($"✔ [{cur.Code}] 클립보드 이미지로 1~6통 및 네이버 대표이미지 합성 완료!");
                            e.Handled = true;
                        }
                    }
                }
            };

            Shown += async (s, e) => await Startup();
        }

        async Task Startup()
        {
            StartFreezeWatch();
            split.SplitterDistance = 440;
            WorkBig(false);
            RefreshList();
            ShowJob(null);
            try
            {
                // 네이버 로그인을 다른 도구(상품명키워드·소형키워드선택기)와 같이 쓰는 브라우저 저장소
                var env = await CoreWebView2Environment.CreateAsync(null, SmallKeyword.PriceCompare.ProfileDir);
                await msgoodView.EnsureCoreWebView2Async(env);
                msgood.HookDialogs(this);
                // 직접 로그인하든 자동 로그인하든, 페이지가 열릴 때마다 로그인 쿠키를 오래 남게 저장 → 다음에 켜도 로그인된 채로
                msgoodView.CoreWebView2.NavigationCompleted += async (s, e) => await msgood.PersistCookies();
                var keep = new System.Windows.Forms.Timer { Interval = 10 * 60 * 1000 };
                keep.Tick += async (s, e) => await msgood.KeepAlive();
                keep.Start();
                await naverView.EnsureCoreWebView2Async(env);
                // 브라우저(WebView2) 프로세스가 죽으면 기록 (쿠팡·네이버 화면을 읽다 꺼지는 원인 찾기)
                msgoodView.CoreWebView2.ProcessFailed += (s, e) => CrashLog.Log("msgood 브라우저 프로세스 죽음: " + e.ProcessFailedKind + " / " + e.Reason + " / 코드 " + e.ExitCode + " | 하던 일: " + lastStatus);
                naverView.CoreWebView2.ProcessFailed += (s, e) => CrashLog.Log("네이버·쿠팡 브라우저 프로세스 죽음: " + e.ProcessFailedKind + " / " + e.Reason + " / 코드 " + e.ExitCode + " | 하던 일: " + lastStatus);
                await msgood.Navigate(MsgoodWeb.Home);
                naverView.CoreWebView2.Navigate("https://shopping.naver.com/");
                if (!await msgood.IsLoggedIn() && !await msgood.AutoLogin(Status))
                    Status("msgood4u 에 로그인돼 있지 않아 도매가·가격 없이 초안을 만듭니다. 나중에 [msgood4u 로그인] 후 [가격 다시 계산] (또는 [계속])을 누르세요.");
                else await QueuePriceIfLoggedIn();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "프로그램 안 브라우저(WebView2)를 열지 못했습니다.\n" + ex.Message + "\n\nMicrosoft Edge WebView2 런타임을 설치해 주세요.", Text);
                return;
            }
            // 프로그램 시작 시 무조건 팝업으로 방해하지 않고, 대기열(Pump)이 완전히 끝났을 때 또는 주기적으로 유휴 시 최신 버전 자동 확인 및 무중단 재실행
            var autoUpdateTimer = new System.Windows.Forms.Timer { Interval = 10 * 60 * 1000 };
            autoUpdateTimer.Tick += async (s, e) => await CheckUpdateWhenIdleAsync();
            autoUpdateTimer.Start();
            // 한 번만: 2026-12-01 오전 11시에 검토 대기인 유산균 건강기능식품을 새 규칙(쿠팡 검색어 정리 등)으로 다시 만듦
            //  (11시에 꺼져 있었으면 다음에 켤 때 한 번)
            var onceTimer = new System.Windows.Forms.Timer { Interval = 60 * 1000 };
            onceTimer.Tick += (s, e) => RedoProbioticsOnce();
            onceTimer.Start();

            // 코드를 넣어 둔 PC: 업데이트에 새로 온 잠근 키워드 자료를 저절로 넣음
            try { string km = await Task.Run(() => KeywordPack.ApplyIfNew()); if (km != null) { StockLog(km); Phone("새 키워드 자료를 넣었습니다. " + km); } }
            catch (Exception ex) { StockLog("※ 잠근 키워드 자료를 못 넣음: " + ex.Message); }

            // 켜자마자 새 버전부터 확인 (상품을 만들다 멈추는 문제가 있어도 고친 버전이 먼저 들어오게)
            Status("새 버전 확인 중...");
            try { var chk = CheckUpdateWhenIdleAsync(); await Task.WhenAny(chk, Task.Delay(15000)); if (updating) await Task.WhenAny(chk, Task.Delay(180000)); } catch { }   // 업데이트 받는 중이면 끝날 때까지 (성공하면 다시 켜짐)
            Status("");

            Pump();
        }

        // 새 버전이 있으면 묻지 않고 자동 업데이트. 초안을 만드는 도중에는 하지 않고 다음 상품으로 넘어가기 전에 적용
        // (대기 중인 상품은 다시 켠 뒤 이어서 만듦). 발주·적립금 확인·송장 시간 앞뒤에는 하지 않음
        UpdateInfo pendingUpdate;
        bool updating;

        static readonly int[] busyMinutes = { 9 * 60 + 5, 9 * 60 + 15, 9 * 60 + 25, 10 * 60 + 30, 10 * 60 + 55, 11 * 60 + 30, 13 * 60 + 30, 13 * 60 + 55, 19 * 60 };
        static bool NearScheduledWork()
        {
            int now = DateTime.Now.Hour * 60 + DateTime.Now.Minute;
            return busyMinutes.Any(m => now >= m - 10 && now <= m + 25);
        }

        async Task CheckUpdateWhenIdleAsync()
        {
            try
            {
                var s = set;
                if (!s.AutoUpdateCheck || string.IsNullOrWhiteSpace(s.GithubRepo) || updating) return;
                var info = await AutoUpdater.CheckLatestAsync(s.GithubRepo);
                if (info == null || string.IsNullOrEmpty(info.ZipUrl) || AutoUpdater.CompareVersion(info.Version, AutoUpdater.CurrentVersion) <= 0) return;
                pendingUpdate = info;
                // 지금 만드는 상품이 없으면 바로, 있으면 그 상품이 끝난 뒤 Pump 에서 적용
                if (!jobs.Any(j => j.Status == "진행 중")) await ApplyPendingUpdate();
            }
            catch { }
        }

        async Task<bool> ApplyPendingUpdate()
        {
            var info = pendingUpdate;
            if (info == null || updating || NearScheduledWork()) return false;
            if (!msgood.Gate.Wait(0)) return false;   // msgood 작업(발주·송장 읽기) 중이면 다음에
            msgood.Gate.Release();
            updating = true;
            Status($"새 버전(v{info.Version})으로 자동 업데이트합니다. 잠시 후 다시 켜지고, 대기 중인 상품은 이어서 만듭니다.");
            Phone($"판매도구를 v{info.Version}으로 자동 업데이트합니다. 잠시 후 다시 켜집니다.");
            foreach (var j in jobs) Store.SaveJob(j);
            await Task.Delay(1500);
            await AutoUpdater.PerformUpdateAsync(info.ZipUrl, true, Status);
            updating = false;   // 실패했을 때만 여기로 옴
            return false;
        }

        // ── 대기열
        void AddCodes()
        {
            var codes = Regex.Split(codesBox.Text, @"[\s,]+").Select(c => c.Trim()).Where(c => Regex.IsMatch(c, @"^\d+(-\d+)?$")).Distinct().ToList();
            if (codes.Count == 0) { codesBox.Focus(); return; }
            string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");   // 한 번에 넣은 상품은 같은 시각 → 목록에서 넣은 순서 그대로 맨 위에
            int added = 0, skipped = 0;
            foreach (var c in codes)
            {
                // 하루 최대 개수로 넣은 상품번호를 자르지 않음 (모두 대기열에 넣고 차례대로 만듦)
                var old = jobs.FirstOrDefault(j => j.Code == c);
                if (old != null && old.Status != "오류") { skipped++; continue; }
                if (old != null) jobs.Remove(old);
                var job = new Job { Code = c, Added = now, OrderMode = set.OrderMode };
                jobs.Add(job); Store.SaveJob(job); added++;
            }
            codesBox.Clear();
            RefreshList();
            if (added > 0 && list.Items.Count > 0) list.EnsureVisible(0);   // 새로 넣은 상품이 보이게 맨 위로
            Status(added + "개를 대기열에 넣었습니다." + (skipped > 0 ? " (" + skipped + "개는 이미 목록에 있어서 뺐습니다)" : ""));
            Pump();
        }

        int TodayCount() { string t = DateTime.Now.ToString("yyyy-MM-dd"); return jobs.Count(j => (j.Added ?? "").StartsWith(t)); }

        HashSet<string> soldCache; DateTime soldAt = DateTime.MinValue;
        async Task<bool> IsSoldOutAsync(string code)
        {
            try
            {
                if (soldCache == null || (DateTime.Now - soldAt).TotalHours >= 6)
                {
                    Status("msgood4u 품절·단종 목록 확인 중...");
                    var s = await Task.Run(() => StockSync.MarkedOff(x => { }));
                    if (s.Count > 0) { soldCache = s; soldAt = DateTime.Now; }
                }
                return soldCache != null && soldCache.Contains((code ?? "").Trim());
            }
            catch { return false; }
        }

        // 네이버에 막혀 멈춤: 풀릴 시각이 되면 막힌 곳부터 저절로 이어서 함 ([계속]을 누르면 바로)
        System.Windows.Forms.Timer naverWait;
        void PauseForNaver(string message)
        {
            paused = true;
            continueButton.Text = "계속 (" + SmallKeyword.NaverPace.BlockedUntil.ToString("HH:mm") + " 자동)"; continueButton.Visible = true;
            Status(message);
            if (naverWait == null)
            {
                naverWait = new System.Windows.Forms.Timer { Interval = 15000 };
                naverWait.Tick += (s, e) => { if (!SmallKeyword.NaverPace.IsBlocked) { Unpause(); Status("네이버에 막힌 곳부터 이어서 합니다."); Pump(); } };
            }
            naverWait.Start();
        }
        void Unpause()
        {
            if (naverWait != null) naverWait.Stop();
            SmallKeyword.NaverPace.ClearBlock();
            paused = false; continueButton.Visible = false; continueButton.Text = "계속";
        }

        async void Pump()
        {
            if (pumping || paused) return;
            pumping = true;
            try
            {
                while (true)
                {
                    // 새 버전이 나와 있으면 다음 상품으로 넘어가기 전에 자동 업데이트 (대기 상품은 다시 켠 뒤 이어서)
                    if (pendingUpdate != null) await ApplyPendingUpdate();
                    var job = jobs.FirstOrDefault(j => j.Status == "대기");
                    if (job == null) break;
                    // 막힌 동안 프로그램을 껐다 켰으면 풀릴 때까지 네이버를 열지 않음
                    if (SmallKeyword.NaverPace.IsBlocked) { PauseForNaver(new SmallKeyword.NaverBlocked().Message); break; }
                    // msgood4u 품절·단종 상품은 초안을 만들지 않음 (목록은 6시간마다 새로 읽음)
                    if (job.Pending == null && await IsSoldOutAsync(job.Code))
                    {
                        job.Status = "오류"; job.Step = null;
                        job.Error = "msgood4u 에서 품절·단종인 상품이라 만들지 않았습니다. 다시 들어오면 [다시 만들기]를 누르세요.";
                        Store.SaveJob(job); RefreshList();
                        continue;
                    }
                    job.Status = "진행 중"; job.Error = null; if (job.Stage == 0 || job.Pending != null) job.Results.Clear();
                    if (job.OrderMode == null) job.OrderMode = set.OrderMode;
                    RefreshList();
                    try
                    {
                        Action<string> step = null;
                        string at = null;   // 지금 단계(3/6). '저장된 결과를 다시 씀'·'쉬는 중' 같은 안내가 나와도 단계 표시가 사라지지 않게
                        step = m =>
                        {
                            // 검색량·검색 흐름 조회는 뒤쪽 작업(다른 스레드)에서 진행 상황을 알려 옴 → 목록 화면은 화면 스레드에서만 고침 (다른 스레드에서 고치면 '응답 없음')
                            if (InvokeRequired) { try { BeginInvoke(new Action(() => step(m))); } catch { } return; }
                            var sm = Regex.Match(m ?? "", @"^\d/6");
                            if (sm.Success) at = sm.Value; else if (at != null) m = at + " " + m;
                            job.Step = m; Status("[" + job.Code + "] " + m); UpdateRow(job); CrashLog.Beat(job.Code + " " + m);
                            // 보안 확인이 뜨면 휴대폰으로 알림 (10분에 한 번만): 앱 [홈]에서 화면을 보고 바로 풀 수 있음
                            if ((m ?? "").Contains("보안 확인") && (DateTime.Now - lastCaptchaAlert).TotalMinutes >= 10)
                            { lastCaptchaAlert = DateTime.Now; Phone("네이버 보안 확인이 나왔습니다. 앱 [홈]에서 문제를 보고 답을 넣으면 이어서 진행합니다."); }
                        };
                        string what = job.Pending;
                        if (what == "keywords") await pipeline.Refind(job, step);
                        else if (what == "tags") { await pipeline.MakeTags(job, step); job.DraftTags = new List<string>(job.CoupangTags); }
                        else if (what == "price") await pipeline.RefreshPrice(job, step);
                        else await pipeline.Draft(job, step);
                        job.Status = "검토 대기"; job.Step = null; job.Pending = null;
                        if (set.NotifyDraft && !job.NaverOnly)   // 한꺼번에 100개씩 만드므로 하나하나 알리지 않음
                            Phone("[" + job.Code + "] " + (what == null ? "초안 완료" : what == "price" ? "가격 다시 계산 완료" : "다시 만들기 완료") + ": " + (job.Names.ContainsKey("n1_1") ? job.Names["n1_1"] : "") + (job.Prices[1] > 0 ? " / 1개 " + Won(job.Prices[1]) : " / 가격 없음") + "\n앱 [초안]에서 확인·등록");
                        Status("[" + job.Code + "] " + (what == "keywords" ? "'" + job.Seed + "' 로 키워드·상품명·쿠팡 검색어를 다시 만들었습니다." : what == "tags" ? "쿠팡 검색어 " + job.CoupangTags.Count + "개를 다시 찾았습니다." : "초안을 만들었습니다.") + " 검토 후 [등록]을 누르세요.");
                    }
                    catch (SmallKeyword.NaverBlocked ex)
                    {
                        job.Status = "대기"; job.Step = null;
                        Store.SaveJob(job); RefreshList();
                        PauseForNaver(ex.Message);
                        Phone("[" + job.Code + "] " + ex.Message);
                        break;
                    }
                    catch (LoginNeeded ex)
                    {
                        job.Status = "대기"; job.Step = null;
                        paused = true; continueButton.Visible = true;
                        tabs.SelectedTab = msgoodTab;
                        Status(ex.Message);
                        Store.SaveJob(job); RefreshList();
                        break;
                    }
                    catch (Exception ex)
                    {
                        job.Status = job.Pending != null && job.Keywords.Count > 0 ? "검토 대기" : "오류"; job.Error = ex.Message; job.Step = null; job.Pending = null;
                        Status("[" + job.Code + "] 오류: " + ex.Message);
                        Phone("[" + job.Code + "] 오류: " + ex.Message);
                    }
                    Store.SaveJob(job);
                    RefreshList();
                    if (current == null || current == job) SelectJob(job);
                }
            }
            finally
            {
                pumping = false;
                // 모든 대기열 처리가 끝났거나 대기 중인 상품이 없을 때 조용히 최신 버전 자동 점검
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2000);
                    await CheckUpdateWhenIdleAsync();
                });
            }
        }

        public static bool IsProbioticHealth(Job j)
        {
            return j.Health && Regex.IsMatch((j.Name ?? "") + " " + (j.Seed ?? ""), "유산균|프로바이오|프리바이오|신바이오|포스트바이오|락토|비피더스|probiotic", RegexOptions.IgnoreCase);
        }

        void RedoProbioticsOnce()
        {
            const string key = "redo_probiotics_20261201_1100";
            if (DateTime.Now < new DateTime(2026, 12, 1, 11, 0, 0)) return;
            if (set.OnceDone == null) set.OnceDone = new List<string>();
            if (set.OnceDone.Contains(key)) return;
            var list = jobs.Where(j => j.Status == "검토 대기" && IsProbioticHealth(j)).ToList();
            set.OnceDone.Add(key); Store.Save(Store.SettingsPath, set);
            foreach (var j in list) { j.Step = "11시 예약: 새 규칙으로 다시 만듦"; ResetJob(j); }
            Status("예약 작업: 검토 대기였던 유산균 건강기능식품 " + list.Count + "개를 새 규칙으로 다시 만듭니다.");
            if (list.Count > 0) { Phone("검토 대기 유산균 건강기능식품 " + list.Count + "개를 새 규칙으로 다시 만들기 시작합니다."); Pump(); }
        }

        void ResetJob(Job j)
        {
            j.Status = "대기"; j.Stage = 0; j.Error = null; j.Keywords.Clear(); j.Names.Clear(); j.DraftNames.Clear(); j.Results.Clear();
            j.NaverCat = j.CoupangCat = j.NaverCatName = j.CoupangCatName = null;
            j.CoupangTags.Clear(); j.DraftTags.Clear(); if (j.RiskTags != null) j.RiskTags.Clear();
            Store.SaveJob(j); RefreshList();
        }

        void RemoveSelected()
        {
            // 체크한 상품이 있으면 체크한 것 모두, 없으면 고른(파란 줄) 상품 하나
            var picked = list.Items.Cast<ListViewItem>().Where(x => x.Checked).Select(x => (Job)x.Tag).ToList();
            if (picked.Count == 0 && Selected() != null) picked.Add(Selected());
            if (picked.Count == 0) { Status("지울 상품을 왼쪽 네모 칸에 체크해 주세요."); return; }
            if (registerAllBusy || reRegisterBusy) { MessageBox.Show(this, "전체 등록이 진행 중입니다. 끝난 뒤에 지워 주세요.", Text); return; }
            int running = picked.RemoveAll(j => j.Status == "진행 중");
            if (picked.Count == 0) { MessageBox.Show(this, "지금 초안을 만드는 중인 상품은 지울 수 없습니다.", Text); return; }
            string NL = Environment.NewLine;
            int live = picked.Count(j => j.Registered_Ids != null && j.Registered_Ids.Count > 0);
            string msg = "상품 " + picked.Count + "개를 목록에서 지울까요?" + NL + NL +
                string.Join(NL, picked.Take(15).Select(j => "[" + j.Code + "] " + StatusText(j) + "  " + j.Title)) + (picked.Count > 15 ? NL + "… 외 " + (picked.Count - 15) + "개" : "") + NL + NL +
                "만든 초안과 이미지도 지워지고, 되돌릴 수 없습니다." +
                (live > 0 ? NL + "이 중 " + live + "개는 이미 마켓에 올린 상품입니다. 스토어·쿠팡에 올라간 상품은 지워지지 않고, 이 프로그램의 등록 기록만 없어집니다." : "") +
                (running > 0 ? NL + "만드는 중인 상품 " + running + "개는 빼고 지웁니다." : "");
            if (MessageBox.Show(this, msg, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            RemoveJobs(picked);
        }

        // 확인 창이 떠 있는 동안 만들기 시작한 상품은 지우지 않음
        void RemoveJobs(List<Job> picked)
        {
            int n = 0; var failed = new List<string>();
            if (current != null && picked.Contains(current) && current.Status != "진행 중") ShowJob(null);   // 미리보기가 잡고 있는 이미지부터 놓음
            foreach (var j in picked)
            {
                if (j.Status == "진행 중" || !jobs.Contains(j)) continue;
                try { string d = Store.JobDir(j.Code); if (Directory.Exists(d)) Directory.Delete(d, true); }
                catch { try { File.Delete(Path.Combine(Store.JobDir(j.Code), "job.json")); } catch { } failed.Add(j.Code); }   // 사진이 열려 있어도 다시 켰을 때 목록에 되살아나지 않게
                jobs.Remove(j); checkedCodes.Remove(j.Code); n++;
            }
            RefreshList();
            Status("상품 " + n + "개를 목록에서 지웠습니다." + (failed.Count > 0 ? " (사진 폴더가 열려 있어 폴더가 남은 상품: " + string.Join(", ", failed) + ")" : ""));
        }

        // 체크한 상품번호 (목록을 새로 그려도 체크가 남게 따로 기억)
        readonly HashSet<string> checkedCodes = new HashSet<string>();
        Button removeButton;
        void UpdateRemoveButton()
        {
            int n = list.Items.Cast<ListViewItem>().Count(x => x.Checked);
            if (removeButton != null) { removeButton.Text = n > 0 ? "체크한 " + n + "개 지우기" : "목록에서 지우기"; removeButton.ForeColor = n > 0 ? Color.Firebrick : SystemColors.ControlText; }
            string head = (n > 0 && n == list.Items.Count ? "☑" : "☐") + " 상품번호";
            if (list.Columns[0].Text != head) list.Columns[0].Text = head;
        }
        void CheckAll(bool on)
        {
            refreshingList = true;
            try
            {
                foreach (ListViewItem it in list.Items) { it.Checked = on; string c = ((Job)it.Tag).Code; if (on) checkedCodes.Add(c); else checkedCodes.Remove(c); }
            }
            finally { refreshingList = false; }
            UpdateRemoveButton();
        }

        // 체크 칸이 있는 목록은 줄을 두 번 누르면 체크가 바뀜 → 네모 칸을 눌렀을 때만 바뀌게
        class CheckList : ListView
        {
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0203)
                {
                    int l = unchecked((int)(long)m.LParam);
                    if (HitTest((short)(l & 0xFFFF), (short)((l >> 16) & 0xFFFF)).Location != ListViewHitTestLocations.StateImage) return;
                }
                base.WndProc(ref m);
            }
        }

        Job Selected() { return list.SelectedItems.Count > 0 ? (Job)list.SelectedItems[0].Tag : null; }

        void SelectJob(Job job)
        {
            refreshingList = true;   // 목록 선택이 바뀌며 한 번, 아래에서 또 한 번 그리지 않게
            try { foreach (ListViewItem it in list.Items) if (it.Tag == job) { it.Selected = true; it.EnsureVisible(); } }
            finally { refreshingList = false; }
            ShowJob(job);
        }

        bool refreshingList;
        void RefreshList()
        {
            var sel = Selected();
            refreshingList = true;
            try { RefreshListCore(sel); } finally { refreshingList = false; }
            todayLabel.Text = "오늘 " + TodayCount() + " / " + set.DailyLimit;
        }
        void RefreshListCore(Job sel)
        {
            string top = null; try { if (list.IsHandleCreated && list.TopItem != null) top = ((Job)list.TopItem.Tag).Code; } catch { }   // 보던 자리
            bool atTop = top == null || list.TopItem.Index == 0;
            list.BeginUpdate();
            list.Items.Clear();
            int doneN = jobs.Count(x => x.Status == "등록 완료");
            if (listTabs != null) { workListTab.Text = "작업 중 (" + (jobs.Count - doneN) + ")"; doneListTab.Text = "등록 완료 (" + doneN + ")"; }
            bool showDone = ShowingDone;
            // 작업 중 탭은 새로 넣은 상품이 맨 위 (만드는 순서는 jobs 순서대로: 먼저 넣은 것부터)
            foreach (var j in showDone ? jobs : jobs.OrderByDescending(x => x.Added ?? "", StringComparer.Ordinal).ToList())
            {
                if ((j.Status == "등록 완료") != showDone) continue;
                var it = new ListViewItem(new[] { j.Code, StatusText(j), j.Title }) { Tag = j };
                it.ForeColor = j.Status == "오류" ? Color.Firebrick : j.Status == "등록 완료" ? Color.SeaGreen : j.Status == "검토 대기" ? Color.RoyalBlue : (j.Status == "네이버만 등록" || j.Status == "쿠팡만 등록") ? Color.DarkOrange : Color.Black;
                it.Checked = checkedCodes.Contains(j.Code);
                list.Items.Add(it);
                if (j == sel) it.Selected = true;
            }
            list.EndUpdate();
            checkedCodes.RemoveWhere(c => !list.Items.Cast<ListViewItem>().Any(x => ((Job)x.Tag).Code == c));   // 다른 탭으로 넘어간 상품은 체크 풀기 (안 보이는 채로 지워지지 않게)
            if (!atTop) { var ti = list.Items.Cast<ListViewItem>().FirstOrDefault(x => ((Job)x.Tag).Code == top); if (ti != null) try { list.TopItem = ti; } catch { } }
            UpdateRemoveButton();
        }

        Button naverOnlyLeft, coupangOnlyLeft;
        void UpdateListButtons()
        {
            if (registerAllReviewButton == null) return;
            registerAllReviewButton.Visible = !ShowingDone;
            if (naverOnlyLeft != null) naverOnlyLeft.Visible = coupangOnlyLeft.Visible = !ShowingDone;
            reRegisterDoneButton.Visible = ShowingDone;
        }

        void UpdateRow(Job j)
        {
            foreach (ListViewItem it in list.Items) if (it.Tag == j) { it.SubItems[1].Text = StatusText(j); it.SubItems[2].Text = j.Title; }
        }

        static string StatusText(Job j)
        {
            if (j.Status == "대기" && j.Pending == null && j.Stage > 0) return "대기 (" + (j.Stage < 3 ? "2/6" : j.Stage < 5 ? "3/6" : j.Stage < 6 ? "5/6" : "6/6") + "부터)";
            if (j.Status == "진행 중" && j.Step != null) { var m = Regex.Match(j.Step, @"^\d/6"); return "진행 중 " + (m.Success ? m.Value : ""); }
            if (j.Status == "대기" && j.Pending == "keywords") return "대기 (키워드)";
            if (j.Status == "대기" && j.Pending == "tags") return "대기 (검색어)";
            if (j.Status == "대기" && j.Pending == "price") return "대기 (가격)";
            if (j.Status == "검토 대기" && j.NeedPrice) return "검토 대기 (가격 없음)";
            return j.Status;
        }

        void Status(string m) { lastStatus = m; if (InvokeRequired) BeginInvoke(new Action(() => statusLabel.Text = m)); else statusLabel.Text = m; }

        // 멈춤 기록: 화면(UI)이 10초 넘게 응답이 없으면 그때 하던 일을 freeze.log 에 남김 (원인 찾기용)
        volatile string lastStatus = "";
        long uiTick = DateTime.Now.Ticks;
        void StartFreezeWatch()
        {
            var ui = new System.Windows.Forms.Timer { Interval = 1000 };
            ui.Tick += (s, e) => System.Threading.Interlocked.Exchange(ref uiTick, DateTime.Now.Ticks);
            ui.Start();
            var uiThread = System.Threading.Thread.CurrentThread;
            var th = new System.Threading.Thread(() =>
            {
                bool logged = false;
                while (true)
                {
                    System.Threading.Thread.Sleep(2000);
                    try
                    {
                        if (IsDisposed) return;
                        double sec = (DateTime.Now.Ticks - System.Threading.Interlocked.Read(ref uiTick)) / (double)TimeSpan.TicksPerSecond;
                        if (sec >= 10 && !logged)
                        {
                            logged = true;
                            string run = "-";
                            try { var j = jobs.ToArray().FirstOrDefault(x => x != null && x.Status == "진행 중"); if (j != null) run = j.Code + " " + (j.Step ?? ""); } catch { }
                            int n = 0; try { n = Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName).Length; } catch { }
                            File.AppendAllText(Path.Combine(Store.Dir, "freeze.log"), DateTime.Now.ToString("MM-dd HH:mm:ss") + " 응답없음 시작 | 만드는 상품: " + run + " | 상태줄: " + lastStatus + " | 공유폴더: " + (set.SharedFolder ?? "") + " | 판매도구 켜진 개수: " + n + Environment.NewLine);
                            string stack = "";
#pragma warning disable 618
                            try { uiThread.Suspend(); try { stack = new StackTrace(uiThread, true).ToString(); } finally { uiThread.Resume(); } } catch (Exception ex) { stack = "(위치를 못 읽음: " + ex.Message + ")"; }
#pragma warning restore 618
                            File.AppendAllText(Path.Combine(Store.Dir, "freeze.log"), "  멈춘 곳:" + Environment.NewLine + stack + Environment.NewLine);
                        }
                        else if (sec < 3 && logged)
                        {
                            logged = false;
                            File.AppendAllText(Path.Combine(Store.Dir, "freeze.log"), DateTime.Now.ToString("MM-dd HH:mm:ss") + " 다시 응답함" + Environment.NewLine);
                        }
                    }
                    catch { }
                }
            }) { IsBackground = true, Name = "FreezeWatch" };
            th.Start();
        }

        // 작업 화면은 늘 왼쪽 아래에 보이므로 오른쪽 탭은 바꾸지 않음 (검토 중인 화면을 그대로 볼 수 있게)
        void ShowTab(string which) { }

        void WorkBig(bool big)
        {
            workBig = big;
            int h = leftSplit.Height;
            if (h <= 0) return;
            leftSplit.SplitterDistance = Math.Max(120, big ? 160 : h - 330);
        }

        // ── 검토 화면
        DataGridView kwGrid;
        Dictionary<string, TextBox> nameBoxes = new Dictionary<string, TextBox>();
        volatile bool shopCountBusy;
        bool ShopCountCaptcha() { try { string f = Path.Combine(Store.Dir, "shopcount_status.txt"); return shopCountBusy && File.Exists(f) && File.ReadAllText(f).Contains("보안 확인"); } catch { return false; } }
        TextBox[] priceBoxes = new TextBox[7];
        TextBox seedBox, naverCatBox, coupangCatBox, volumeBox, tagsBox, tagsBox2, tagsBox3;
        CheckBox healthBox;
        Label resultLabel;

        void ShowJob(Job job)
        {
            if (current != null && current != job && current.Keywords.Count > 0 && current.Status != "대기" && current.Status != "진행 중") ReadBack(current);
            current = job;
            review.SuspendLayout();
            ClearDispose(review);
            nameBoxes.Clear();
            var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Top };
            flow.SuspendLayout();
            var showSw = Stopwatch.StartNew();
            Action done = () =>
            {
                flow.ResumeLayout(false); review.Controls.Add(flow); review.ResumeLayout();
                // 화면 그리는 데 걸린 시간 기록 (멈춤 점검용)
                try
                {
                    string lp = Path.Combine(Store.Dir, "ui_timing.log");
                    if (File.Exists(lp) && new FileInfo(lp).Length > 200000) File.Delete(lp);
                    File.AppendAllText(lp, DateTime.Now.ToString("MM-dd HH:mm:ss") + " " + (job == null ? "-" : job.Code + " " + job.Status) + " " + showSw.ElapsedMilliseconds + "ms" + Environment.NewLine);
                }
                catch { }
            };
            if (job == null)
            {
                flow.Controls.Add(new Label { AutoSize = true, Text = "왼쪽 목록에서 상품을 고르세요.", ForeColor = Color.DimGray, Margin = new Padding(4, 10, 0, 0) });
                done(); return;
            }

            var head = new Label { AutoSize = true, MaximumSize = new Size(900, 0), Font = BoldFont, Margin = new Padding(3, 3, 3, 2),
                Text = "[" + job.Code + "] " + job.Title + "   (" + job.Status + ")" };
            flow.Controls.Add(head);
            var info = new List<string>();
            if (job.Brand != null) info.Add("브랜드 " + job.Brand);
            if (job.Category != null) info.Add("msgood 분류: " + job.Category);
            if (job.Wholesale > 0) info.Add("판매가 " + Won(job.SalePrice) + " · 도매가 " + Won(job.Wholesale) + " · 배송비 " + Won(job.Shipping));
            if (!string.IsNullOrEmpty(job.Notice)) info.Add("조건: " + job.Notice);
            flow.Controls.Add(Note(string.Join("   |   ", info)));
            if (job.CoupangBanned)
                flow.Controls.Add(new Label { AutoSize = true, Font = BoldFont, ForeColor = Color.FromArgb(200, 40, 40), Margin = new Padding(3, 2, 3, 2),
                    Text = "⛔ msgood '쿠팡등록금지' 상품 → 쿠팡에는 올리지 않고 네이버에만 등록합니다." });
            if (job.NaverCatName != null || job.CoupangCatName != null)
                flow.Controls.Add(new Label { AutoSize = true, Font = BoldFont, ForeColor = Color.FromArgb(30, 60, 120), Margin = new Padding(3, 2, 3, 2),
                    Text = "등록 카테고리 → 네이버: " + (job.NaverCatName ?? "-") + "   |   쿠팡: " + (job.CoupangCatName ?? "-") });
            string n11;
            if (job.Names.TryGetValue("n1_1", out n11) && job.NameWords != null && job.NameWords.Count > 0)
            {
                var left = Naming.Leftover(n11, Naming.LeftoverWords(job), 2);
                if (left.Count > 0) flow.Controls.Add(Note("네이버 브랜드·제조사 칸 (#1 스토어 1개 기준): " + left[0] + (left.Count > 1 ? " / " + left[1] : "") + "  (상품명에 못 넣은 키워드, 스토어마다 그 상품명 기준으로 넣음)"));
            }
            if (job.Status == "오류") flow.Controls.Add(Note("오류: " + job.Error + "  → 왼쪽 [다시 만들기]", Color.Firebrick));
            if (job.Status == "대기" || job.Status == "진행 중") { flow.Controls.Add(Note(job.Step ?? "차례를 기다리는 중입니다.", Color.RoyalBlue)); done(); return; }
            if (job.Keywords.Count == 0) { done(); return; }

            // 시작 단어 + 키워드
            seedBox = new TextBox { Width = 160, Text = job.Seed };
            seedBox.Leave += (s2, e2) => { if (current == job) ReadBack(job); };
            flow.Controls.Add(Section("시작 단어 · 키워드"));
            flow.Controls.Add(Row(Lbl("시작 단어"), seedBox, Btn("키워드 다시 찾기", async () => await RefindKeywords(job)), Note(job.SeedReason ?? "")));
            kwGrid = new DataGridView { Width = 900, Height = 250, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = Color.White };
            kwGrid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "사용", FillWeight = 40 });
            foreach (var h in new[] { "키워드", "월간검색량", "상품총수량", "배율", "1페이지", "최근 증가", "비고" }) kwGrid.Columns.Add(h, h);
            for (int c = 1; c < kwGrid.Columns.Count; c++) kwGrid.Columns[c].ReadOnly = true;
            var shown = Naming.Ordered(job.Keywords.Skip(1).Where(k => k.Excluded == null), job.OrderMode ?? set.OrderMode, set.MaxRatio, learned).ToList();
            shown.AddRange(job.Keywords.Skip(1).Where(k => !shown.Contains(k)).OrderBy(k => k.Excluded == null ? 0 : 1).ThenByDescending(k => k.Volume));
            foreach (var k in shown)
            {
                int i = kwGrid.Rows.Add(k.Use && k.Excluded == null, k.Word, k.Volume >= 0 ? k.Volume.ToString("#,0") : "-", k.Total >= 0 ? k.Total.ToString("#,0") : "-",
                    k.Ratio < double.MaxValue ? k.Ratio.ToString("0.00") : "-", k.InPage,
                    k.Growth < 0 ? "-" : (k.Growth >= 9.99 ? "새로 뜸" : k.Growth.ToString("0.0") + "배") + (k.Rising ? " ▲" : ""), k.Excluded != null ? "제외: " + k.Excluded : k.Typo ? "시작 단어 오타 (꼭 넣음)" : !k.Mentioned ? "상세 페이지에 없음" + (k.OtherCategory ? " · 다른 카테고리" : "") : k.OtherCategory && !k.Core ? "다른 카테고리 (" + (int)Math.Round(k.CatShare * 100) + "%)" : k.TagReason != null ? "쿠팡 검색어 (" + k.TagReason + ")" : Naming.NameBlockReason(k) != null ? "상품명 X: " + Naming.NameBlockReason(k) : k.Small(set.MaxRatio) ? "소형키워드" + (k.FromDetail ? " · 상세 " + k.DetailCount + "번" : "") : k.FromDetail ? "상세 페이지 " + k.DetailCount + "번" : "");
                kwGrid.Rows[i].Tag = k;
                if (k.Excluded != null || k.OtherCategory) kwGrid.Rows[i].DefaultCellStyle.ForeColor = Color.Gray;
                else if (k.TagReason != null) kwGrid.Rows[i].DefaultCellStyle.ForeColor = Color.DarkOrange;
                else if (k.Small(set.MaxRatio)) kwGrid.Rows[i].DefaultCellStyle.ForeColor = Color.SeaGreen;
                if (k.Rising && k.Excluded == null) { kwGrid.Rows[i].Cells[6].Style.ForeColor = Color.Crimson; kwGrid.Rows[i].Cells[6].Style.Font = BoldFont; }
            }
            kwGrid.CurrentCellDirtyStateChanged += (s, e) => { if (kwGrid.IsCurrentCellDirty) kwGrid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            kwGrid.CellValueChanged += (s, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex != 0) return;
                var k = (KwRow)kwGrid.Rows[e.RowIndex].Tag;
                k.Use = (bool)kwGrid.Rows[e.RowIndex].Cells[0].Value;
                if (k.Use) k.Excluded = null;
            };
            // 오른쪽 클릭: 브랜드로 기억 (상품명 X, 검색량이 많으면 쿠팡 검색어 후보) / 상품명에서 빼기
            var menu = new ContextMenuStrip();
            Action<string> mark = how =>
            {
                ReadBack(job, false);
                foreach (DataGridViewRow row in kwGrid.SelectedRows)
                {
                    var k = (KwRow)row.Tag; string key = k.Word.ToLowerInvariant();
                    if (how == "brand") { learned.Brands[key] = 1; learned.Excluded.Remove(key); k.Excluded = "브랜드(학습)"; }
                    else if (how == "use")
                    {
                        // 브랜드가 아님 / 빼지 말 것: 다음부터 상품명에 넣음
                        learned.Brands.Remove(key); learned.Excluded.Remove(key);
                        int p; learned.Preferred.TryGetValue(key, out p); learned.Preferred[key] = p + 1;
                        k.Excluded = null; k.Use = true; if (k.TagReason != "직접") k.TagReason = null;
                    }
                    else { int n; learned.Excluded.TryGetValue(key, out n); learned.Excluded[key] = n + 1; k.Excluded = "전에 뺀 단어"; }
                    learned.History.Add(DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " [" + job.Code + "] " + (how == "brand" ? "브랜드로 기억: " : how == "use" ? "상품명에 넣을 단어(브랜드 아님): " : "뺄 단어: ") + k.Word);
                }
                Store.Save(Store.LearnPath, learned);
                pipeline.MakeNames(job); Store.SaveJob(job); ShowJob(job);
                Status("기억했습니다. 상품명을 다시 만들었습니다. 쿠팡 검색어는 [쿠팡 검색어 다시 찾기]로 다시 만들 수 있습니다.");
            };
            menu.Items.Add("브랜드로 기억 (상품명 X, 쿠팡 검색어 후보)", null, (s2, e2) => mark("brand"));
            menu.Items.Add("상품명에서 빼기 (다음부터도)", null, (s2, e2) => mark("exclude"));
            menu.Items.Add("상품명에 넣기 (브랜드 아님, 다음부터도)", null, (s2, e2) => mark("use"));
            kwGrid.ContextMenuStrip = menu;
            kwGrid.CellMouseDown += (s2, e2) =>
            {
                if (e2.Button == MouseButtons.Right && e2.RowIndex >= 0 && !kwGrid.Rows[e2.RowIndex].Selected) { kwGrid.ClearSelection(); kwGrid.Rows[e2.RowIndex].Selected = true; }
            };
            flow.Controls.Add(kwGrid);
            flow.Controls.Add(Row(Btn("체크한 키워드로 상품명 다시 만들기", () => { ReadBack(job, false); pipeline.MakeNames(job); Store.SaveJob(job); ShowJob(job); }),
                Btn("쿠팡 검색어 다시 찾기", () => Queue(job, "tags")),
                Note("초록 = 소형키워드 (상품총수량 < " + set.MaxRatio + " × 검색량) · 빨강 ▲ = 최근 급상승 (먼저 넣음) · 순서: " + (job.OrderMode ?? set.OrderMode) + " · 단어를 오른쪽 클릭하면 브랜드로 기억 / 빼기")));

            // 상품명 (사업자별 차별화)
            flow.Controls.Add(Section("상품명 (사업자별 차별화)"));
            if (job.NaverOnly) flow.Controls.Add(Note("사장님이 준 상품명으로 만든 네이버 전용 상품입니다. 키워드를 찾지 않고, 쿠팡에는 올리지 않습니다."));
            // 사업자 3개 모두 표시 (휴대폰앱과 같게). '사용 안 함' 사업자도 상품명은 보이고 고칠 수 있음 (등록만 안 함)
            foreach (var plan in set.Accounts)
            {
                string bInfo = string.IsNullOrWhiteSpace(plan.BusinessId) ? "" : " - " + plan.BusinessId;
                string sInfo = string.IsNullOrWhiteSpace(plan.NameStyle) ? "기본" : plan.NameStyle;
                flow.Controls.Add(new Label { Text = "■ #" + plan.Id + " 사업자" + bInfo + " (스타일: " + sInfo + ")" + (plan.Use ? "" : "  — 설정에서 '사용 안 함' (자동 등록 X, 상품명만 보기·수정)"), AutoSize = true, Font = Fnt(9.5f, FontStyle.Bold), ForeColor = plan.Use ? Color.FromArgb(40, 70, 140) : Color.FromArgb(110, 110, 110), Margin = new Padding(4, 6, 0, 2) });
                foreach (var key in NameKeys.Where(k => k.Substring(1, 1) == plan.Id))
                {
                    bool has = job.Names.ContainsKey(key) && !string.IsNullOrWhiteSpace(job.Names[key]);
                    if (job.NaverOnly && !has) continue;   // 상품명을 직접 준 네이버 전용 상품
                    if (key.StartsWith("n") && !has && !plan.Counts(plan.NaverCounts).Contains(int.Parse(key.Substring(3)))) continue;
                    if (key.StartsWith("c") && !has && plan.Counts(plan.CoupangCounts).Count == 0) continue;
                    string v; job.Names.TryGetValue(key, out v);
                    int max = Naming.MaxLen(key);
                    bool two = key.StartsWith("c");
                    var tb = new TextBox { Width = 700, Text = v ?? "", Multiline = two, WordWrap = two, Height = two ? 44 : 23, AcceptsReturn = false };
                    var cnt = new Label { AutoSize = true, Margin = new Padding(6, 6, 0, 0) };
                    EventHandler upd = (s, e) => { cnt.Text = tb.TextLength + "/" + max; cnt.ForeColor = tb.TextLength > max ? Color.Firebrick : Color.DimGray; };
                    tb.TextChanged += upd; upd(null, null);
                    nameBoxes[key] = tb;
                    string extra = key.StartsWith("c") ? " (" + string.Join("·", plan.Counts(plan.CoupangCounts)) + "개)" : "";
                    flow.Controls.Add(Row(Lbl(Naming.NameLabel(key) + extra, 130), tb, cnt));
                }
            }

            // 쿠팡 검색어: 3개 샵별 맞춤형 자동 풀링 (검색량 30 초과 필수)
            tagsBox = new TextBox { Width = 700, Height = 60, Multiline = true, WordWrap = true, AcceptsReturn = false, Text = string.Join(", ", job.CoupangTags1 != null && job.CoupangTags1.Count > 0 ? job.CoupangTags1 : job.CoupangTags) };
            var tagCount = new Label { AutoSize = true, Margin = new Padding(6, 6, 0, 0), ForeColor = Color.DimGray };
            EventHandler tagUpd = (s2, e2) => tagCount.Text = Tags(tagsBox.Text).Count + "/20";
            tagsBox.TextChanged += tagUpd; tagUpd(null, null);

            tagsBox2 = new TextBox { Width = 700, Height = 48, Multiline = true, WordWrap = true, AcceptsReturn = false, Text = string.Join(", ", job.CoupangTags2 ?? new List<string>()) };
            var tagCount2 = new Label { AutoSize = true, Margin = new Padding(6, 6, 0, 0), ForeColor = Color.DimGray };
            EventHandler tagUpd2 = (s2, e2) => tagCount2.Text = Tags(tagsBox2.Text).Count + "/20";
            tagsBox2.TextChanged += tagUpd2; tagUpd2(null, null);

            tagsBox3 = new TextBox { Width = 700, Height = 48, Multiline = true, WordWrap = true, AcceptsReturn = false, Text = string.Join(", ", job.CoupangTags3 ?? new List<string>()) };
            var tagCount3 = new Label { AutoSize = true, Margin = new Padding(6, 6, 0, 0), ForeColor = Color.DimGray };
            EventHandler tagUpd3 = (s2, e2) => tagCount3.Text = Tags(tagsBox3.Text).Count + "/20";
            tagsBox3.TextChanged += tagUpd3; tagUpd3(null, null);

            var btnTrendRank = Btn("📊 카테고리 트렌드 키워드 순위표 (1~100위)", () =>
            {
                string matchCat = CategoryTrends.MatchCategory(job.Seed, job.Name, job.NaverCatName);
                var searchAdKeys = SearchAdKeys.Load(Store.Dir);
                var searchAdObj = searchAdKeys.Ready ? new SearchAd(searchAdKeys) : null;
                var trendKeys = TrendKeys.Load(Store.Dir);
                var trendObj = trendKeys.Ready ? new Trend(trendKeys) : null;

                using (var dlg = new TrendRankForm(matchCat, Tags(tagsBox.Text), searchAdObj, trendObj, naverView))
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK && dlg.ResultTags != null)
                    {
                        tagsBox.Text = string.Join(", ", dlg.ResultTags);
                    }
                }
            });

            var btnShop1Fill = Btn("⚡ 관련 질병명 재주입", () =>
            {
                if (job.CoupangTags1 != null && job.CoupangTags1.Count > 0)
                {
                    tagsBox.Text = string.Join(", ", job.CoupangTags1);
                    Status("쿠팡 #1에 관련 질병명 키워드를 자동 주입했습니다.");
                }
            });

            var btnShop2Fill = Btn("⚡ 유명인·브랜드 20개 재주입", () =>
            {
                if (job.CoupangTags2 != null && job.CoupangTags2.Count > 0)
                {
                    tagsBox2.Text = string.Join(", ", job.CoupangTags2);
                    Status("쿠팡 #2에 유명인·의사·약사·브랜드·상품명 키워드 20개를 자동 주입했습니다.");
                }
            });

            var btnShop3Fill = Btn("⚡ 급상승 20개 재주입", () =>
            {
                if (job.CoupangTags3 != null && job.CoupangTags3.Count > 0)
                {
                    tagsBox3.Text = string.Join(", ", job.CoupangTags3);
                    Status("쿠팡 #3에 급상승 키워드 20개를 자동 주입했습니다.");
                }
            });

            flow.Controls.Add(Row(Lbl("쿠팡 #1 (질병·치료)", 130), tagsBox, tagCount, btnShop1Fill));
            flow.Controls.Add(Row(Lbl("쿠팡 #2 (유명인·브랜드·상품명)", 170), tagsBox2, tagCount2, btnShop2Fill));
            flow.Controls.Add(Row(Lbl("쿠팡 #3 (급상승 순)", 130), tagsBox3, tagCount3, btnShop3Fill));
            flow.Controls.Add(Row(Lbl("", 130), btnTrendRank));
            flow.Controls.Add(Note("쿠팡 3개 샵 전자동 풀링: #1 질병·치료, #2 유명인·의사·약사·브랜드·상품명(대상군 제외), #3 급상승 키워드가 월검색수 > 30 조건 및 상품명 안전단어 제외 규칙으로 20개씩 100% 자동 채워집니다."));

            // 가격
            flow.Controls.Add(Section("가격 (가격설정기 식 · 하한선 " + (job.FloorReason ?? "없음") + ")"));
            if (job.NeedPrice)
                flow.Controls.Add(Row(Note("msgood4u 에 로그인하지 않은 채 만들어서 도매가·가격이 없습니다. 로그인한 뒤 누르세요 →", Color.Firebrick),
                                      Btn("가격 다시 계산", () => Queue(job, "price"))));
            var pr = new List<Control>();
            for (int n = 1; n <= 6; n++)
            {
                priceBoxes[n] = new TextBox { Width = 80, Text = job.Prices[n].ToString("#,0"), TextAlign = HorizontalAlignment.Right };
                if (job.Prices[n] != job.FormulaPrices[n]) priceBoxes[n].ForeColor = Color.Firebrick;
                pr.Add(Lbl(n + "개", 34)); pr.Add(priceBoxes[n]);
            }
            flow.Controls.Add(Row(pr.ToArray()));
            if (job.Prices[1] > 0)
                flow.Controls.Add(Note("등록할 때: 정상가 = 1개 가격 × 개수, 위 가격과의 차액은 네이버 즉시할인·쿠팡 할인가로 표시 (예: 2개 정상가 " + Won(Pipeline.NormalPrice(job, 2)) + " → " + Won(job.Prices[2]) + ")"));
            if (Enumerable.Range(1, 6).Any(n => job.Prices[n] != job.FormulaPrices[n])) flow.Controls.Add(Note("빨간 숫자 = 식 가격(" + string.Join(", ", Enumerable.Range(1, 6).Select(n => Won(job.FormulaPrices[n]))) + ")이 하한선보다 낮아 하한선 × 개수로 올림"));

            // 이미지
            flow.Controls.Add(Section("대표이미지 (1~6통) · 추가이미지 — 누르면 크게 봅니다"));

            var imgToolbar = Row(
                Btn("🎨 AI 대표이미지 생성 (무료)", async () =>
                {
                    try
                    {
                        Status("AI 엔진으로 3D 대표이미지 생성 중 (약 3~5초)...");
                        string topicKo;
                        string prompt = AiImageGen.BuildPrompt(job, out topicKo);
                        var bmp = await AiImageGen.GenerateFreeAsync(prompt, Status);
                        if (bmp != null)
                        {
                            AiImageGen.ApplyImageToJob(job, bmp, learned, Status);
                            ShowJob(job);
                            Status($"✔ [{topicKo}] 3D 대표이미지 및 1~6통 배지 합성이 완료되었습니다!");
                        }
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, "AI 이미지 생성 오류: " + ex.Message, "오류");
                    }
                }),
                Btn("⚡ 어사이드(Aside) 챗GPT 생성", () =>
                {
                    AiImageGen.OpenAsideWithPrompt(job, Status);
                    MessageBox.Show(this, "어사이드(Aside) 브라우저로 챗GPT가 열렸으며, 고화질 팩샷 프롬프트가 복사되었습니다!\n\n1. 챗GPT 대화창 또는 어사이드 에이전트에 'Ctrl + V'로 붙여넣고 엔터를 누르세요.\n2. 생성된 이미지를 우클릭하여 '이미지 복사' 하신 뒤,\n3. 판매도구에서 [📋 클립보드 사진 즉시 붙여넣기]를 누르시면 1~6통 및 네이버 대표이미지로 1초 만에 자동 합성됩니다!", "어사이드 챗GPT 연동");
                }),
                Btn("📋 클립보드 사진 즉시 붙여넣기", () =>
                {
                    if (AiImageGen.PasteFromClipboard(job, learned, Status))
                    {
                        ShowJob(job);
                        Status($"✔ [{job.Code}] 클립보드 이미지로 대표이미지(1~6통 및 네이버) 합성이 완료되었습니다!");
                    }
                }),
                Btn("📦 어사이드 일괄 파일 내보내기", () =>
                {
                    string jsonFile = AiImageGen.ExportAsideBatchTasks(jobs, Status);
                    if (!string.IsNullOrEmpty(jsonFile))
                    {
                        Process.Start("explorer.exe", $"/select,\"{jsonFile}\"");
                        MessageBox.Show(this, $"어사이드(Aside) 브라우저 에이전트에 전달할 일괄 작업 파일이 생성되었습니다!\n\n위치: {jsonFile}\n\nAside 브라우저의 에이전트에게\n'aside_batch_tasks.json 파일을 읽어서 각 상품마다 ChatGPT에서 prompt 내용으로 이미지를 생성하고 save_path에 저장해줘'\n라고 지시하시면 됩니다.", "어사이드 일괄 작업 생성 완료");
                    }
                }),
                Btn("📁 이미지 파일로 교체", () =>
                {
                    using (var ofd = new OpenFileDialog { Filter = "이미지 파일 (*.jpg;*.jpeg;*.png;*.webp)|*.jpg;*.jpeg;*.png;*.webp", Title = "대표이미지로 쓸 사진 선택" })
                    {
                        if (ofd.ShowDialog(this) == DialogResult.OK)
                        {
                            try
                            {
                                using (var fs = new FileStream(ofd.FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                                using (var raw = Image.FromStream(fs))
                                {
                                    var bmp = new Bitmap(raw);
                                    AiImageGen.ApplyImageToJob(job, bmp, learned, Status);
                                    ShowJob(job);
                                    Status("✔ 선택하신 이미지로 대표이미지 합성을 완료했습니다!");
                                }
                            }
                            catch (Exception ex)
                            {
                                MessageBox.Show(this, "이미지 파일 처리 오류: " + ex.Message, "오류");
                            }
                        }
                    }
                }),
                Btn("🔄 원래 사진으로 복구", () =>
                {
                    try
                    {
                        Status("공급사 원래 상품 사진으로 복구 중...");
                        string url = Pipeline.MainUrl(job);
                        using (var bmp = RepImages.Msgood.DownloadImage(url))
                        {
                            AiImageGen.ApplyImageToJob(job, bmp, learned, Status);
                            ShowJob(job);
                            Status("✔ 원래 상품 사진으로 복구 완료했습니다.");
                        }
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, "원래 사진 복구 실패: " + ex.Message, "오류");
                    }
                })
            );
            flow.Controls.Add(imgToolbar);
            flow.Controls.Add(Row(Enumerable.Range(1, 4).Select(n => (Control)Thumb(Pipeline.ImagePath(job, "extra", n))).ToArray()));
            flow.Controls.Add(Note("네이버 스토어 1개·2개 대표이미지 (상표 그대로, 글자판 없음)"));
            flow.Controls.Add(Row(Enumerable.Range(1, 2).Select(n => (Control)Thumb(Pipeline.NaverImagePath(job, n))).ToArray()));
            // 계정별로 실제 올라갈 대표이미지 (대표이미지 틀 적용). 처음 볼 때 만들고, 등록할 때 그대로 씀
            if (File.Exists(Pipeline.ImagePath(job, "rep", 1)))
                foreach (var plan in set.Accounts.Where(a => a.Use))
                {
                    var p = plan;
                    var cp = FrameImages.CoupangCounts(job, p).Select(n => (Control)Thumb(() => FrameImages.ForCoupang(job, p, n), n + "개")).ToArray();
                    if (cp.Length > 0) { flow.Controls.Add(Note("#" + p.Id + " 쿠팡 대표이미지 (" + FrameImages.StyleFor(p) + ")")); flow.Controls.Add(Row(cp)); }
                }

            // 카테고리·고시
            flow.Controls.Add(Section("카테고리 · 정보"));
            naverCatBox = new TextBox { Width = 90, Text = job.NaverCat ?? "" };
            naverCatBox.Leave += (s2, e2) => { if (current == job) ReadBack(job); };
            coupangCatBox = new TextBox { Width = 90, Text = job.CoupangCat ?? "" };
            volumeBox = new TextBox { Width = 80, Text = job.Volume ?? "" };
            healthBox = new CheckBox { Text = "건강기능식품", Checked = job.Health, AutoSize = true, Margin = new Padding(12, 5, 0, 0) };
            flow.Controls.Add(Row(Lbl("네이버", 50), naverCatBox, Note(job.NaverCatName ?? ""), Lbl("쿠팡", 40), coupangCatBox, Note(job.CoupangCatName ?? "")));
            var healthNote = Note(job.HealthNote ?? "");
            if ((job.HealthNote ?? "").StartsWith("⚠")) healthNote.ForeColor = Color.Crimson;
            flow.Controls.Add(Row(Lbl("1개 용량", 60), volumeBox, healthBox, healthNote));

            // 등록
            var regButton = new Button { Text = job.Status == "등록 완료" ? "다시 등록" : "등록", Width = 150, Height = 38, Font = Fnt(11f, FontStyle.Bold), Margin = new Padding(3, 14, 3, 3) };
            regButton.Click += async (s, e) => await RegisterJob(job, regButton, false);

            var retryButton = new Button { Text = "실패한 계정만 재시도", Width = 180, Height = 38, Font = Fnt(11f, FontStyle.Bold), BackColor = Color.FromArgb(255, 235, 235), ForeColor = Color.DarkRed, Margin = new Padding(3, 14, 3, 3) };
            retryButton.Visible = job.Status == "일부 실패" || (job.Results.Any(r => r.StartsWith("✖")) && job.Results.Any(r => r.StartsWith("✔")));
            retryButton.Click += async (s, e) => await RegisterJob(job, retryButton, true);

            var mode = (set.NaverSell ? "네이버 판매중" : "네이버 판매중지로 보관") + " · " + (set.CoupangApprove ? "쿠팡 승인요청까지" : "쿠팡 임시저장") + "  ([설정] 탭에서 바꿈)";
            flow.Controls.Add(Row(regButton, retryButton, Note(mode)));

            // 등록 결과 분리 표시 (성공 / 실패)
            var okList = job.Results.Where(r => r.StartsWith("✔")).ToList();
            var failList = job.Results.Where(r => r.StartsWith("✖")).ToList();
            if (okList.Count > 0)
            {
                var okLbl = new Label { Text = "등록 성공 (" + okList.Count + "건):\n" + string.Join("\n", okList), AutoSize = true, ForeColor = Color.DarkGreen, Font = Fnt(9.5f, FontStyle.Regular), Margin = new Padding(4, 6, 0, 2) };
                flow.Controls.Add(okLbl);
            }
            if (failList.Count > 0)
            {
                var failLbl = new Label { Text = "등록 실패 (" + failList.Count + "건):\n" + string.Join("\n", failList), AutoSize = true, ForeColor = Color.Firebrick, Font = Fnt(9.5f, FontStyle.Regular), Margin = new Padding(4, 4, 0, 2) };
                flow.Controls.Add(failLbl);
            }
            resultLabel = Note(job.Results.Count == 0 ? "" : "총 " + job.Results.Count + "건 (성공 " + okList.Count + "건, 실패 " + failList.Count + "건)");
            flow.Controls.Add(resultLabel);
            done();
            tabs.SelectedTab = reviewTab;
        }

        // 검토 화면에서 고친 값을 작업에 반영
        void ReadBack(Job job, bool names = true)
        {
            if (job != current || seedBox == null || seedBox.IsDisposed) return;
            // 시작 단어나 네이버 카테고리를 바꾸면 키워드를 알아서 다시 찾음 (대기열)
            string newSeed = seedBox.Text.Trim().Length > 0 ? seedBox.Text.Trim() : job.Seed;
            string newCat = naverCatBox.Text.Trim().Length > 0 ? naverCatBox.Text.Trim() : null;
            bool changed = job.Keywords.Count > 0 && (newSeed != job.Seed || newCat != job.NaverCat);
            job.Seed = newSeed;
            if (names) foreach (var kv in nameBoxes) job.Names[kv.Key] = Regex.Replace(kv.Value.Text.Trim(), @"\s+", " ");
            if (names && job.NaverOnly) foreach (var kv in nameBoxes) if (job.GivenNames.ContainsKey(kv.Key) && job.Names[kv.Key] != "") job.GivenNames[kv.Key] = job.Names[kv.Key];   // 고친 상품명은 [다시 만들기] 때도 그대로
            for (int n = 1; n <= 6; n++) { long p; if (priceBoxes[n] != null && long.TryParse(priceBoxes[n].Text.Replace(",", ""), out p) && p > 0) job.Prices[n] = p; }
            job.NaverCat = naverCatBox.Text.Trim().Length > 0 ? naverCatBox.Text.Trim() : null;
            job.CoupangCat = coupangCatBox.Text.Trim().Length > 0 ? coupangCatBox.Text.Trim() : null;
            job.Volume = volumeBox.Text.Trim();
            if (changed && job.Status != "대기" && job.Status != "진행 중")
            {
                if (newCat != null) job.NaverCatName = null;
                job.OrderMode = set.OrderMode;
                job.Status = "대기"; job.Pending = "keywords"; job.Step = "시작 단어·카테고리가 바뀌어 키워드 다시 찾기 대기";
                Status("[" + job.Code + "] 시작 단어·카테고리가 바뀌어 키워드·상품명·쿠팡 검색어를 다시 찾습니다 (대기열).");
                BeginInvoke(new Action(() => { RefreshList(); Pump(); }));
            }
            job.Health = healthBox.Checked;
            if (tagsBox != null && !tagsBox.IsDisposed)
            {
                job.CoupangTags1 = Tags(tagsBox.Text);
                job.CoupangTags = job.CoupangTags1;
                // 검색어 칸에 넣은 단어는 상품명에서 뺌
                foreach (var k in job.Keywords.Skip(1))
                    if (job.CoupangTags.Contains(k.Word, StringComparer.OrdinalIgnoreCase) && !job.DraftTags.Contains(k.Word, StringComparer.OrdinalIgnoreCase)) k.TagReason = k.TagReason ?? "직접";
            }
            if (tagsBox2 != null && !tagsBox2.IsDisposed) job.CoupangTags2 = Tags(tagsBox2.Text);
            if (tagsBox3 != null && !tagsBox3.IsDisposed) job.CoupangTags3 = Tags(tagsBox3.Text);
            Store.SaveJob(job);
        }

        // 대기열에 넣기: "keywords" = 키워드·상품명·쿠팡 검색어 다시, "tags" = 쿠팡 검색어만 다시
        Task Queue(Job job, string what)
        {
            if (job.Status == "진행 중" || (job.Status == "대기" && job.Pending == null)) { Status("[" + job.Code + "] 이미 대기열에 있습니다."); return Task.FromResult(0); }
            ReadBack(job);
            job.OrderMode = set.OrderMode;
            job.Status = "대기"; job.Pending = what; job.Step = what == "tags" ? "쿠팡 검색어 다시 찾기 대기" : "키워드 다시 찾기 대기";
            Store.SaveJob(job);
            RefreshList();
            ShowJob(job);
            Status("[" + job.Code + "] 대기열에 넣었습니다" + (pumping ? " (앞의 상품이 끝나면 차례로 합니다)." : "."));
            Pump();
            return Task.FromResult(0);
        }

        Task RefindKeywords(Job job) { return Queue(job, "keywords"); }

        // msgood4u 에 로그인돼 있으면, 로그인 없이 만든 초안(가격 없음)의 가격을 알아서 채움
        async Task QueuePriceIfLoggedIn()
        {
            if (msgoodView.CoreWebView2 == null || !await msgood.IsLoggedIn()) return;
            bool added = false;
            foreach (var j in jobs.Where(j => j.NeedPrice && j.Status == "검토 대기"))
            { j.Status = "대기"; j.Pending = "price"; j.Step = "가격 다시 계산 대기"; Store.SaveJob(j); added = true; }
            RefreshList();
            if (added) Pump();
        }

        // 한 마켓만 올린 뒤 상태: 다른 마켓이 아직 안 올라갔으면 "네이버만 등록"/"쿠팡만 등록" (작업 중 탭에 남아 나머지 마켓 전체 등록에 잡힘)
        string StatusAfterRegister(Job job, string only)
        {
            if (job.Results.Any(r => r.StartsWith("✖"))) return "일부 실패";
            var use = set.Accounts.Where(a => a.Use).ToList();
            bool naverNeeded = use.Any(a => a.Counts(a.NaverCounts).Any(n => n <= 2));
            bool coupangNeeded = !job.CoupangBanned && !job.NaverOnly && use.Any(a => a.Counts(a.CoupangCounts).Count > 0);
            bool hasNaver = job.Registered_Ids.Keys.Any(k => k.StartsWith("n"));
            bool hasCoupang = job.Registered_Ids.Keys.Any(k => k.StartsWith("c"));
            if (naverNeeded && !hasNaver && hasCoupang) return "쿠팡만 등록";
            if (coupangNeeded && !hasCoupang && hasNaver) return "네이버만 등록";
            return "등록 완료";
        }

        async Task RegisterJob(Job job, Button b, bool failedOnly = false, string only = null)
        {
            ReadBack(job);
            if (job.Status == "대기" || job.Status == "진행 중")
            {
                MessageBox.Show(this, "시작 단어·카테고리가 바뀌어 키워드를 다시 찾는 중입니다. 끝나면 확인 후 등록하세요.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var errors = new List<string>();
            foreach (var kv in nameBoxes)
            {
                if (kv.Value.TextLength == 0) errors.Add(Naming.NameLabel(kv.Key) + " 상품명이 비었습니다");
                if (kv.Value.TextLength > Naming.MaxLen(kv.Key)) errors.Add(Naming.NameLabel(kv.Key) + " 상품명이 " + Naming.MaxLen(kv.Key) + "자를 넘습니다");
            }
            for (int n = 1; n <= 6; n++) if (job.Floor > 0 && job.Prices[n] < job.Floor * n) errors.Add(n + "개 가격이 하한선(" + Won(job.Floor * n) + ")보다 낮습니다");
            if (job.NeedPrice || job.Prices[1] <= 0) errors.Add("도매가·가격이 없습니다. msgood4u 에 로그인한 뒤 [가격 다시 계산]을 누르세요");
            if (!File.Exists(Pipeline.ImagePath(job, "rep", 1))) errors.Add("대표이미지가 없습니다");
            if (errors.Count > 0) { MessageBox.Show(this, string.Join("\n", errors), Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            var accs = set.Accounts.Where(a => a.Use).Select(a => "#" + a.Id).ToList();
            string onlyName = only == "naver" ? "네이버(스마트스토어)" : only == "coupang" ? "쿠팡" : null;
            if (only == "coupang" && job.CoupangBanned) { MessageBox.Show(this, "[" + job.Code + "] 은 msgood '쿠팡등록금지' 상품이라 쿠팡에 올리지 않습니다.", Text); return; }
            string prompt = onlyName != null
                ? "[" + job.Code + "] 를 " + string.Join(", ", accs) + " 계정의 " + onlyName + "에만 등록합니다. (다른 마켓은 건드리지 않음)\n" +
                  (only == "naver" ? (set.NaverSell ? "네이버는 판매중으로 올라갑니다." : "네이버는 등록 후 판매중지로 보관합니다.") : (set.CoupangApprove ? "쿠팡은 승인요청까지 합니다." : "쿠팡은 임시저장만 합니다.")) +
                  "\n이미 올라가 있는 상품은 건너뜁니다.\n\n진행할까요?"
                : failedOnly
                ? "[" + job.Code + "] 실패했던 계정/항목만 다시 등록을 시도합니다.\n진행할까요?"
                : "[" + job.Code + "] 를 " + string.Join(", ", accs) + " 계정에 등록합니다.\n" + (set.NaverSell ? "네이버는 판매중으로 올라갑니다." : "네이버는 등록 후 판매중지로 보관합니다 (스마트스토어에서 판매중으로 바꾸면 판매 시작).") +
                  "\n" + (set.CoupangApprove ? "쿠팡은 승인요청까지 합니다." : "쿠팡은 임시저장만 합니다.") + "\n\n진행할까요?";
            if (MessageBox.Show(this, prompt, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            if (Accounts.IsBusy(job.Code)) { MessageBox.Show(this, "[" + job.Code + "] 은 지금 등록하는 중입니다 (검토 대기 전체 등록·휴대폰 등록). 끝난 뒤 결과를 보세요.", Text); return; }
            b.Enabled = false;
            resultLabel.Text = onlyName != null ? onlyName + " 등록 중..." : failedOnly ? "실패한 계정 재시도 중..." : "등록 중...";
            if (only == null) { if (!failedOnly) job.Results.Clear(); else job.Results.RemoveAll(r => r.StartsWith("✖")); }
            try
            {
                await Task.Run(() => Accounts.Register(job, set, m => Status("[" + job.Code + "] " + m), failedOnly, only));
                bool ok = job.Results.Any(r => r.StartsWith("✔"));
                if (ok)
                {
                    Accounts.Learn(job, learned);
                    Store.Save(Store.LearnPath, learned);
                    job.Status = StatusAfterRegister(job, only);
                    job.Registered = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                }
                Status("[" + job.Code + "] " + (ok ? "등록했습니다. 고친 내용은 학습했습니다." : "등록하지 못했습니다."));
            }
            catch (Exception ex) { job.Results.Add("✖ " + ex.Message); }
            finally
            {
                b.Enabled = true;
                Store.SaveJob(job);
                RefreshList();
                if (current == job) ShowJob(job);
            }
        }

        class AccountRowControls
        {
            public AccountPlan Plan;
            public CheckBox Use;
            public TextBox BusinessId;
            public ComboBox Style;
            public TextBox NaverTemplate;
            public TextBox CoupangTemplate;
            public TextBox NaverCounts;
            public TextBox CoupangCounts;
        }

        // ── 설정
        void BuildSettingsTab()
        {
            ClearDispose(settingsTab);
            var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(12) };
            settingsTab.Controls.Add(flow);
            flow.Controls.Add(Section("계정별 등록 (#1 #2 #3 은 서로 다른 판매자 계정)"));
            flow.Controls.Add(Row(Lbl("", 70), Lbl("사업자ID", 95), Lbl("상품명 스타일", 90), Lbl("대표이미지 틀", 105), Lbl("네이버 틀번호", 115), Lbl("쿠팡 틀번호", 115), Lbl("스토어수", 75), Lbl("쿠팡수", 75), Lbl("msgood 로그인", 170), Lbl("키 상태", 150)));
            var rows = new List<AccountRowControls>();
            foreach (var a in set.Accounts)
            {
                var use = new CheckBox { Text = "#" + a.Id + " 사용", Checked = a.Use, Width = 70, Margin = new Padding(3, 5, 0, 0) };
                var bid = new TextBox { Width = 95, Text = a.BusinessId ?? "" };
                var style = new ComboBox { Width = 90, DropDownStyle = ComboBoxStyle.DropDownList };
                style.Items.AddRange(new object[] { "기본", "브랜드 앞", "효능 앞", "함량 앞" });
                style.SelectedItem = string.IsNullOrEmpty(a.NameStyle) ? "기본" : a.NameStyle;
                var frame = new ComboBox { Width = 105, DropDownStyle = ComboBoxStyle.DropDownList };
                frame.Items.Add(FrameImages.Auto); frame.Items.AddRange(RepImages.Frames.Names);
                frame.SelectedItem = string.IsNullOrEmpty(a.ImageFrame) || !frame.Items.Contains(a.ImageFrame) ? FrameImages.Auto : a.ImageFrame;
                var nt = new TextBox { Width = 115, Text = a.NaverTemplate };
                var ct = new TextBox { Width = 115, Text = a.CoupangTemplate };
                var nc = new TextBox { Width = 75, Text = a.NaverCounts };
                var cc = new TextBox { Width = 75, Text = a.CoupangCounts };
                var cr = MsgoodCred.Load(a.Id);
                string mgStatus = cr == null ? "msgood ✖" : ((cr.HasMember ? "회원✔ " : "") + (cr.HasSeller ? "셀러✔" : "")).Trim();
                if (string.IsNullOrEmpty(mgStatus)) mgStatus = "msgood ✖";
                var mgBtn = Btn("msgood 로그인", () => ShowMsgoodLoginDialog(a.Id));
                var mgLabel = Note(mgStatus);
                string keys;
                try { var c = Accounts.Config(a.Id); keys = c == null ? "키 파일 없음" : (c.HasNaver ? "네이버 ✔" : "네이버 키 없음") + " · " + (c.HasCoupang ? "쿠팡 ✔" : "쿠팡 키 없음"); }
                catch (Exception ex) { keys = "키 파일 오류: " + ex.Message; }
                flow.Controls.Add(Row(use, bid, style, frame, nt, ct, nc, cc, mgBtn, mgLabel, Note(keys)));
                rows.Add(new AccountRowControls { Plan = a, Use = use, BusinessId = bid, Style = style, NaverTemplate = nt, CoupangTemplate = ct, NaverCounts = nc, CoupangCounts = cc });
                // 계정 줄은 고치는 즉시 저장 ([저장]을 안 누르고 [msgood 로그인] 등을 눌러 화면이 다시 그려지면 입력이 사라지던 문제)
                var plan = a;
                EventHandler commit = (s, e) =>
                {
                    plan.Use = use.Checked; plan.BusinessId = bid.Text.Trim(); plan.NameStyle = Convert.ToString(style.SelectedItem); plan.ImageFrame = Convert.ToString(frame.SelectedItem);
                    plan.NaverTemplate = nt.Text.Trim(); plan.CoupangTemplate = ct.Text.Trim(); plan.NaverCounts = nc.Text.Trim(); plan.CoupangCounts = cc.Text.Trim();
                    try { Store.Save(Store.SettingsPath, set); } catch { }
                };
                use.CheckedChanged += commit; style.SelectedIndexChanged += commit; frame.SelectedIndexChanged += commit;
                foreach (var tb in new[] { bid, nt, ct, nc, cc }) tb.TextChanged += commit;
            }
            flow.Controls.Add(Note("사업자ID: PC 간 상품명 공유 기록에 남길 사업자 식별자 (예: 상호 또는 사업자번호).\n" +
                                   "상품명 스타일: 기본(키워드 순) / 브랜드 앞 / 효능 앞 / 함량 앞.\n" +
                                   "대표이미지 틀: 쿠팡 대표이미지 모양 (네이버는 틀 없이 원래 사진·1+1). 자동 = 이 PC·계정마다 다른 틀 (자동일 때 " + string.Join(", ", set.Accounts.Select(x => "#" + x.Id + " " + FrameImages.StyleFor(new AccountPlan { Id = x.Id }))) + "). 기본(사진만) = 예전 사진 그대로.\n" +
                                   "틀 상품: 그 계정에 이미 등록된 상품 하나(배송·반품·A/S·공지 설정을 그대로 복사). 스토어 개수는 1,2 까지, 쿠팡 개수는 1~6 중 쉼표로.\n" +
                                   "#2·#3 키는 api_keys.json 의 naver_commerce_2 / coupang_2 (#3 은 _3) 칸에 넣습니다.\n" +
                                   "이 PC 상품명 번호: " + set.PcStyle + (set.PcStyle == 0 ? " (원래 방식)" : " (다른 PC와 같은 상품이어도 상품명 짜임·순서를 다르게 만듦)")));

            flow.Controls.Add(Section("공통"));
            var sharedBox = new TextBox { Width = 360, Text = set.SharedFolder ?? "" };
            var browseBtn = Btn("폴더 선택", () =>
            {
                using (var fbd = new FolderBrowserDialog())
                {
                    if (fbd.ShowDialog() == DialogResult.OK) sharedBox.Text = fbd.SelectedPath;
                }
            });
            flow.Controls.Add(Row(Lbl("공유 키워드 기록 폴더", 150), sharedBox, browseBtn, Note("PC 간 상품명 중복 방지 (예: 구글 드라이브 폴더)")));
            var ratio = new TextBox { Width = 50, Text = set.MaxRatio.ToString() };
            var normal = new TextBox { Width = 50, Text = set.NormalRate.ToString() };
            var stock = new TextBox { Width = 60, Text = set.Stock.ToString() };
            var daily = new TextBox { Width = 50, Text = set.DailyLimit.ToString() };
            var tagMin = new TextBox { Width = 60, Text = set.TagMinVolume.ToString() };
            var reuseN = new TextBox { Width = 40, Text = set.MaxReuse.ToString() };
            var reuseT = new TextBox { Width = 70, Text = set.ReuseMaxTotal.ToString() };
            var paused = new CheckBox { Text = "네이버는 판매중으로 바로 등록 (끄면 판매중지로 보관)", Checked = set.NaverSell, AutoSize = true };
            var approve = new CheckBox { Text = "쿠팡은 승인요청까지 (끄면 임시저장)", Checked = set.CoupangApprove, AutoSize = true };
            flow.Controls.Add(Row(Lbl("소형키워드 기준: 상품총수량 <", 190), ratio, Lbl("× 월간검색량", 90), Lbl("정상가 배수", 80), normal, Lbl("재고", 40), stock, Lbl("하루 최대", 70), daily));
            flow.Controls.Add(Row(Lbl("쿠팡 검색어: 월간검색량", 150), tagMin, Lbl("이상인 브랜드·위험 단어·상품에 없는 말만 넣음", 300)));
            flow.Controls.Add(Row(Lbl("상품끼리 키워드 겹침: 같은 말은 최대", 230), reuseN, Lbl("개 상품까지, 상품총수량 <", 160), reuseT, Lbl("이고 배율 조건에 맞는 말만", 200)));
            {
                var tk = SmallKeyword.TrendKeys.Load(Store.Dir);
                var trendState = Note(tk.Ready ? "키 있음" + (Pipeline.TrendNote != null ? " · 마지막 조회 " + Pipeline.TrendNote : "")
                                               : "키 없음 → 키 파일의 naver_apihub 칸에 NAVER API HUB 인증 정보(Client ID / Client Secret)를 넣으면 켜집니다");
                flow.Controls.Add(Row(Lbl("최근 급상승 키워드 (검색어 트렌드)", 230), trendState,
                    Btn("키 확인", async () =>
                    {
                        var k = SmallKeyword.TrendKeys.Load(Store.Dir);
                        if (!k.Ready) { trendState.Text = "키 없음: 키 파일의 naver_apihub 칸을 채우고 저장한 뒤 다시 눌러 주세요"; return; }
                        trendState.Text = "확인 중...";
                        try
                        {
                            var r = await System.Threading.Tasks.Task.Run(() => new SmallKeyword.Trend(k).Get(new[] { "오메가3" }, DateTime.Today, null));
                            SmallKeyword.TrendInfo t;
                            trendState.Text = r.TryGetValue("오메가3", out t) ? "정상 ✔ (예: 오메가3 최근 28일 " + (t.Growth < 0 ? "-" : t.Growth.ToString("0.00") + "배") + ")" : "응답은 왔지만 결과가 비어 있습니다";
                        }
                        catch (Exception ex) { trendState.Text = ex.Message; }
                    })));
                flow.Controls.Add(Note("최근 28일 검색이 그 전 석 달 평균보다 1.5배 이상이고 작년 이맘때보다도 많으며 월간검색량 300 이상인 말을 '급상승'으로 보고 상품명에 먼저 넣습니다. 매년 이맘때 오르는 계절 말은 빼고 봅니다."));
            }
            flow.Controls.Add(paused);
            flow.Controls.Add(approve);
            flow.Controls.Add(Row(
                Btn("저장", () =>
                {
                    foreach (var r in rows)
                    {
                        r.Plan.Use = r.Use.Checked;
                        r.Plan.BusinessId = r.BusinessId.Text.Trim();
                        r.Plan.NameStyle = Convert.ToString(r.Style.SelectedItem);
                        r.Plan.NaverTemplate = r.NaverTemplate.Text.Trim();
                        r.Plan.CoupangTemplate = r.CoupangTemplate.Text.Trim();
                        r.Plan.NaverCounts = r.NaverCounts.Text.Trim();
                        r.Plan.CoupangCounts = r.CoupangCounts.Text.Trim();
                    }
                    set.SharedFolder = sharedBox.Text.Trim();
                    double d; int i;
                    if (double.TryParse(ratio.Text, out d) && d > 0) set.MaxRatio = d;
                    if (double.TryParse(normal.Text, out d) && d > 0) set.NormalRate = d;
                    if (int.TryParse(stock.Text, out i) && i > 0) set.Stock = i;
                    if (int.TryParse(daily.Text, out i) && i > 0) set.DailyLimit = i;
                    long lv; if (long.TryParse(tagMin.Text, out lv) && lv >= 0) set.TagMinVolume = lv;
                    if (int.TryParse(reuseN.Text, out i) && i >= 1) set.MaxReuse = i;
                    if (long.TryParse(reuseT.Text, out lv) && lv >= 0) set.ReuseMaxTotal = lv;
                    set.CoupangApprove = approve.Checked;
                    set.NaverSell = paused.Checked;
                    Store.Save(Store.SettingsPath, set);
                    Accounts.Reset();
                    BuildSettingsTab(); RefreshList();
                    Status("설정을 저장했습니다.");
                }),
                Btn("키 파일 열기 (메모장)", () => Process.Start("notepad.exe", "\"" + Accounts.KeyFile + "\"")),
                Btn("키 다시 읽기", () => { Accounts.Reset(); BuildSettingsTab(); })));
            flow.Controls.Add(Note("키 파일: " + Accounts.KeyFile));

            // msgood4u 자동 로그인 안내
            flow.Controls.Add(Section("msgood4u 자동 로그인 (계정별 암호화 저장)"));
            flow.Controls.Add(Note("각 사업자(계정 #1, #2, #3)마다 msgood4u 회원/셀러 로그인을 따로 사용합니다.\n위 '계정별 등록' 표의 각 계정 줄에서 [msgood 로그인] 버튼을 눌러 아이디·비밀번호를 설정하세요."));
            flow.Controls.Add(Row(
                Btn("#1 지금 로그인", async () => { tabs.SelectedTab = msgoodTab; if (await msgood.AutoLogin(Status, MsgoodCred.Load("1"))) await QueuePriceIfLoggedIn(); }),
                Btn("#2 지금 로그인", async () => { tabs.SelectedTab = msgoodTab; if (await msgood.AutoLogin(Status, MsgoodCred.Load("2"))) await QueuePriceIfLoggedIn(); }),
                Btn("#3 지금 로그인", async () => { tabs.SelectedTab = msgoodTab; if (await msgood.AutoLogin(Status, MsgoodCred.Load("3"))) await QueuePriceIfLoggedIn(); })));
            flow.Controls.Add(Note("비밀번호는 이 PC의 Windows 사용자 전용 암호화(DPAPI)로 저장되어 배포 파일에 포함되지 않으며 외부로 유출되지 않습니다."));

            // 휴대폰 앱
            flow.Controls.Add(Section("휴대폰 앱 (안드로이드) — 같은 와이파이 또는 Tailscale 로 이 PC에 접속"));
            var mobOn = new CheckBox { Text = "휴대폰 앱 서버 켜기", Checked = set.MobileOn, AutoSize = true };
            mobOn.CheckedChanged += (s, e) => { set.MobileOn = mobOn.Checked; Store.Save(Store.SettingsPath, set); if (set.MobileOn) mobile.Start(set.MobilePort, () => set.MobileKey, OnMobile, StockLog); else mobile.Stop(); BuildSettingsTab(); };
            flow.Controls.Add(Row(mobOn, Note("상태: " + mobile.State)));
            flow.Controls.Add(new Label { AutoSize = true, Font = Fnt(13f, FontStyle.Bold), ForeColor = Color.FromArgb(30, 60, 120),
                Text = "연결 키: " + set.MobileKey + "\n앱에 넣을 주소: " + string.Join("  /  ", MobileServer.Addresses().Select(a => a.Split(' ')[0] + ":" + set.MobilePort)) });
            flow.Controls.Add(Note(string.Join("\n", MobileServer.Addresses().Select(a => "· " + a))));
            flow.Controls.Add(Note("앱 설치: 휴대폰이 같은 와이파이일 때 휴대폰 인터넷 창에서 http://" + (MobileServer.Addresses().Select(x => x.Split(' ')[0]).FirstOrDefault(x => !x.StartsWith("100.")) ?? "PC주소") + ":" + set.MobilePort + "/app.apk 를 열어 받고 설치 (출처를 알 수 없는 앱 허용 필요)"));
            flow.Controls.Add(Row(Btn("연결 키 새로 만들기", () => { set.MobileKey = NewKey(); Store.Save(Store.SettingsPath, set); BuildSettingsTab(); Status("연결 키를 바꿨습니다. 휴대폰 앱에 새 키를 넣어 주세요."); })));
            flow.Controls.Add(Note("처음 켜면 Windows 방화벽 창이 뜹니다 → '개인 네트워크'와 '공용 네트워크' 모두 허용해 주세요 (Tailscale 연결은 공용으로 잡힐 수 있음).\n" +
                                   "밖에서 쓰려면: PC와 휴대폰에 Tailscale 앱을 설치하고 같은 계정으로 로그인 → 위 주소 중 100. 으로 시작하는 주소를 앱에 넣으세요."));

            // 텔레그램 알림
            flow.Controls.Add(Section("알림 설정 (휴대폰 앱 및 텔레그램)"));
            var notifyDraftBox = new CheckBox { Text = "초안 완성 알림 받기 (체크 해제 시 초안 알림을 끄고 발주·품절 알림만 전송)", AutoSize = true, Checked = set.NotifyDraft };
            notifyDraftBox.CheckedChanged += (s, e) => { set.NotifyDraft = notifyDraftBox.Checked; Store.Save(Store.SettingsPath, set); };
            flow.Controls.Add(Row(notifyDraftBox));
            var tg = TelegramNotify.Cred;
            var tgToken = new TextBox { Width = 330, UseSystemPasswordChar = true };
            var tgOn = new CheckBox { Text = "텔레그램으로 알림 받기", AutoSize = true, Checked = tg != null && tg.On, Enabled = tg != null && !string.IsNullOrEmpty(tg.ChatId) };
            tgOn.CheckedChanged += (s, e) => { var c = TelegramCred.Load(); if (c == null) return; c.On = tgOn.Checked; c.Save(); TelegramNotify.Reload(); };
            string tgState = tg == null || string.IsNullOrEmpty(tg.Token) ? "연결 안 됨"
                           : string.IsNullOrEmpty(tg.ChatId) ? "봇 @" + tg.BotName + " 확인됨 · 텔레그램에서 /start 를 보낸 뒤 '연결 확인'을 눌러 주세요"
                           : "연결됨: " + (string.IsNullOrEmpty(tg.ChatName) ? "대화방 " + tg.ChatId : tg.ChatName) + " (봇 @" + tg.BotName + ")";
            flow.Controls.Add(Row(tgOn, Note("상태: " + tgState + (TelegramNotify.LastError != null ? "  /  마지막 오류: " + TelegramNotify.LastError : ""))));
            flow.Controls.Add(Row(Lbl("봇 토큰", 80), tgToken, Note(tg != null && !string.IsNullOrEmpty(tg.Token) ? "(저장됨 · 바꿀 때만 입력)" : "")));
            flow.Controls.Add(Row(
                Btn("연결 확인", async () =>
                {
                    string token = tgToken.Text.Trim();
                    if (token.Length == 0 && tg != null) token = tg.Token ?? "";
                    if (token.Length == 0) { MessageBox.Show(this, "봇 토큰을 넣어 주세요.", "텔레그램 알림"); return; }
                    string msg;
                    try { msg = await Task.Run(() => TelegramNotify.Connect(token)); }
                    catch (Exception ex) { msg = "연결하지 못했습니다: " + ex.Message; }
                    MessageBox.Show(this, msg, "텔레그램 알림");
                    BuildSettingsTab();
                }),
                Btn("테스트 알림 보내기", async () =>
                {
                    string msg;
                    try { msg = await Task.Run(() => TelegramNotify.Test()); }
                    catch (Exception ex) { msg = "보내지 못했습니다: " + ex.Message; }
                    MessageBox.Show(this, msg, "텔레그램 알림");
                }),
                Btn("연결 지우기", () => { TelegramCred.Delete(); TelegramNotify.Reload(); BuildSettingsTab(); Status("텔레그램 연결을 지웠습니다."); })));
            flow.Controls.Add(Note("처음 한 번만:\n" +
                                   "1) 텔레그램 앱에서 @BotFather 를 찾아 대화 → /newbot 입력 → 봇 이름과 아이디(끝이 bot)를 정하면 '토큰'(숫자:글자)을 줍니다.\n" +
                                   "2) 그 토큰을 위 '봇 토큰' 칸에 붙여 넣고 '연결 확인'을 누릅니다.\n" +
                                   "3) 텔레그램에서 방금 만든 내 봇을 열어 [시작]을 누르고, 다시 '연결 확인'을 누르면 끝. 연결 메시지가 텔레그램에 옵니다.\n" +
                                   "봇은 사람마다 각자 만듭니다. 토큰은 이 PC에 암호화해서 저장하고 배포용에는 들어가지 않습니다. 알림에는 고객 이름·주소를 넣지 않습니다."));

            // 자동 업데이트 (GitHub Releases)
            flow.Controls.Add(Section("프로그램 자동 업데이트 (GitHub Releases)"));
            var repoBox = new TextBox { Width = 260, Text = set.GithubRepo ?? "" };
            var autoChk = new CheckBox { Text = "새 버전이 나오면 묻지 않고 자동 업데이트 (초안 하나가 끝난 뒤, 발주 시간 앞뒤는 피함)", AutoSize = true, Checked = set.AutoUpdateCheck, Margin = new Padding(10, 6, 0, 0) };
            flow.Controls.Add(Row(Lbl("GitHub 저장소", 110), repoBox, autoChk,
                Btn("저장", () =>
                {
                    set.GithubRepo = repoBox.Text.Trim();
                    set.AutoUpdateCheck = autoChk.Checked;
                    Store.Save(Store.SettingsPath, set);
                    Status("GitHub 저장소 설정을 저장했습니다.");
                }),
                Btn("지금 업데이트 확인", async () =>
                {
                    set.GithubRepo = repoBox.Text.Trim();
                    set.AutoUpdateCheck = autoChk.Checked;
                    Store.Save(Store.SettingsPath, set);
                    await AutoUpdater.CheckAndPromptAsync(set.GithubRepo, false);
                })));
            flow.Controls.Add(Note("내 GitHub 저장소(예: 아이디/저장소명, 또는 releases/latest API URL)를 적어 두면,\n내 PC에서 빌드하여 GitHub에 올렸을 때 다른 사용자가 프로그램을 켤 때 알아서 최신 버전으로 자동 업데이트됩니다.\n현재 프로그램 버전: v" + AutoUpdater.CurrentVersion));

            // AI 대표이미지 자동 생성
            flow.Controls.Add(Section("AI 3D 대표이미지 자동 생성"));
            var autoAiChk = new CheckBox { Text = "상품 대기열 추가 시 AI 3D 대표이미지 자동 생성 (공급사 겹치는 사진 대신 나만의 독창적 썸네일)", Checked = set.AutoAiImage, AutoSize = true };
            autoAiChk.CheckedChanged += (s, e) =>
            {
                set.AutoAiImage = autoAiChk.Checked;
                Store.Save(Store.SettingsPath, set);
                Status(set.AutoAiImage ? "AI 대표이미지 자동 생성을 켰습니다." : "AI 대표이미지 자동 생성을 껐습니다.");
            };
            flow.Controls.Add(Row(autoAiChk));
            flow.Controls.Add(Note("켜두시면 상품번호를 넣을 때 공급사의 뻔한 사진 대신, AI가 상품 성분에 맞는 세련된 3D 보틀 이미지를 자동으로 생성해 1~6통 배지를 합성합니다. (검토 화면에서도 언제든 원클릭으로 다시 생성/교체 가능)"));
        }

        // ── 품절·판매
        // 잠근 키워드 자료의 코드 입력 (한 번만). 맞으면 이 PC에만 들어가고, 다음 자료는 업데이트로 저절로 들어감
        async void EnterPackCode()
        {
            string code = null;
            using (var d = new Form { Text = "키워드 자료 코드 넣기", ClientSize = new Size(440, 130), FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MaximizeBox = false, MinimizeBox = false })
            {
                var box = new TextBox { Location = new Point(16, 48), Width = 408 };
                var ok = new Button { Text = "넣기", Location = new Point(268, 88), Size = new Size(75, 28), DialogResult = DialogResult.OK };
                var no = new Button { Text = "취소", Location = new Point(349, 88), Size = new Size(75, 28), DialogResult = DialogResult.Cancel };
                d.Controls.AddRange(new Control[] { new Label { Text = "받은 코드를 붙여넣으세요. 이 PC에만 적용됩니다.", Location = new Point(16, 18), AutoSize = true }, box, ok, no });
                d.AcceptButton = ok; d.CancelButton = no;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                code = box.Text;
            }
            if (Naming.PcStyle == 0 && MessageBox.Show(this, "이 PC는 다른 사장님 자료를 쓰는 PC로 보입니다. 그래도 이 PC에 넣을까요?", "확인", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            try
            {
                string m = await Task.Run(() => KeywordPack.Enter(code));
                StockLog(m);
                MessageBox.Show(this, m + "\n\n새로 만드는 초안부터 씁니다.", "넣기 완료", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { StockLog("※ 키워드 자료를 못 넣음: " + ex.Message); MessageBox.Show(this, ex.Message, "못 넣음", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        void StockLog(string m)
        {
            if (InvokeRequired) { BeginInvoke(new Action(() => StockLog(m))); return; }
            lock (recentLog) { recentLog.Add(DateTime.Now.ToString("MM-dd HH:mm") + "  " + m); if (recentLog.Count > 80) recentLog.RemoveAt(0); }
            if (stockLog != null) stockLog.AppendText(DateTime.Now.ToString("MM-dd HH:mm") + "  " + m + "\r\n");
            // 껐다 켜도 왜 발주가 안 됐는지 볼 수 있게 파일에도 남김 (받는 사람 이름은 빼고)
            try
            {
                string lf = Path.Combine(Store.Dir, "order_log.txt");
                if (File.Exists(lf) && new FileInfo(lf).Length > 500000) File.WriteAllLines(lf, File.ReadAllLines(lf, System.Text.Encoding.UTF8).Reverse().Take(1500).Reverse(), System.Text.Encoding.UTF8);
                File.AppendAllText(lf, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + Regex.Replace(m ?? "", @"(\[[0-9?-]+ x\d+\]) [^(]*", "$1 ").Trim() + "\r\n", System.Text.Encoding.UTF8);
            }
            catch { }
            Status(m);
        }

        // auto: 자동(묻지 않고 반영). 아니면 바꿀 목록을 보여 주고 물어봄
        async Task StockRun(bool auto)
        {
            if (stockBusy) return;
            stockBusy = true;
            try
            {
                var plan = await Task.Run(() => StockSync.Plan(set, StockLog));
                if (plan.Count == 0) { StockLog("바꿀 상품이 없습니다 (품절된 상품이 스토어에 판매 중이지 않음)."); return; }
                foreach (var c in plan) StockLog("  · " + c);
                if (!auto && MessageBox.Show(this, string.Join("\n", plan.Select(c => c.ToString()).Take(30)) + (plan.Count > 30 ? "\n…" : "") + "\n\n위 " + plan.Count + "개를 바꿀까요?\n(네이버: 판매중지·판매중 / 쿠팡: 옵션 판매중지·재개)",
                                             "품절 연동", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) { StockLog("바꾸지 않았습니다."); return; }
                await Task.Run(() => StockSync.Apply(plan, set, StockLog));
                StockLog("품절 연동을 마쳤습니다.");
                Phone("품절 연동: " + string.Join("\n", plan.Select(c => c.Market + " #" + c.Account + " " + c.Code + " " + c.Action)));
            }
            catch (Exception ex) { StockLog("품절 연동 오류: " + ex.Message); }
            finally { stockBusy = false; }
        }

        // ── 휴대폰 앱 (판매도구 안의 작은 서버)
        static string NewKey()
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            var rnd = new System.Security.Cryptography.RNGCryptoServiceProvider(); var b = new byte[8]; rnd.GetBytes(b);
            return new string(b.Select(x => chars[x % chars.Length]).ToArray());
        }

        // 네이버 로그인 상태 (로그인 쿠키 NID_AUT 가 있으면 로그인)
        async Task<bool> NaverLoggedIn()
        {
            try
            {
                if (naverView == null || naverView.CoreWebView2 == null) return false;
                var cookies = await naverView.CoreWebView2.CookieManager.GetCookiesAsync("https://nid.naver.com");
                return cookies.Any(c => c.Name == "NID_AUT" && !string.IsNullOrEmpty(c.Value));
            }
            catch { return false; }
        }
        Button naverLoginBtn;
        void UpdateNaverLoginButton(bool loggedIn)
        {
            if (naverLoginBtn == null) return;
            naverLoginBtn.Text = loggedIn ? "네이버 로그인 ✔" : "네이버 로그인 필요";
            naverLoginBtn.BackColor = loggedIn ? Color.FromArgb(220, 245, 225) : Color.FromArgb(255, 228, 200);
        }
        async Task RefreshNaverLoginButton() { UpdateNaverLoginButton(await NaverLoggedIn()); }

        // 실제 마우스·키 입력 (DevTools Input): 코드로 값만 넣으면 네이버가 사람 입력으로 보지 않음
        Task Cdp(Microsoft.Web.WebView2.Core.CoreWebView2 wv, string m, Dictionary<string, object> p)
        { return wv.CallDevToolsProtocolMethodAsync(m, new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(p)); }
        async Task CdpClick(Microsoft.Web.WebView2.Core.CoreWebView2 wv, double x, double y)
        {
            await Cdp(wv, "Input.dispatchMouseEvent", new Dictionary<string, object> { { "type", "mouseMoved" }, { "x", x }, { "y", y } });
            await Cdp(wv, "Input.dispatchMouseEvent", new Dictionary<string, object> { { "type", "mousePressed" }, { "x", x }, { "y", y }, { "button", "left" }, { "clickCount", 1 } });
            await Task.Delay(60);
            await Cdp(wv, "Input.dispatchMouseEvent", new Dictionary<string, object> { { "type", "mouseReleased" }, { "x", x }, { "y", y }, { "button", "left" }, { "clickCount", 1 } });
        }
        async Task CdpType(Microsoft.Web.WebView2.Core.CoreWebView2 wv, string text)
        {
            foreach (char ch in text)
            {
                string s1 = ch.ToString();
                var down = new Dictionary<string, object> { { "type", "keyDown" }, { "text", s1 }, { "unmodifiedText", s1 }, { "key", s1 } };
                var up = new Dictionary<string, object> { { "type", "keyUp" }, { "key", s1 } };
                if (char.IsDigit(ch)) { down["code"] = up["code"] = "Digit" + s1; down["windowsVirtualKeyCode"] = up["windowsVirtualKeyCode"] = (int)ch; }
                await Cdp(wv, "Input.dispatchKeyEvent", down);
                await Cdp(wv, "Input.dispatchKeyEvent", up);
                await Task.Delay(90);
            }
        }
        async Task CdpEnter(Microsoft.Web.WebView2.Core.CoreWebView2 wv)
        {
            await Cdp(wv, "Input.dispatchKeyEvent", new Dictionary<string, object> { { "type", "keyDown" }, { "key", "Enter" }, { "code", "Enter" }, { "windowsVirtualKeyCode", 13 }, { "text", "\r" } });
            await Cdp(wv, "Input.dispatchKeyEvent", new Dictionary<string, object> { { "type", "keyUp" }, { "key", "Enter" }, { "code", "Enter" }, { "windowsVirtualKeyCode", 13 } });
        }

        static string mobileHtml;
        static string MobileHtml()
        {
            if (mobileHtml != null) return mobileHtml;
            using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("mobile.html"))
            using (var r = new StreamReader(s, System.Text.Encoding.UTF8)) return mobileHtml = r.ReadToEnd().Replace("__PAGE_VER__", AutoUpdater.CurrentVersion);
        }

        Task<MobileResponse> OnMobile(string method, string path, Dictionary<string, string> q, string body)
        {
            if (path == "/" || path == "/index.html") return Task.FromResult(MobileResponse.Text(MobileHtml(), "text/html; charset=utf-8"));
            if (path == "/api/events")
            {
                long after; long.TryParse(q.ContainsKey("after") ? q["after"] : "0", out after);
                int wait; int.TryParse(q.ContainsKey("wait") ? q["wait"] : "0", out wait);
                return AppEvents.Wait(after, wait).ContinueWith(t => MobileResponse.Json(new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(t.Result)));
            }
            if (path == "/app.apk")
            {
                // 휴대폰 앱 설치 파일 (판매도구 폴더의 판매도구_휴대폰앱.apk)
                string f = Path.Combine(Store.Dir, "판매도구_휴대폰앱.apk");
                if (!File.Exists(f)) return Task.FromResult(MobileResponse.Error(404, "앱 파일이 없습니다"));
                return Task.FromResult(new MobileResponse { ContentType = "application/vnd.android.package-archive", Body = File.ReadAllBytes(f) });
            }
            var done = new TaskCompletionSource<MobileResponse>();
            BeginInvoke(new Action(async () =>
            {
                try { done.TrySetResult(await MobileApi(method, path, q, body)); }
                catch (Exception ex) { done.TrySetResult(MobileResponse.Error(500, ex.Message)); }
            }));
            return done.Task;
        }

        async Task<MobileResponse> MobileApi(string method, string path, Dictionary<string, string> q, string body)
        {
            var js = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            Func<object, MobileResponse> J = o => MobileResponse.Json(js.Serialize(o));
            var b = (string.IsNullOrEmpty(body) ? null : js.DeserializeObject(body)) as Dictionary<string, object> ?? new Dictionary<string, object>();
            Func<string, string> arg = k => q.ContainsKey(k) ? q[k] : b.ContainsKey(k) ? Convert.ToString(b[k]) : "";
            Func<string, Job> find = c => jobs.FirstOrDefault(j => j.Code == (c ?? "").Trim());
            switch (path)
            {
                case "/api/shopcount":
                {
                    // 이 PC 판매도구 폴더의 shopcount_in.txt(한 줄에 검색어 하나) → shopcount_out.txt(검색어	상품수), 진행 상황은 shopcount_status.txt
                    if (shopCountBusy) return J(new { ok = false, msg = "이미 읽는 중" });
                    if (jobs.Any(j => j.Status == "진행 중")) return J(new { ok = false, msg = "작업 진행 중" });
                    string inP = Path.Combine(Store.Dir, "shopcount_in.txt"), outP = Path.Combine(Store.Dir, "shopcount_out.txt"), stP = Path.Combine(Store.Dir, "shopcount_status.txt");
                    if (!File.Exists(inP)) return J(new { ok = false, msg = "shopcount_in.txt 없음" });
                    var words = File.ReadAllLines(inP, System.Text.Encoding.UTF8).Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToList();
                    var done = File.Exists(outP) ? new HashSet<string>(File.ReadAllLines(outP, System.Text.Encoding.UTF8).Select(x => x.Split('	')[0])) : new HashSet<string>();
                    var todo = words.Where(w => !done.Contains(w)).ToList();
                    shopCountBusy = true;
                    BeginInvoke(new Action(async () =>
                    {
                        int n = 0;
                        try
                        {
                            foreach (var w in todo)
                            {
                                n++;
                                File.WriteAllText(stP, "읽는 중 " + n + "/" + todo.Count + " " + w, System.Text.Encoding.UTF8);
                                var p = await pipeline.ShopCount(w, m => { try { File.WriteAllText(stP, "읽는 중 " + n + "/" + todo.Count + " " + w + " | " + m, System.Text.Encoding.UTF8); } catch { } });
                                File.AppendAllText(outP, w + "	" + (p == null ? -1 : p.Total) + Environment.NewLine, System.Text.Encoding.UTF8);
                                if (!pipeline.LastShopCached) await Task.Delay(1500);
                            }
                            File.WriteAllText(stP, "끝 " + todo.Count, System.Text.Encoding.UTF8);
                        }
                        catch (Exception ex) { try { File.WriteAllText(stP, "멈춤 " + n + "/" + todo.Count + " " + ex.Message, System.Text.Encoding.UTF8); } catch { } }
                        finally { shopCountBusy = false; }
                    }));
                    return J(new { ok = true, todo = todo.Count });
                }
                case "/api/ver":
                    return J(new { ver = AutoUpdater.CurrentVersion });
                case "/api/status":
                {
                    var rec = OrderSync.LoadRecord();
                    var run = jobs.FirstOrDefault(j => j.Status == "진행 중");
                    List<string> logs; lock (recentLog) logs = recentLog.Skip(Math.Max(0, recentLog.Count - 30)).ToList();
                    return J(new { today = TodayCount(), limit = set.DailyLimit, waiting = jobs.Count(j => j.Status == "대기"), review = jobs.Count(j => j.Status == "검토 대기"),
                        running = run == null ? null : new { code = run.Code, step = run.Step }, paused,
                        captcha = (run != null && (run.Step ?? "").Contains("보안 확인")) || ShopCountCaptcha(), autoOrder = set.AutoOrder, ordered = rec.Done.Count,
                        tracked = rec.Done.Values.Count(d => !string.IsNullOrEmpty(d.Tracking)), pending = rec.Pending.Count, lastShortage = rec.LastShortage, log = logs,
                        schedule = OrderScheduleText, nextOrder = NextOrderSlot() });
                }
                case "/api/drafts":
                    return J(jobs.OrderByDescending(j => j.Status == "진행 중").ThenByDescending(j => j.Status == "검토 대기").ThenByDescending(j => j.Added).Take(60).Select(j => new
                    { code = j.Code, status = j.Status, step = j.Status == "대기" || j.Status == "진행 중" ? j.Step : null, name = j.Name, n1 = j.Names.ContainsKey("n1_1") ? j.Names["n1_1"] : null, price1 = j.Prices[1] }).ToList());
                case "/api/job":
                {
                    var j = find(arg("code")); if (j == null) return MobileResponse.Error(404, "상품이 목록에 없습니다");
                    var accs = string.Join(", ", set.Accounts.Where(a => a.Use).Select(a => "#" + a.Id));
                    return J(new { code = j.Code, status = j.Status, name = j.Name, seed = j.Seed, naverCat = j.NaverCatName, coupangCat = j.CoupangCatName,
                        names = j.Names.Select(kv => new { key = kv.Key, label = Naming.NameLabel(kv.Key), text = kv.Value }).ToList(), prices = Enumerable.Range(1, 6).Select(n => j.Prices[n]).ToList(),
                        tags = j.CoupangTags,
                        tags1 = j.CoupangTags1 != null && j.CoupangTags1.Count > 0 ? j.CoupangTags1 : j.CoupangTags,
                        tags2 = j.CoupangTags2 ?? new List<string>(),
                        tags3 = j.CoupangTags3 ?? new List<string>(),
                        results = j.Results, problems = j.Status == "검토 대기" ? RegisterProblems(j) : new List<string>(),
                        hasImage = File.Exists(Pipeline.ImagePath(j, "rep", 1)), extras = Pipeline.ExtraFiles(j).Count,
                        repCount = Enumerable.Range(1, 6).Count(n => File.Exists(Pipeline.ImagePath(j, "rep", n))),
                        naverCount = Enumerable.Range(1, 2).Count(n => File.Exists(Pipeline.ImagePath(j, "naver", n))),
                        frames = File.Exists(Pipeline.ImagePath(j, "rep", 1)) ? set.Accounts.Where(a => a.Use).Select(a => new { id = a.Id, style = FrameImages.StyleFor(a), naver = FrameImages.NaverCounts(a), coupang = FrameImages.CoupangCounts(j, a) }).ToList<object>() : new List<object>(),
                        imgVer = new[] { "rep", "naver", "extra" }.Select(k => Pipeline.ImagePath(j, k, 1)).Where(File.Exists).Select(f => File.GetLastWriteTime(f).Ticks).DefaultIfEmpty(0).Max(), registerNote = accs + " (" + (set.NaverSell ? "네이버 판매중" : "네이버 판매중지 보관") + " · " + (set.CoupangApprove ? "쿠팡 승인요청" : "쿠팡 임시저장") + "으로)" });
                }
                case "/api/image":
                {
                    var j = find(arg("code")); int n; int.TryParse(arg("n"), out n);
                    // kind=extra → 추가이미지 (등록에 쓰는 extra_1~4), 없으면 대표이미지
                    string kind = arg("kind") == "extra" ? "extra" : arg("kind") == "naver" ? "naver" : "rep";   // naver → 네이버 스토어용(상표 그대로)
                    string f = j == null ? null : Pipeline.ImagePath(j, kind, Math.Max(1, n));
                    // kind=f1 / c1 → #1 계정 네이버 / 쿠팡 대표이미지 (대표이미지 틀 적용, 없으면 만듦)
                    var fk = Regex.Match(arg("kind") ?? "", @"^([fc])([123])$");
                    if (j != null && fk.Success)
                    {
                        var plan = set.Accounts.FirstOrDefault(a => a.Id == fk.Groups[2].Value);
                        if (plan != null) f = fk.Groups[1].Value == "f" ? FrameImages.For(j, plan, Math.Max(1, n)) : FrameImages.ForCoupang(j, plan, Math.Max(1, n));
                    }
                    if (f == null || !File.Exists(f)) return MobileResponse.Error(404, "이미지 없음");
                    return new MobileResponse { ContentType = f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg", Body = File.ReadAllBytes(f) };
                }
                // ── 네이버 보안 확인을 휴대폰에서 직접 풀기: 작업 화면 캡처를 보여 주고, 사용자가 넣은 답을 작업 화면에 입력 ──
                case "/api/captcha":
                {
                    if (naverView == null || naverView.CoreWebView2 == null) return MobileResponse.Error(404, "작업 화면이 아직 없습니다");
                    // 1순위: 문제 그림(영수증) 자체를 꺼냄 — 작업 화면이 작아 그림이 잘려도 온전하게 보임
                    try
                    {
                        string pic = await naverView.CoreWebView2.ExecuteScriptAsync("(() => { const els = [...document.querySelectorAll('img, canvas')].filter(e => { const r = e.getBoundingClientRect(); return r.width >= 120 && r.height >= 80; });" +
                            " if (!els.length) return ''; els.sort((a, b) => { const ra = a.getBoundingClientRect(), rb = b.getBoundingClientRect(); return rb.width * rb.height - ra.width * ra.height; });" +
                            " const e = els[0]; e.scrollIntoView({ block: 'center' });" +
                            " try { if (e.tagName === 'CANVAS') return e.toDataURL('image/png'); if (e.src && e.src.indexOf('data:image') === 0) return e.src;" +
                            "   const c = document.createElement('canvas'); c.width = e.naturalWidth; c.height = e.naturalHeight; c.getContext('2d').drawImage(e, 0, 0); return c.toDataURL('image/png'); } catch (x) { return ''; } })()");
                            pic = js.Deserialize<string>(pic) ?? "";
                        var m = Regex.Match(pic, @"^data:image/(\w+);base64,(.+)$");
                        if (m.Success && m.Groups[2].Value.Length > 2000)
                            return new MobileResponse { ContentType = "image/" + m.Groups[1].Value, Body = Convert.FromBase64String(m.Groups[2].Value) };
                    }
                    catch { }
                    // 2순위: 그림을 가운데로 내린 뒤 작업 화면을 캡처
                    await Task.Delay(300);
                    using (var ms = new MemoryStream())
                    {
                        await naverView.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, ms);
                        return new MobileResponse { ContentType = "image/png", Body = ms.ToArray() };
                    }
                }
                case "/api/captcha_info":
                {
                    if (naverView == null || naverView.CoreWebView2 == null) return J(new { captcha = false, text = "" });
                    string r = await naverView.CoreWebView2.ExecuteScriptAsync("(() => { const t = document.body ? document.body.innerText : ''; return { captcha: t.slice(0, 600).indexOf('보안 확인') >= 0, text: t.replace(/\\n{2,}/g, '\\n').slice(0, 400) }; })()");
                    return MobileResponse.Json(r);
                }
                case "/api/captcha_answer":
                {
                    if (naverView == null || naverView.CoreWebView2 == null) return MobileResponse.Error(404, "작업 화면이 아직 없습니다");
                    string ans = (arg("answer") ?? "").Trim();
                    if (ans.Length == 0) return MobileResponse.Error(400, "답을 넣어 주세요");
                    var wv = naverView.CoreWebView2;
                    // 1) 답 칸·확인 버튼 위치 찾기 (칸은 비워 둠). 네이버는 코드로 넣은 값은 사람이 친 것으로 안 봐서,
                    //    실제 클릭·키 입력(DevTools Input)으로 보냄
                    string q0 = await wv.ExecuteScriptAsync("(() => { const vis = e => !!(e.offsetWidth || e.offsetHeight || e.getClientRects().length);" +
                        " const inp = [...document.querySelectorAll('input')].filter(i => vis(i) && /^(text|tel|number|search|)$/i.test(i.getAttribute('type') || ''));" +
                        " if (!inp.length) return { ok: false };" +
                        " const i = inp[0]; i.scrollIntoView({ block: 'center' }); i.focus(); i.select && i.select();" +
                        " Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(i, ''); i.dispatchEvent(new Event('input', { bubbles: true }));" +
                        " const ri = i.getBoundingClientRect();" +
                        " const b = [...document.querySelectorAll('button, input[type=submit], input[type=button], a, [role=button]')].filter(vis).find(x => /^(확인|제출|입력)$/.test((x.innerText || x.value || '').trim()));" +
                        " const rb = b ? b.getBoundingClientRect() : null;" +
                        " return { ok: true, ix: ri.left + ri.width / 2, iy: ri.top + ri.height / 2, bx: rb ? rb.left + rb.width / 2 : -1, by: rb ? rb.top + rb.height / 2 : -1 }; })()");
                    var p0 = js.DeserializeObject(q0) as Dictionary<string, object>;
                    if (p0 == null || !Convert.ToBoolean(p0["ok"])) return J(new { ok = false, passed = false, message = "작업 화면에 답 넣는 칸이 없습니다 (이미 풀렸을 수 있음)" });
                    Func<string, Dictionary<string, object>, Task> cdp = (m, prm) => wv.CallDevToolsProtocolMethodAsync(m, js.Serialize(prm));
                    Func<double, double, Task> click = async (x, y) =>
                    {
                        await cdp("Input.dispatchMouseEvent", new Dictionary<string, object> { { "type", "mouseMoved" }, { "x", x }, { "y", y } });
                        await cdp("Input.dispatchMouseEvent", new Dictionary<string, object> { { "type", "mousePressed" }, { "x", x }, { "y", y }, { "button", "left" }, { "clickCount", 1 } });
                        await Task.Delay(60);
                        await cdp("Input.dispatchMouseEvent", new Dictionary<string, object> { { "type", "mouseReleased" }, { "x", x }, { "y", y }, { "button", "left" }, { "clickCount", 1 } });
                    };
                    await click(Convert.ToDouble(p0["ix"]), Convert.ToDouble(p0["iy"]));
                    await Task.Delay(150);
                    // 2) 한 글자씩 실제 키 입력
                    foreach (char ch in ans)
                    {
                        string s1 = ch.ToString();
                        var down = new Dictionary<string, object> { { "type", "keyDown" }, { "text", s1 }, { "unmodifiedText", s1 }, { "key", s1 } };
                        if (char.IsDigit(ch)) { down["code"] = "Digit" + s1; down["windowsVirtualKeyCode"] = (int)ch; }
                        await cdp("Input.dispatchKeyEvent", down);
                        var up = new Dictionary<string, object> { { "type", "keyUp" }, { "key", s1 } };
                        if (char.IsDigit(ch)) { up["code"] = "Digit" + s1; up["windowsVirtualKeyCode"] = (int)ch; }
                        await cdp("Input.dispatchKeyEvent", up);
                        await Task.Delay(90);
                    }
                    await Task.Delay(300);
                    // 3) 확인 버튼 실제 클릭 (없으면 Enter)
                    double bx = Convert.ToDouble(p0["bx"]), by = Convert.ToDouble(p0["by"]);
                    if (bx >= 0) await click(bx, by);
                    else
                    {
                        await cdp("Input.dispatchKeyEvent", new Dictionary<string, object> { { "type", "keyDown" }, { "key", "Enter" }, { "code", "Enter" }, { "windowsVirtualKeyCode", 13 }, { "text", "\r" } });
                        await cdp("Input.dispatchKeyEvent", new Dictionary<string, object> { { "type", "keyUp" }, { "key", "Enter" }, { "code", "Enter" }, { "windowsVirtualKeyCode", 13 } });
                    }
                    // 4) 풀렸는지 확인 (보안 확인 화면이 사라졌는지)
                    bool still = true; string q1 = "";
                    for (int t = 0; t < 8 && still; t++)
                    {
                        await Task.Delay(700);
                        var c = js.DeserializeObject(await wv.ExecuteScriptAsync("(() => { const t = document.body ? document.body.innerText : ''; return { c: t.slice(0, 600).indexOf('보안 확인') >= 0, q: (t.split('\\n').find(x => /\\?|입니까/.test(x)) || '').trim() }; })()")) as Dictionary<string, object>;
                        still = c == null || Convert.ToBoolean(c["c"]);
                        q1 = c == null ? "" : Convert.ToString(c["q"]);
                    }
                    return J(new { ok = true, passed = !still, message = still ? "아직 보안 확인 화면입니다 (답이 틀렸거나 새 문제가 나왔을 수 있어요). 새 문제를 확인하세요." : "통과했습니다. 이어서 진행합니다.", question = q1 });
                }
                case "/api/captcha_refresh":
                {
                    if (naverView == null || naverView.CoreWebView2 == null) return MobileResponse.Error(404, "작업 화면이 아직 없습니다");
                    // 문제가 안 보이면 다른 문제로 (새로고침·다른 문제 버튼), 없으면 화면 다시 열기
                    string r = await naverView.CoreWebView2.ExecuteScriptAsync("(() => { const vis = e => !!(e.offsetWidth || e.offsetHeight || e.getClientRects().length);" +
                        " const b = [...document.querySelectorAll('button, a, [role=button]')].filter(vis).find(x => /새로고침|다른 문제|새로운 문제|refresh/i.test((x.innerText || x.getAttribute('aria-label') || x.title || '').trim()));" +
                        " if (b) { b.click(); return { ok: true, message: '다른 문제로 바꿨습니다' }; } location.reload(); return { ok: true, message: '화면을 다시 열었습니다' }; })()");
                    return MobileResponse.Json(r);
                }
                // ── 네이버 로그인 (휴대폰에서): 네이버 앱의 '일회용 로그인 번호'를 받아 작업 화면에 입력. 비밀번호는 다루지 않음 ──
                case "/api/naver_login":
                    return J(new { loggedIn = await NaverLoggedIn(), holding = SmallKeyword.PriceCompare.LoginHold });
                case "/api/naver_login_start":
                {
                    if (naverView == null || naverView.CoreWebView2 == null) return MobileResponse.Error(404, "작업 화면이 아직 없습니다");
                    if (await NaverLoggedIn()) { UpdateNaverLoginButton(true); return J(new { ok = true, loggedIn = true, message = "이미 네이버에 로그인돼 있습니다" }); }
                    SmallKeyword.PriceCompare.LoginHold = true;   // 초안 만들기는 네이버 조회 직전에 잠시 기다림
                    await Task.Delay(1500);
                    naverView.CoreWebView2.Navigate("https://nid.naver.com/nidlogin.login?mode=number&url=" + Uri.EscapeDataString("https://shopping.naver.com/"));
                    await Task.Delay(2500);
                    // 아이디·비밀번호 탭으로 열렸으면 '일회용 번호' 탭으로 바꿈
                    try
                    {
                        await naverView.CoreWebView2.ExecuteScriptAsync("(() => { const vis = e => !!(e.offsetWidth || e.offsetHeight || e.getClientRects().length);" +
                            " const t = [...document.querySelectorAll('a, button, li, span, [role=tab]')].filter(vis).find(x => /^일회용\\s*번호$/.test((x.innerText || '').trim())); if (t) t.click(); })()");
                        await Task.Delay(800);
                    }
                    catch { }
                    return J(new { ok = true, loggedIn = false, message = "작업 화면에 네이버 일회용 번호 로그인 화면을 열었습니다" });
                }
                case "/api/naver_screen":
                {
                    if (naverView == null || naverView.CoreWebView2 == null) return MobileResponse.Error(404, "작업 화면이 아직 없습니다");
                    using (var ms = new MemoryStream())
                    {
                        await naverView.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, ms);
                        return new MobileResponse { ContentType = "image/png", Body = ms.ToArray() };
                    }
                }
                case "/api/naver_login_number":
                {
                    if (naverView == null || naverView.CoreWebView2 == null) return MobileResponse.Error(404, "작업 화면이 아직 없습니다");
                    string num = Regex.Replace(arg("number") ?? "", @"\D", "");
                    if (num.Length < 6) return MobileResponse.Error(400, "네이버 앱의 일회용 로그인 번호(숫자)를 넣어 주세요");
                    if (!SmallKeyword.PriceCompare.LoginHold || !(naverView.Source != null && naverView.Source.Host.Contains("nid.naver.com")))
                        return MobileResponse.Error(400, "먼저 [로그인 시작]을 눌러 주세요");
                    var wv = naverView.CoreWebView2;
                    var p0 = js.DeserializeObject(await wv.ExecuteScriptAsync("(() => { const vis = e => !!(e.offsetWidth || e.offsetHeight || e.getClientRects().length);" +
                        " const inp = [...document.querySelectorAll('input')].filter(i => vis(i) && /^(text|tel|number|password|)$/i.test(i.getAttribute('type') || ''));" +
                        " if (!inp.length) return { ok: false };" +
                        " const i = inp[0]; i.scrollIntoView({ block: 'center' }); i.focus(); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(i, ''); i.dispatchEvent(new Event('input', { bubbles: true }));" +
                        " const ri = i.getBoundingClientRect();" +
                        " const b = [...document.querySelectorAll('button, input[type=submit], a, [role=button]')].filter(vis).find(x => /^로그인$/.test((x.innerText || x.value || '').trim()));" +
                        " const rb = b ? b.getBoundingClientRect() : null;" +
                        " return { ok: true, ix: ri.left + ri.width / 2, iy: ri.top + ri.height / 2, bx: rb ? rb.left + rb.width / 2 : -1, by: rb ? rb.top + rb.height / 2 : -1 }; })()")) as Dictionary<string, object>;
                    if (p0 == null || !Convert.ToBoolean(p0["ok"])) return J(new { ok = false, loggedIn = false, message = "작업 화면에 번호 넣는 칸이 없습니다. [로그인 시작]을 다시 눌러 주세요" });
                    await CdpClick(wv, Convert.ToDouble(p0["ix"]), Convert.ToDouble(p0["iy"]));
                    await Task.Delay(150);
                    await CdpType(wv, num);
                    await Task.Delay(300);
                    double bx = Convert.ToDouble(p0["bx"]), by = Convert.ToDouble(p0["by"]);
                    if (bx >= 0) await CdpClick(wv, bx, by); else await CdpEnter(wv);
                    bool ok = false;
                    for (int t = 0; t < 12 && !ok; t++) { await Task.Delay(800); ok = await NaverLoggedIn(); }
                    if (ok)
                    {
                        SmallKeyword.PriceCompare.LoginHold = false;
                        UpdateNaverLoginButton(true);
                        wv.Navigate("https://shopping.naver.com/");
                        return J(new { ok = true, loggedIn = true, message = "네이버에 로그인했습니다. 초안 만들기를 이어서 합니다." });
                    }
                    return J(new { ok = true, loggedIn = false, message = "아직 로그인되지 않았습니다. 번호가 만료됐거나 틀렸을 수 있어요. 화면을 확인하고 새 번호로 다시 해 주세요." });
                }
                case "/api/naver_login_cancel":
                {
                    SmallKeyword.PriceCompare.LoginHold = false;
                    if (naverView != null && naverView.CoreWebView2 != null && naverView.Source != null && naverView.Source.Host.Contains("nid.naver.com"))
                        naverView.CoreWebView2.Navigate("https://shopping.naver.com/");
                    return J(new { ok = true, message = "로그인을 그만두고 초안 만들기를 이어서 합니다" });
                }
                case "/api/add":
                    codesBox.Text = arg("codes"); AddCodes();
                    return J(new { message = statusLabel.Text });
                case "/api/register":
                {
                    var j = find(arg("code")); if (j == null) return MobileResponse.Error(404, "상품이 목록에 없습니다");
                    bool failedOnly = (arg("failedOnly") ?? "").ToLowerInvariant() == "true";
                    string market = (arg("market") ?? "").ToLowerInvariant();
                    string only = market == "naver" || market == "coupang" ? market : null;
                    var errs = RegisterProblems(j, only != null);
                    if (errs.Count > 0 && !failedOnly) return MobileResponse.Error(400, string.Join(" / ", errs));
                    await RegisterCore(j, failedOnly, only);
                    return J(new { message = "[" + j.Code + "] " + j.Status, results = j.Results });
                }
                case "/api/registerall":
                {
                    string market = (arg("market") ?? "").ToLowerInvariant();
                    return J(new { message = await RegisterAllReview(false, market == "naver" || market == "coupang" ? market : null) });
                }
                case "/api/reregisterdone":
                    return J(new { message = await ReRegisterAllDone(false) });
                case "/api/save_names":
                {
                    var j = find(arg("code")); if (j == null) return MobileResponse.Error(404, "상품이 목록에 없습니다");
                    foreach (var key in NameKeys)
                    {
                        var val = arg("name_" + key);
                        if (!string.IsNullOrEmpty(val)) j.Names[key] = Regex.Replace(val.Trim(), @"\s+", " ");
                    }
                    Store.SaveJob(j);
                    RefreshList();
                    if (current == j) ShowJob(j);
                    return J(new { message = "상품명을 저장했습니다." });
                }
                case "/api/order":
                    await OrderRun(false);
                    { var r = OrderSync.LoadRecord(); return J(new { message = "주문 확인을 마쳤습니다 (발주 " + r.Done.Count + "건 · 확인 필요 " + r.Pending.Count + "건)" }); }
                case "/api/track":
                    await TrackRun(); return J(new { message = "송장 확인을 마쳤습니다" });
                case "/api/stockplan":
                {
                    var plan = await Task.Run(() => StockSync.Plan(set, m => { }));
                    return J(plan.Select(c => new { market = c.Market, account = c.Account, code = c.Code, action = c.Action, name = c.Name }).ToList());
                }
                case "/api/stockapply":
                    await StockRun(true); return J(new { message = "품절 연동을 반영했습니다" });
                case "/api/dailycheck":
                    return J(new { message = await DailyCheck() });
                case "/api/autoorder":
                    set.AutoOrder = arg("on").ToLowerInvariant() == "true"; Store.Save(Store.SettingsPath, set);
                    StockLog(set.AutoOrder ? "자동 발주를 켰습니다 (휴대폰)." : "자동 발주를 껐습니다 (휴대폰).");
                    return J(new { message = "자동 발주 " + (set.AutoOrder ? "켜짐" : "꺼짐") });
                case "/api/orders":
                {
                    var rec = OrderSync.LoadRecord();
                    return J(new { done = rec.Done.Values.OrderByDescending(d => d.OrderedAt).Take(60).Select(d => new { market = d.Market, account = d.Account, code = d.Code, qty = d.Qty, orderedAt = d.OrderedAt, tracking = d.Tracking, courier = d.Courier }).ToList(),
                                   pending = rec.Pending.Keys.ToList(), lastShortage = rec.LastShortage });
                }
                case "/api/sales":
                {
                    var probs = new List<string>();
                    var rows = await Task.Run(() => SalesStats.Load(set, 30, m => { }, probs));
                    return J(new { count = rows.Sum(r => r.Count), amount = rows.Sum(r => r.Amount), rows = rows.Take(50).Select(r => new { market = r.Market, code = r.Code, name = r.Name, count = r.Count, amount = r.Amount }).ToList(), problems = probs });
                }
                case "/api/remake":
                {
                    // 초안 다시 만들기 (휴대폰·원격용). 진행 중이거나 이미 등록한 상품은 건너뜀
                    var done = new List<string>(); var skip = new List<string>();
                    foreach (var c in Regex.Split(arg("codes") ?? "", @"[\s,]+").Where(x => x.Length > 0).Distinct())
                    {
                        var j = find(c);
                        if (j == null || j.Status == "진행 중" || !string.IsNullOrEmpty(j.Registered)) { skip.Add(c); continue; }
                        ResetJob(j); done.Add(c);
                    }
                    if (done.Count > 0) Pump();
                    return J(new { message = "다시 만들기: " + (done.Count > 0 ? string.Join(",", done) : "없음") + (skip.Count > 0 ? " (건너뜀: " + string.Join(",", skip) + ")" : "") });
                }
                case "/api/fixrejected":
                    return J(new { message = await FixRejectedCoupang(false) });
                case "/api/continue":
                    if (paused) { Unpause(); Pump(); return J(new { message = "다시 시작했습니다" }); }
                    return J(new { message = "멈춘 작업이 없습니다" });
            }
            return MobileResponse.Error(404, "없는 기능");
        }

        // 등록 전 확인 (검토 화면과 같은 기준)
        // again: 등록 완료 상품 다시 등록 (이미 등록했음은 문제로 보지 않음)
        List<string> RegisterProblems(Job job, bool again = false)
        {
            var errors = new List<string>();
            if (job.Status == "대기" || job.Status == "진행 중") errors.Add("아직 만드는 중입니다");
            if (job.Status == "등록 완료" && !again) errors.Add("이미 등록했습니다");
            foreach (var kv in job.Names)
            {
                if (kv.Value.Length == 0) errors.Add(Naming.NameLabel(kv.Key) + " 상품명이 비었습니다");
                if (kv.Value.Length > Naming.MaxLen(kv.Key)) errors.Add(Naming.NameLabel(kv.Key) + " 상품명이 " + Naming.MaxLen(kv.Key) + "자를 넘습니다");
            }
            if (job.Names.Count == 0) errors.Add("상품명이 없습니다");
            for (int n = 1; n <= 6; n++) if (job.Floor > 0 && job.Prices[n] < job.Floor * n) errors.Add(n + "개 가격이 하한선(" + Won(job.Floor * n) + ")보다 낮습니다");
            if (job.NeedPrice || job.Prices[1] <= 0) errors.Add("도매가·가격이 없습니다 (msgood 로그인 후 가격 다시 계산)");
            if (!File.Exists(Pipeline.ImagePath(job, "rep", 1))) errors.Add("대표이미지가 없습니다");
            return errors;
        }

        // 검토 대기 상품을 목록 위에서부터 한꺼번에 등록 (등록 못 할 상품은 건너뛰고 이유를 알려 줌)
        bool registerAllBusy;
        // only: null = 네이버·쿠팡 모두, "naver" = 네이버만, "coupang" = 쿠팡만
        //   네이버만: 검토 대기 + "쿠팡만 등록"·"일부 실패" 상품 / 쿠팡만: 검토 대기 + "네이버만 등록"·"일부 실패" 상품 (쿠팡등록금지 상품은 뺌)
        async Task<string> RegisterAllReview(bool ask, string only = null)
        {
            if (registerAllBusy || reRegisterBusy) { Status("전체 등록이 이미 진행 중입니다."); return "이미 진행 중입니다"; }
            string title = only == "naver" ? "검토대기 전체 네이버만 등록" : only == "coupang" ? "검토대기 전체 쿠팡만 등록" : "검토 대기 전체 등록";
            string other = only == "naver" ? "쿠팡만 등록" : only == "coupang" ? "네이버만 등록" : null;
            // 한 마켓 등록은 '일부 실패' 상품도 함께 (이미 올라간 것은 건너뛰고 빠진 마켓만 올림)
            Func<Job, bool> target = j => j.Status == "검토 대기" || (other != null && (j.Status == other || j.Status == "일부 실패"));
            var order = list.Items.Cast<ListViewItem>().Select(it => (Job)it.Tag).ToList();
            var review = jobs.Where(target).Where(j => only != "coupang" || (!j.CoupangBanned && !j.NaverOnly)).OrderBy(j => { int k = order.IndexOf(j); return k < 0 ? int.MaxValue : k; }).ToList();
            int banned = only == "coupang" ? jobs.Count(j => target(j) && j.CoupangBanned) : 0;
            var ready = review.Where(j => RegisterProblems(j, only != null).Count == 0).ToList();
            var skip = review.Where(j => RegisterProblems(j, only != null).Count > 0).Select(j => "[" + j.Code + "] " + string.Join(", ", RegisterProblems(j, only != null))).ToList();
            if (review.Count == 0) { string none = "등록할 상품이 없습니다" + (banned > 0 ? " (쿠팡등록금지 " + banned + "개 제외)" : ""); if (ask) MessageBox.Show(this, none, Text); return none; }
            string NL = Environment.NewLine;
            if (ask)
            {
                var accs = set.Accounts.Where(a => a.Use).Select(a => "#" + a.Id).ToList();
                string where = only == "naver" ? " 계정의 네이버(스마트스토어)에만" : only == "coupang" ? " 계정의 쿠팡에만" : " 계정에";
                string msg = "[" + title + "]" + NL + "대상 " + review.Count + "개 중 " + ready.Count + "개를 " + string.Join(", ", accs) + where + " 위에서부터 차례로 등록합니다." + NL +
                    (only != null ? "다른 마켓은 건드리지 않고, 이미 올라가 있는 상품은 건너뜁니다." + NL : "") +
                    (only == "coupang" ? "" : (set.NaverSell ? "네이버는 판매중으로 올라갑니다." : "네이버는 등록 후 판매중지로 보관합니다.") + NL) +
                    (only == "naver" ? "" : (set.CoupangApprove ? "쿠팡은 승인요청까지 합니다." : "쿠팡은 임시저장만 합니다.")) +
                    (banned > 0 ? NL + "쿠팡등록금지 상품 " + banned + "개는 뺐습니다." : "") +
                    (skip.Count > 0 ? NL + NL + "등록 못 해서 건너뛸 상품 " + skip.Count + "개:" + NL + string.Join(NL, skip.Take(15)) + (skip.Count > 15 ? NL + "…" : "") : "");
                if (ready.Count == 0) { MessageBox.Show(this, msg, Text); return "등록할 수 있는 상품이 없습니다"; }
                if (MessageBox.Show(this, msg + NL + NL + "진행할까요?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return "취소했습니다";
            }
            if (ready.Count == 0) return "등록할 수 있는 상품이 없습니다 (건너뜀 " + skip.Count + "개)";
            registerAllBusy = true;
            int done = 0, part = 0, fail = 0, n = 0;
            try
            {
                foreach (var j in ready)
                {
                    n++;
                    if (!target(j)) continue;
                    Status(title + " " + n + "/" + ready.Count + " · [" + j.Code + "] " + j.Name);
                    await RegisterCore(j, false, only);
                    if (j.Status == "등록 완료" || j.Status == "네이버만 등록" || j.Status == "쿠팡만 등록") done++; else if (j.Status == "일부 실패") part++; else fail++;
                }
            }
            finally { registerAllBusy = false; }
            string sum = title + " 끝: 완료 " + done + "개" + (part > 0 ? " · 일부 실패 " + part + "개" : "") + (fail > 0 ? " · 실패 " + fail + "개" : "") + (skip.Count > 0 ? " · 건너뜀 " + skip.Count + "개" : "");
            Status(sum); Phone(sum);
            if (ask) MessageBox.Show(this, sum + (skip.Count > 0 ? NL + NL + "건너뛴 상품:" + NL + string.Join(NL, skip.Take(15)) : "") + (part + fail > 0 ? NL + NL + "실패한 상품은 목록에서 골라 [실패한 계정만 재시도]를 누르세요." : ""), Text);
            return sum;
        }

        // 등록 완료 상품 전체 다시 등록: 상품마다 전에 올린 스토어·쿠팡 상품이 아직 있으면 건너뛰고, 지운 것만 다시 올림
        bool reRegisterBusy;
        async Task<string> ReRegisterAllDone(bool ask)
        {
            if (reRegisterBusy || registerAllBusy) { Status("전체 등록이 이미 진행 중입니다."); return "이미 진행 중입니다"; }
            string NL = Environment.NewLine;
            var order = list.Items.Cast<ListViewItem>().Select(it => (Job)it.Tag).ToList();
            var done = jobs.Where(j => j.Status == "등록 완료").OrderBy(j => { int k = order.IndexOf(j); return k < 0 ? int.MaxValue : k; }).ToList();
            if (done.Count == 0) { if (ask) MessageBox.Show(this, "등록 완료 상품이 없습니다.", Text); return "등록 완료 상품이 없습니다"; }
            var ready = done.Where(j => RegisterProblems(j, true).Count == 0).ToList();
            var skip = done.Where(j => RegisterProblems(j, true).Count > 0).Select(j => "[" + j.Code + "] " + string.Join(", ", RegisterProblems(j, true))).ToList();
            if (ask)
            {
                var accs = set.Accounts.Where(a => a.Use).Select(a => "#" + a.Id).ToList();
                string msg = "등록 완료 " + done.Count + "개 중 " + ready.Count + "개를 " + string.Join(", ", accs) + " 계정에 다시 등록합니다." + NL + NL +
                    "· 상품마다 전에 올린 스토어·쿠팡 상품이 아직 있는지 먼저 확인합니다." + NL +
                    "  아직 있으면(쿠팡 검토중 포함) 건너뛰고, 지운 것만 다시 올립니다." + NL +
                    "· 엠굿 '쿠팡 등록 금지'·묶음 용량·대표 사진도 다시 확인합니다." + NL +
                    (set.NaverSell ? "· 네이버는 판매중으로 올라갑니다." : "· 네이버는 등록 후 판매중지로 보관합니다.") + NL +
                    (set.CoupangApprove ? "· 쿠팡은 승인요청까지 합니다." : "· 쿠팡은 임시저장만 합니다.") +
                    (skip.Count > 0 ? NL + NL + "등록 못 해서 건너뛸 상품 " + skip.Count + "개:" + NL + string.Join(NL, skip.Take(15)) + (skip.Count > 15 ? NL + "…" : "") : "");
                if (ready.Count == 0) { MessageBox.Show(this, msg, Text); return "다시 등록할 수 있는 상품이 없습니다"; }
                if (MessageBox.Show(this, msg + NL + NL + "진행할까요?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return "취소했습니다";
            }
            if (ready.Count == 0) return "다시 등록할 수 있는 상품이 없습니다 (건너뜀 " + skip.Count + "개)";
            reRegisterBusy = true;
            int again = 0, kept = 0, part = 0, fail = 0, n = 0;
            try
            {
                foreach (var j in ready)
                {
                    n++;
                    if (j.Status != "등록 완료") continue;
                    Status("등록 완료 전체 다시 등록 " + n + "/" + ready.Count + " · [" + j.Code + "] " + j.Name);
                    await RegisterCore(j);
                    bool newOne = j.Results.Any(r => r.StartsWith("✔") && !r.Contains("이미 올라가 있어 건너뜀"));
                    if (j.Status == "등록 완료") { if (newOne) again++; else kept++; }
                    else if (j.Status == "일부 실패") part++; else fail++;
                }
            }
            finally { reRegisterBusy = false; }
            string sum = "등록 완료 전체 다시 등록 끝: 다시 올림 " + again + "개 · 아직 올라가 있어 건너뜀 " + kept + "개" + (part > 0 ? " · 일부 실패 " + part + "개" : "") + (fail > 0 ? " · 실패 " + fail + "개" : "") + (skip.Count > 0 ? " · 등록 못 함 " + skip.Count + "개" : "");
            Status(sum); Phone(sum);
            if (ask) MessageBox.Show(this, sum + (part + fail > 0 ? NL + NL + "실패한 상품은 [작업 중] 목록에 있습니다. 골라서 결과를 확인하세요." : ""), Text);
            return sum;
        }

        // 쿠팡 승인반려 상품: 상세 이미지 주소(msgood cafe24)를 쿠팡이 못 받아 반려된 것을 네이버 이미지 주소로 바꿔 다시 저장
        bool fixRejectedBusy;
        async Task<string> FixRejectedCoupang(bool ask)
        {
            if (fixRejectedBusy) return "이미 고치는 중입니다";
            string NL = Environment.NewLine;
            var targets = jobs.Where(j => j.Registered_Ids != null && j.Registered_Ids.Keys.Any(k => k.StartsWith("c"))).ToList();
            if (targets.Count == 0) return "쿠팡에 올린 상품이 없습니다";
            if (ask && MessageBox.Show(this, "쿠팡에 올린 상품 " + targets.Count + "개 중 승인반려된 것을 찾아, 상세 이미지 주소를 네이버 이미지 주소로 바꿔 다시 저장합니다." + NL +
                    (set.CoupangApprove ? "다시 저장한 뒤 승인요청까지 합니다." : "다시 저장만 합니다 (윙에서 승인요청 필요).") + NL + NL + "진행할까요?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return "취소했습니다";
            fixRejectedBusy = true;
            int fixedN = 0, other = 0, fail = 0, n = 0;
            var lines = new List<string>();
            try
            {
                await Task.Run(() =>
                {
                    foreach (var j in targets)
                    {
                        n++;
                        foreach (var kv in j.Registered_Ids.Where(k => k.Key.StartsWith("c")).ToList())
                        {
                            var m = System.Text.RegularExpressions.Regex.Match(kv.Value ?? "", @"\d{6,}");
                            if (!m.Success) continue;
                            string acc = kv.Key.Substring(1);
                            Status("쿠팡 반려 확인 " + n + "/" + targets.Count + " · [" + j.Code + "] #" + acc);
                            try
                            {
                                var reg = Accounts.Registrar(acc, set, false);
                                if (reg == null) continue;
                                string r = reg.FixRejectedCoupang(m.Value, set.CoupangApprove, x => Status("[" + j.Code + "] " + x), j.DetailHtml);
                                if (r == null) continue;
                                if (r.StartsWith("이미지 주소")) fixedN++; else other++;
                                lines.Add("[" + j.Code + "] #" + acc + " " + r);
                                j.Results.Add("– #" + acc + " 쿠팡 승인반려: " + r);
                                Store.SaveJob(j);
                            }
                            catch (Exception ex) { fail++; lines.Add("[" + j.Code + "] #" + acc + " 실패: " + Accounts.Mask(acc, ex.Message)); }
                        }
                    }
                });
            }
            finally { fixRejectedBusy = false; }
            string sum = "쿠팡 반려 고치기 끝: 고침 " + fixedN + "개" + (other > 0 ? " · 다른 사유 " + other + "개" : "") + (fail > 0 ? " · 실패 " + fail + "개" : "");
            Status(sum); Phone(sum);
            if (ask) MessageBox.Show(this, sum + (lines.Count > 0 ? NL + NL + string.Join(NL, lines.Take(25)) : NL + NL + "승인반려된 상품이 없습니다."), Text);
            return sum + (lines.Count > 0 ? " / " + string.Join(" / ", lines.Take(25)) : "");
        }

        async Task RegisterCore(Job job, bool failedOnly = false, string only = null)
        {
            if (Accounts.IsBusy(job.Code)) { Status("[" + job.Code + "] 은 지금 등록하는 중이라 건너뜀"); return; }
            if (current == job) ReadBack(job);
            if (only == null) { if (!failedOnly) job.Results.Clear(); else job.Results.RemoveAll(r => r.StartsWith("✖")); }
            try
            {
                await Task.Run(() => Accounts.Register(job, set, m => Status("[" + job.Code + "] " + m), failedOnly, only));
                bool ok = job.Results.Any(r => r.StartsWith("✔"));
                if (ok)
                {
                    Accounts.Learn(job, learned);
                    Store.Save(Store.LearnPath, learned);
                    job.Status = StatusAfterRegister(job, only);
                    job.Registered = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                }
            }
            catch (Exception ex) { job.Results.Add("✖ " + ex.Message); }
            finally { Store.SaveJob(job); RefreshList(); if (current == job) ShowJob(job); }
        }

        // ── 자동 발주
        // 돌려주는 값: false = 스토어를 못 읽었거나 msgood 문제라 잠시 뒤 다시 해 볼 것
        async Task<bool> OrderRun(bool auto)
        {
            if (orderBusy) return false;
            orderBusy = true;
            bool retry = false;
            try
            {
                var problems = new List<string>(); var held = new List<StoreOrder>();
                StockLog("스토어 결제완료 주문 확인 중...");
                var orders = await Task.Run(() => OrderSync.FetchNew(set, StockLog, problems, held));
                if (problems.Count > 0) retry = true;
                var good = orders.Where(o => o.Problem == null).Take(100).ToList();
                { var rc = OrderSync.LoadRecord(); rc.LastCheck = DateTime.Now.ToString("MM-dd HH:mm") + (auto ? " 자동" : " 수동") + " · 새 주문 " + good.Count + "건" + (problems.Count > 0 ? " · 문제 " + problems.Count + "건" : "") + (held.Count > 0 ? " · 확인 필요 " + held.Count + "건" : ""); OrderSync.SaveRecord(rc); }
                ReportMissing(orders, held, problems);
                if (good.Count == 0) { StockLog(problems.Count > 0 ? "주문을 읽지 못해 발주하지 못했습니다." : "새로 발주할 주문이 없습니다."); return !retry; }
                foreach (var o in good) StockLog("  · " + o);

                // 사업자(계정 1·2·3)별로 분리 발주
                foreach (var grp in good.GroupBy(o => string.IsNullOrEmpty(o.Account) ? "1" : o.Account).ToList())
                {
                    string accId = grp.Key;
                    var accOrders = grp.ToList();
                    var cred = MsgoodCred.Load(accId);
                    if (cred == null || !cred.HasSeller)
                    {
                        StockLog("※ [계정 " + accId + "] msgood 로그인 필요 (발주 건너뜀 - 대기 주문 " + accOrders.Count + "건)");
                        OrderAlert("cred" + accId, "계정 " + accId + " msgood 로그인 필요", "계정 #" + accId + "의 msgood4u 셀러 로그인 정보가 없습니다.\n[설정] 탭의 계정 #" + accId + " 줄에서 [msgood 로그인]을 완료해 주세요.\n\n발주 대기 주문: " + accOrders.Count + "건");
                        continue;
                    }

                    // '결과 확인 필요'는 msgood [발주]를 누르기 바로 전에만 적음 (그 전에 멈춘 주문은 다음 차수에 다시 함)
                    Action mark = () => { var rp = OrderSync.LoadRecord(); foreach (var o in accOrders) rp.Pending[o.Key] = DateTime.Now.ToString("yyyy-MM-dd HH:mm"); OrderSync.SaveRecord(rp); };
                    var res = await msgood.BulkOrder(OrderSync.BuildExcel(accOrders), auto, StockLog, cred, mark);
                    if (res.BadLine)
                    {
                        // 품절 주문 하나 때문에 다른 주문까지 계속 막히지 않게: 막힌 주문만 빼고 나머지를 발주
                        var bad = new List<StoreOrder>();
                        if (accOrders.Count > 1)
                        {
                            StockLog("발주할 수 없는 주문을 찾는 중... (" + accOrders.Count + "건)");
                            accOrders = await OrderSync.WithoutBad(accOrders, l => msgood.BulkOrder(OrderSync.BuildExcel(l), false, StockLog, cred), bad);
                        }
                        else { accOrders[0].Problem = "msgood 에서 발주할 수 없음 (품절·상품번호 확인): " + res.Message; bad.AddRange(accOrders); accOrders = new List<StoreOrder>(); }
                        ReportMissing(bad, new List<StoreOrder>(), new List<string>());
                        if (accOrders.Count == 0) continue;
                        if (bad.Count > 0) res = await msgood.BulkOrder(OrderSync.BuildExcel(accOrders), auto, StockLog, cred, mark);
                    }
                    var rec = OrderSync.LoadRecord();
                    if (res.Ordered)
                    {
                        foreach (var o in accOrders)
                        {
                            rec.Pending.Remove(o.Key); rec.Force.Remove(o.Key);
                            rec.Done[o.Key] = new OrderDone { Market = o.Market, Account = o.Account, Key = o.Key, OrderId = o.OrderId, ProductOrderId = o.ProductOrderId, ShipmentBoxId = o.ShipmentBoxId,
                                VendorItemId = o.VendorItemId, Code = o.Code, Qty = o.Qty, Orderer = o.Orderer, Receiver = o.Receiver, OrderedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm") };
                        }
                        OrderSync.SaveRecord(rec);
                        StockLog("✔ [계정 " + accId + "] " + res.Message + " (" + accOrders.Count + "건, " + res.Total.ToString("#,0") + "원)");
                        Phone("✔ [계정 " + accId + "] 자동 발주 " + accOrders.Count + "건, " + res.Total.ToString("#,0") + "원\n" + string.Join("\n", accOrders.Select(o => o.Market + " " + o.Code + " x" + o.Qty)));
                        await Task.Run(() => OrderSync.ConfirmInStores(accOrders, StockLog));
                    }
                    else if (res.Unknown)
                    {
                        StockLog("✖ [계정 " + accId + "] " + res.Message);
                        Phone("⚠ [계정 " + accId + "] 발주 결과 확인 필요: " + res.Message);
                        Notify("[계정 " + accId + "] 발주 결과 확인 필요", res.Message + "\n\n확인한 뒤 [품절·판매] 탭의 [발주 안 된 주문 확인]에서 처리해 주세요.\n\n" + string.Join("\n", accOrders.Select(o => o.ToString()).Take(15)));
                    }
                    else if (!auto && res.Uploaded && res.Shortage <= 0)
                        StockLog("[계정 " + accId + "] " + res.Message + " (확인만 했고 발주는 " + NextOrderSlot() + "에 합니다)");
                    else
                    {
                        foreach (var o in accOrders) rec.Pending.Remove(o.Key);
                        if (res.Shortage > 0) rec.LastShortage = DateTime.Now.ToString("MM-dd HH:mm") + " [계정 " + accId + "] " + res.Message;
                        else retry = true;
                        OrderSync.SaveRecord(rec);
                        StockLog("✖ [계정 " + accId + "] " + res.Message);
                        string tail = "\n\n계정 #" + accId + " 발주 대기 주문 " + accOrders.Count + "건. 다음 " + NextOrderSlot() + "에 다시 시도합니다.";
                        if (res.Shortage > 0) OrderAlert("short" + accId + DateTime.Now.ToString("HH"), "[계정 " + accId + "] 적립금 부족", res.Message + tail);
                        else OrderAlert("fail" + accId + DateTime.Now.ToString("HH"), "[계정 " + accId + "] 발주하지 못했습니다", res.Message + tail);
                    }
                }
            }
            catch (Exception ex) { retry = true; StockLog("자동 발주 오류: " + ex.Message); OrderAlert("err" + DateTime.Now.ToString("HH"), "자동 발주 오류", ex.Message); }
            finally { orderBusy = false; }
            return !retry;
        }

        // 휴대폰 + 화면 알림. 같은 알림은 하루 한 번
        bool OrderAlert(string key, string title, string msg)
        {
            var rec = OrderSync.LoadRecord(); string today = DateTime.Now.ToString("yyyy-MM-dd"), was;
            if (rec.Alerted.TryGetValue(key, out was) && was == today) return false;
            foreach (var k in rec.Alerted.Where(kv => kv.Value != today).Select(kv => kv.Key).ToList()) rec.Alerted.Remove(k);
            rec.Alerted[key] = today; OrderSync.SaveRecord(rec);
            Phone("⚠ " + title + "\n" + msg); Notify(title, msg);
            return true;
        }

        // 자동 발주에서 빠진 주문·못 읽은 스토어를 이유와 함께 알림 (예전에는 기록에만 남아 아무도 모르고 지나갔음)
        void ReportMissing(List<StoreOrder> orders, List<StoreOrder> held, List<string> problems)
        {
            foreach (var p in problems) { StockLog("※ " + p); OrderAlert("prob" + p, "스토어 주문을 읽지 못했습니다", p + "\n\n이 문제가 풀릴 때까지 이 스토어의 주문은 자동 발주·적립금 알림이 되지 않습니다.\n그동안 msgood 에서 직접 발주한 주문은 스토어에서 [발주확인]을 눌러 두세요 (문제가 풀린 뒤 두 번 발주되지 않게)."); }
            var bad = orders.Where(o => o.Problem != null).Concat(held).ToList();
            foreach (var o in bad) StockLog("※ 자동 발주 안 함: " + o + (o.Hold != null ? " (" + o.Hold + ")" : ""));
            var rec = OrderSync.LoadRecord(); string today = DateTime.Now.ToString("yyyy-MM-dd"), was;
            var fresh = bad.Where(o => !(rec.Alerted.TryGetValue("o" + o.Key, out was) && was == today)).ToList();
            var lines = fresh.Select(o => o.Market + " #" + o.Account + " " + o.OrderId + " [" + (o.Code ?? "?") + " x" + o.Qty + "]\n   → " + (o.Hold ?? o.Problem)).ToList();
            if (rec.Pending.Count > 0 && !(rec.Alerted.TryGetValue("pending", out was) && was == today)) lines.Add("발주를 눌렀지만 결과를 확인 못 한 주문 " + rec.Pending.Count + "건\n   → msgood 주문내역에서 확인해 주세요");
            if (lines.Count == 0) return;
            foreach (var o in fresh) rec.Alerted["o" + o.Key] = today;
            if (rec.Pending.Count > 0) rec.Alerted["pending"] = today;
            OrderSync.SaveRecord(rec);
            string msg = string.Join("\n", lines.Take(20)) + "\n\n[품절·판매] 탭 → [발주 안 된 주문 확인]에서 처리해 주세요.";
            Phone("⚠ 자동 발주에서 빠진 주문이 있습니다\n" + msg); Notify("자동 발주에서 빠진 주문이 있습니다", msg);
        }

        // [발주 안 된 주문 확인]: 최근 14일 주문 중 발주 안 된 것과 이유. 고른 주문은 다음 차수에 자동 발주
        async Task ShowMissingOrders()
        {
            if (orderBusy) { StockLog("발주 작업 중입니다. 잠시 뒤 다시 눌러 주세요."); return; }
            StockLog("발주 안 된 주문 확인 중...");
            var problems = new List<string>(); var held = new List<StoreOrder>(); List<StoreOrder> orders;
            try { orders = await Task.Run(() => OrderSync.FetchNew(set, StockLog, problems, held, 14)); }
            catch (Exception ex) { StockLog("주문 확인 오류: " + ex.Message); return; }
            var rec = OrderSync.LoadRecord();
            var items = new List<Tuple<string, string>>();   // 글자, 다시 넣을 수 있으면 Key
            foreach (var p in problems) items.Add(Tuple.Create("✖ " + p, (string)null));
            foreach (var kv in rec.Pending) items.Add(Tuple.Create("? 결과 확인 필요 (" + kv.Value + ") " + kv.Key, kv.Key));
            foreach (var o in held) items.Add(Tuple.Create("‖ " + (o.PaidAt != null ? o.PaidAt.Value.ToString("MM-dd HH:mm") + " " : "") + o + " — " + o.Hold, o.Problem == null ? o.Key : null));
            foreach (var o in orders.Where(o => o.Problem != null)) items.Add(Tuple.Create("✖ " + o, (string)null));
            foreach (var o in orders.Where(o => o.Problem == null)) items.Add(Tuple.Create("○ 다음 " + NextOrderSlot() + "에 발주할 주문: " + o, (string)null));
            StockLog("발주 안 된 주문: 문제 " + problems.Count + "건 · 결과 확인 필요 " + rec.Pending.Count + "건 · 보류 " + held.Count + "건 · 발주 못 함 " + orders.Count(o => o.Problem != null) + "건 · 발주 예정 " + orders.Count(o => o.Problem == null) + "건");
            if (items.Count == 0) { MessageBox.Show(this, "최근 14일 동안 발주 안 된 결제완료 주문이 없습니다.", Text); return; }
            using (var f = new Form { Text = "발주 안 된 주문", Width = 1000, Height = 520, StartPosition = FormStartPosition.CenterParent })
            {
                var lb = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, HorizontalScrollbar = true, IntegralHeight = false };
                foreach (var it in items) lb.Items.Add(it.Item1);
                lb.ItemCheck += (s, e) => { if (items[e.Index].Item2 == null) e.NewValue = CheckState.Unchecked; };
                var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(6) };
                bar.Controls.Add(Btn("체크한 주문을 자동 발주에 넣기", () =>
                {
                    var keys = lb.CheckedIndices.Cast<int>().Select(i => items[i].Item2).Where(k => k != null).ToList();
                    if (keys.Count == 0) { MessageBox.Show(f, "발주할 주문에 체크해 주세요. (? 또는 ‖ 표시만 체크됩니다)", Text); return; }
                    if (MessageBox.Show(f, "주문 " + keys.Count + "건을 다음 " + NextOrderSlot() + "에 msgood 적립금으로 발주합니다.\n\nmsgood 에서 이미 직접 발주한 주문이면 두 번 발주됩니다. msgood 주문내역에 없는 것을 확인하셨나요?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                    var r = OrderSync.LoadRecord();
                    foreach (var k in keys) { r.Pending.Remove(k); if (!r.Force.Contains(k)) r.Force.Add(k); }
                    OrderSync.SaveRecord(r);
                    StockLog("주문 " + keys.Count + "건을 자동 발주에 넣었습니다. 다음 " + NextOrderSlot() + "에 발주합니다.");
                    f.Close();
                }));
                bar.Controls.Add(Btn("닫기", () => f.Close()));
                var note = new Label { Dock = DockStyle.Top, Height = 44, Padding = new Padding(8), Text = "? 발주 결과를 확인 못 함   ‖ 두 번 발주될 수 있어 멈춰 둔 주문   ✖ 발주할 수 없음   ○ 다음 차수에 발주할 주문\nmsgood 에서 이미 직접 발주한 주문은 체크하지 마세요." };
                f.Controls.Add(lb); f.Controls.Add(note); f.Controls.Add(bar);
                f.ShowDialog(this);
            }
        }

        // ── 적립금 확인: 적립 10분 전, 지금 발주할 주문을 미리보기로 올려 적립금이 모자란지 봄 (발주는 하지 않음)
        async Task CreditCheck(string slot)
        {
            if (orderBusy) return;
            orderBusy = true;
            try
            {
                StockLog("── 적립금 확인 (" + slot + " 10분 전) ──");
                var problems = new List<string>();
                var held = new List<StoreOrder>();
                var orders = await Task.Run(() => OrderSync.FetchNew(set, StockLog, problems, held));
                ReportMissing(orders, held, problems);
                var good = orders.Where(o => o.Problem == null).Take(100).ToList();
                if (good.Count == 0) { StockLog(problems.Count > 0 ? "주문을 읽지 못해 적립금 확인을 못 했습니다." : "발주할 주문이 없어 적립금 확인을 건너뜁니다."); return; }

                var byAccount = good.GroupBy(o => string.IsNullOrEmpty(o.Account) ? "1" : o.Account).ToList();
                foreach (var grp in byAccount)
                {
                    string accId = grp.Key;
                    var accOrders = grp.ToList();
                    var cred = MsgoodCred.Load(accId);
                    if (cred == null || !cred.HasSeller)
                    {
                        StockLog("※ [계정 " + accId + "] msgood 셀러 로그인 필요 (적립금 확인 건너뜀)");
                        Phone("⚠ [계정 " + accId + "] msgood 로그인 필요 (적립금 확인 건너뜀)");
                        Notify("계정 " + accId + " msgood 로그인 필요", "계정 #" + accId + "의 msgood4u 셀러 로그인 정보가 없습니다.");
                        continue;
                    }
                    var res = await msgood.BulkOrder(OrderSync.BuildExcel(accOrders), false, StockLog, cred);
                    if (res.BadLine && accOrders.Count > 1)
                    {
                        // 품절 주문이 섞여 있으면 빼고 나머지로 적립금을 봄
                        var bad = new List<StoreOrder>();
                        accOrders = await OrderSync.WithoutBad(accOrders, l => msgood.BulkOrder(OrderSync.BuildExcel(l), false, StockLog, cred), bad);
                        ReportMissing(bad, new List<StoreOrder>(), new List<string>());
                        if (accOrders.Count == 0) continue;
                        if (bad.Count > 0) res = await msgood.BulkOrder(OrderSync.BuildExcel(accOrders), false, StockLog, cred);
                    }
                    if (res.Shortage > 0)
                    {
                        var rec = OrderSync.LoadRecord(); rec.LastShortage = DateTime.Now.ToString("MM-dd HH:mm") + " [계정 " + accId + "] " + res.Message; OrderSync.SaveRecord(rec);
                        StockLog("⚠ [계정 " + accId + "] " + res.Message);
                        Phone("⚠ [계정 " + accId + "] 적립금 부족 (" + slot + " 10분 전): " + res.Message + "\n대기 주문 " + accOrders.Count + "건. 적립 시간 전에 적립금을 넣어 주세요. 다음 발주 " + NextOrderSlot());
                        Notify("[계정 " + accId + "] 적립금 부족", res.Message + "\n\n" + slot + " 적립 전에 적립금을 넣어 주세요.\n계정 #" + accId + " 대기 주문 " + accOrders.Count + "건, 다음 발주 " + NextOrderSlot());
                    }
                    else
                    {
                        StockLog("[계정 " + accId + "] 적립금 확인: " + res.Message);
                        if (!res.Uploaded || res.BadLine) OrderAlert("credit" + accId, "[계정 " + accId + "] 적립금을 확인하지 못했습니다", res.Message + "\n\n대기 주문 " + accOrders.Count + "건, 다음 발주 " + NextOrderSlot());
                    }
                }
            }
            catch (Exception ex) { StockLog("적립금 확인 오류: " + ex.Message); }
            finally { orderBusy = false; }
        }

        // ── 매일 점검: 자동 발주가 제대로 도는지 휴대폰으로 알림 (msgood 에는 시험 주문을 미리보기로만 올리고 지움, 발주 안 함)
        async Task<string> DailyCheck()
        {
            if (orderBusy) return "발주 작업 중이라 점검을 못 했습니다. 잠시 뒤 다시 해 주세요.";
            orderBusy = true;
            var L = new List<string>();
            bool warn = false;
            try
            {
                var now = DateTime.Now;
                L.Add("📋 판매도구 점검 " + now.ToString("MM-dd HH:mm") + " (" + Environment.MachineName + " · v" + AutoUpdater.CurrentVersion + ")");
                if (!set.AutoOrder) { L.Add("⚠ 자동 발주가 꺼져 있어요"); warn = true; }
                else L.Add("자동 발주 켜짐 · 다음 " + NextOrderSlot());
                var rec = OrderSync.LoadRecord();
                string yd = now.AddDays(-1).ToString("yyyy-MM-dd"), td = now.ToString("yyyy-MM-dd");
                int yOrd = rec.Done.Values.Count(d => (d.OrderedAt ?? "").StartsWith(yd)), tOrd = rec.Done.Values.Count(d => (d.OrderedAt ?? "").StartsWith(td));
                int yTr = rec.Done.Values.Count(d => (d.TrackedAt ?? "").StartsWith(yd));
                int noTr = rec.Done.Values.Count(d => string.IsNullOrEmpty(d.Tracking) && string.CompareOrdinal(d.OrderedAt ?? "", now.AddDays(-3).ToString("yyyy-MM-dd")) < 0 && string.CompareOrdinal(d.OrderedAt ?? "", now.AddDays(-14).ToString("yyyy-MM-dd")) >= 0);
                L.Add("발주: 어제 " + yOrd + "건 · 오늘 " + tOrd + "건 · 어제 송장 입력 " + yTr + "건 (누적 발주 " + rec.Done.Count + "건)");
                if (noTr > 0) { L.Add("⚠ 발주하고 3일 넘게 송장이 없는 주문 " + noTr + "건"); warn = true; }
                if (rec.Pending.Count > 0) { L.Add("⚠ 발주 결과 확인 필요 " + rec.Pending.Count + "건 (msgood 주문내역에서 확인)"); warn = true; }
                L.Add("마지막 주문 확인: " + (rec.LastCheck ?? "아직 없음"));
                if (rec.LastShortage != null) L.Add("마지막 적립금 부족: " + rec.LastShortage);

                var problems = new List<string>();
                var held = new List<StoreOrder>();
                var orders = await Task.Run(() => OrderSync.FetchNew(set, m => { }, problems, held));
                var good = orders.Where(o => o.Problem == null).ToList();
                foreach (var o in held.Take(5)) { L.Add("⚠ 자동 발주에서 멈춰 둔 주문: " + o.Market + " #" + o.Account + " " + o.OrderId + " (" + o.Hold + ")"); warn = true; }
                L.Add("지금 발주 대기 주문: " + good.Count + "건");
                foreach (var o in orders.Where(o => o.Problem != null).Take(5)) { L.Add("⚠ 발주 못 하는 주문: " + o.Market + " #" + o.Account + " " + o.OrderId + " (" + o.Problem + ")"); warn = true; }
                foreach (var p in problems.Take(5)) { L.Add("⚠ 스토어 주문 조회 문제: " + p); warn = true; }

                foreach (var a in set.Accounts.Where(x => x.Use).Select(x => x.Id).Distinct())
                {
                    var cred = MsgoodCred.Load(a);
                    if (cred == null || !cred.HasSeller) { L.Add("⚠ msgood #" + a + ": 셀러 로그인 정보 없음 ([설정] 탭에서 msgood 로그인)"); warn = true; continue; }
                    var test = new List<StoreOrder> { new StoreOrder { Market = "시험", Account = a, OrderId = "CHECK" + now.ToString("MMdd"), Code = "22266", Qty = 1, Receiver = "시험", Zip = "13494",
                        Addr = "경기 성남시 분당구 판교역로 235 (삼평동, 에이치스퀘어 엔동)", Tel1 = "010-0000-0000", Memo = "점검 (발주 안 함)" } };
                    MsgoodWeb.BulkResult res;
                    try { res = await msgood.BulkOrder(OrderSync.BuildExcel(test), false, StockLog, cred); }
                    catch (Exception ex) { L.Add("⚠ msgood #" + a + ": 점검 오류 " + ex.Message); warn = true; continue; }
                    long need = good.Where(o => (string.IsNullOrEmpty(o.Account) ? "1" : o.Account) == a).Count();
                    if (res.Balance >= 0)
                        L.Add("msgood #" + a + ": 로그인·대량발주 미리보기 정상 · 적립금 " + res.Balance.ToString("#,0") + "원" + (need > 0 ? " (대기 주문 " + need + "건)" : ""));
                    else { L.Add("⚠ msgood #" + a + ": " + res.Message); warn = true; }
                }
                L.Add(warn ? "→ ⚠ 표시를 확인해 주세요" : "→ 이상 없음 ✔");
            }
            catch (Exception ex) { L.Add("⚠ 점검 오류: " + ex.Message); }
            finally { orderBusy = false; }
            string msg = string.Join("\n", L);
            foreach (var l in L) StockLog(l);
            Phone(msg);
            return msg;
        }

        // ── 송장: msgood 주문/배송조회의 송장번호 → 네이버 발송처리 / 쿠팡 송장 업로드
        async Task TrackRun()
        {
            try
            {
                var rec = OrderSync.LoadRecord();
                var todo = rec.Done.Values.Where(d => string.IsNullOrEmpty(d.Tracking)).ToList();
                if (todo.Count == 0) { StockLog("송장을 넣을 주문이 없습니다."); return; }

                var byAccount = todo.GroupBy(d => string.IsNullOrEmpty(d.Account) ? "1" : d.Account).ToList();
                int totalSent = 0;
                foreach (var grp in byAccount)
                {
                    string accId = grp.Key;
                    var accTodo = grp.ToList();
                    var cred = MsgoodCred.Load(accId);
                    if (cred == null || !cred.HasSeller)
                    {
                        StockLog("※ [계정 " + accId + "] msgood 셀러 로그인 필요 (송장 확인 건너뜀)");
                        continue;
                    }
                    StockLog("msgood4u [계정 " + accId + "] 송장 확인 중... (" + accTodo.Count + "건)");
                    var rows = await msgood.OrderList(20, StockLog, cred);
                    if (rows == null) { StockLog("※ [계정 " + accId + "] msgood4u 주문/배송조회를 읽지 못했습니다."); continue; }
                    var used = new HashSet<Dictionary<string, object>>();
                    int sent = 0;
                    foreach (var d in accTodo)
                    {
                        string who = string.IsNullOrEmpty(d.Orderer) || d.Orderer == d.Receiver ? d.Receiver : d.Orderer + "(" + d.Receiver + ")";
                        Func<Dictionary<string, object>, string, string> cell = (r, k) => r.ContainsKey(k) ? Convert.ToString(r[k]) : "";
                        var row = rows.FirstOrDefault(r => !used.Contains(r) && Convert.ToString(r["_html"]).Contains(d.OrderId))
                               ?? rows.FirstOrDefault(r => !used.Contains(r) && (cell(r, "주문자명").Contains(who) || cell(r, "주문자명").Contains(d.Receiver ?? "\u0000")) && Regex.Replace(cell(r, "수량"), "[^0-9]", "") == d.Qty.ToString());
                        if (row == null) continue;
                        string tr = cell(row, "송장번호");
                        var num = Regex.Match(tr.Replace("-", ""), "[0-9]{8,}");
                        if (!num.Success) continue;
                        used.Add(row);
                        try
                        {
                            string err = await Task.Run(() => OrderSync.SendTracking(d, tr, set.DefaultCourier, num.Value));
                            if (err != null) { StockLog("※ 송장 못 넣음 " + d.Market + " " + d.OrderId + ": " + err); continue; }
                            sent++;
                            totalSent++;
                            StockLog("✔ 송장 입력 " + d.Market + " #" + d.Account + " " + d.OrderId + " → " + d.Courier + " " + d.Tracking);
                        }
                        catch (Exception ex) { StockLog("✖ 송장 입력 오류 " + d.Market + " " + d.OrderId + ": " + ex.Message); }
                    }
                }
                {
                    var now2 = OrderSync.LoadRecord();   // 송장을 읽는 동안 새로 발주한 기록을 덮어쓰지 않게 송장만 옮김
                    foreach (var d in todo.Where(d => !string.IsNullOrEmpty(d.Tracking))) now2.Done[d.Key] = d;
                    OrderSync.SaveRecord(now2);
                }
                StockLog("송장 총 " + totalSent + "건 입력했습니다.");
                if (totalSent > 0) Phone("✔ 송장 " + totalSent + "건 입력했습니다.");
            }
            catch (Exception ex) { StockLog("송장 확인 오류: " + ex.Message); }
        }

        void ShowMsgoodLoginDialog(string accId)
        {
            var cr = MsgoodCred.Load(accId) ?? new MsgoodCred();
            var dlg = new Form { Text = "계정 #" + accId + " msgood4u 로그인 설정", Width = 520, Height = 340, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
            var p = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(12) };

            var mid = new TextBox { Width = 140, Text = cr.Id ?? "" };
            var mpw = new TextBox { Width = 140, UseSystemPasswordChar = true };
            var scode = new TextBox { Width = 100, Text = cr.SellerCode ?? "" };
            var sid = new TextBox { Width = 120, Text = cr.SellerId ?? "" };
            var spw = new TextBox { Width = 120, UseSystemPasswordChar = true };

            p.Controls.Add(new Label { Text = "계정 #" + accId + " msgood4u 회원 로그인 (도매가 확인용)", AutoSize = true, Font = Fnt(9.5f, FontStyle.Bold) });
            p.Controls.Add(Row(Lbl("아이디", 70), mid, Lbl("비밀번호", 60), mpw, Note(cr.HasMember ? "(저장됨 · 변경 시만 입력)" : "")));

            p.Controls.Add(new Label { Text = "계정 #" + accId + " msgood4u 셀러 로그인 (자동발주·송장 확인용)", AutoSize = true, Font = Fnt(9.5f, FontStyle.Bold), Margin = new Padding(0, 10, 0, 0) });
            p.Controls.Add(Row(Lbl("판매자코드", 70), scode, Lbl("아이디", 50), sid, Lbl("비밀번호", 55), spw, Note(cr.HasSeller ? "(저장됨 · 변경 시만 입력)" : "")));

            p.Controls.Add(Note("비밀번호는 이 PC의 Windows 사용자 전용 암호화(DPAPI)로 저장됩니다."));

            var btnRow = Row(
                Btn("저장", () =>
                {
                    var c2 = MsgoodCred.Load(accId) ?? new MsgoodCred();
                    c2.Id = mid.Text.Trim(); if (mpw.Text.Length > 0) c2.Pw = mpw.Text;
                    c2.SellerCode = scode.Text.Trim(); c2.SellerId = sid.Text.Trim(); if (spw.Text.Length > 0) c2.SellerPw = spw.Text;
                    c2.Save(accId);
                    BuildSettingsTab();
                    Status("계정 #" + accId + " msgood4u 로그인 정보를 저장했습니다.");
                    dlg.Close();
                }),
                Btn("자동 로그인 테스트", async () =>
                {
                    var c2 = MsgoodCred.Load(accId) ?? new MsgoodCred();
                    c2.Id = mid.Text.Trim(); if (mpw.Text.Length > 0) c2.Pw = mpw.Text;
                    c2.SellerCode = scode.Text.Trim(); c2.SellerId = sid.Text.Trim(); if (spw.Text.Length > 0) c2.SellerPw = spw.Text;
                    tabs.SelectedTab = msgoodTab;
                    if (await msgood.AutoLogin(Status, c2))
                    {
                        if (c2.HasSeller) await msgood.SellerLogin(Status, c2);
                        Status("계정 #" + accId + " msgood4u 로그인 테스트 성공!");
                    }
                }),
                Btn("저장 정보 삭제", () =>
                {
                    MsgoodCred.Delete(accId);
                    BuildSettingsTab();
                    Status("계정 #" + accId + " msgood4u 로그인 정보를 삭제했습니다.");
                    dlg.Close();
                }),
                Btn("닫기", () => dlg.Close())
            );
            p.Controls.Add(btnRow);
            p.Controls.Add(Note("파일: " + MsgoodCred.FilePathFor(accId)));
            dlg.Controls.Add(p);
            dlg.ShowDialog(this);
        }

        void Notify(string title, string msg)
        {
            if (InvokeRequired) { BeginInvoke(new Action(() => Notify(title, msg))); return; }
            var f = new Form { Text = "판매도구 - " + title, Width = 520, Height = 300, StartPosition = FormStartPosition.CenterScreen, TopMost = true };
            f.Controls.Add(new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Text = msg.Replace("\n", "\r\n"), Font = Fnt(10f, FontStyle.Regular) });
            f.Show(this);
        }

        void BuildStockTab()
        {
            ClearDispose(stockTab);
            var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(10) };
            stockLog = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9f) };
            var auto = new CheckBox { Text = "6시간마다 자동으로 확인하고 바로 반영 (프로그램이 켜져 있을 때)", Checked = set.AutoStock, AutoSize = true };
            auto.CheckedChanged += (s, e) => { set.AutoStock = auto.Checked; Store.Save(Store.SettingsPath, set); };
            var grid = new DataGridView { Dock = DockStyle.Bottom, Height = 260, ReadOnly = true, AllowUserToAddRows = false, RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
            grid.Columns.Add("m", "마켓"); grid.Columns.Add("c", "상품번호"); grid.Columns.Add("n", "상품명"); grid.Columns.Add("q", "판매 개수"); grid.Columns.Add("a", "금액");
            grid.Columns[2].FillWeight = 300;
            top.Controls.Add(Section("품절 연동 (msgood4u 품절·단종 → 스토어 품절 / 다시 들어오면 판매 재개)"));
            top.Controls.Add(Row(Btn("지금 품절 확인", () => StockRun(false)), auto));
            top.Controls.Add(Note("상품번호로 찾습니다: 네이버 판매자관리코드(22021, 22021x2), 쿠팡 등록상품명(22021). 판매 재개는 이 프로그램이 품절 처리한 상품만 합니다."));
            top.Controls.Add(Section("자동 발주·송장 (스토어 결제완료 주문 → msgood4u 상품대량발주(적립금) → 스토어 발주확인 / 송장 입력)"));
            var autoOrder = new CheckBox { Text = "자동 발주 켜기 (" + OrderScheduleText + ")", Checked = set.AutoOrder, AutoSize = true };
            autoOrder.CheckedChanged += (s, e) => { set.AutoOrder = autoOrder.Checked; Store.Save(Store.SettingsPath, set); StockLog(set.AutoOrder ? "자동 발주를 켰습니다." : "자동 발주를 껐습니다."); };
            var courier = new TextBox { Width = 110, Text = set.DefaultCourier };
            courier.Leave += (s, e) => { set.DefaultCourier = courier.Text.Trim(); Store.Save(Store.SettingsPath, set); };
            top.Controls.Add(Row(autoOrder, Btn("지금 주문 확인 (발주는 정해진 시각에)", async () => { await OrderRun(false); }), Btn("발주 안 된 주문 확인", async () => { await ShowMissingOrders(); }), Btn("지금 송장 입력", () => TrackRun()), Lbl("기본 택배사"), courier,
                Btn("발주 시험 (실제 발주 안 함)", async () =>
                {
                    // 가짜 주문 1줄(22266 1개)을 올려 금액·적립금 계산만 보고 지움
                    var test = new List<StoreOrder> { new StoreOrder { Market = "시험", Account = "1", OrderId = "TEST0001", Code = "22266", Qty = 1, Receiver = "시험", Zip = "13494",
                        Addr = "경기 성남시 분당구 판교역로 235 (삼평동, 에이치스퀘어 엔동)", Tel1 = "010-0000-0000", Memo = "시험" } };
                    var res = await msgood.BulkOrder(OrderSync.BuildExcel(test), false, StockLog);
                    StockLog("발주 시험 결과: " + res.Message);
                }),
                Btn("지금 점검 (휴대폰 알림)", async () => { await DailyCheck(); })));
            top.Controls.Add(Section("쿠팡 광고 키워드 (반자동: 목록은 자동으로 만들고, 광고센터 등록·입찰은 직접)"));
            var autoAd = new CheckBox { Text = "새 광고 보고서가 들어오면 자동으로 목록 만들기", Checked = set.AutoAdKw, AutoSize = true };
            autoAd.CheckedChanged += (s, e) => { set.AutoAdKw = autoAd.Checked; Store.Save(Store.SettingsPath, set); };
            top.Controls.Add(Row(Btn("지금 광고 키워드 목록 만들기", async () => { await Task.Run(() => AdKeywords.Run(set, StockLog)); }),
                                 Btn("광고보고서 폴더 열기", () => { Directory.CreateDirectory(AdKeywords.ReportDir); Process.Start("explorer.exe", "\"" + AdKeywords.ReportDir + "\""); }),
                                 Btn("마지막 목록 열기", () => { var f = AdKeywords.LastState().LastFile; if (!string.IsNullOrEmpty(f) && File.Exists(f)) Process.Start(f); else StockLog("아직 만든 목록이 없습니다."); }), autoAd));
            var adSt = AdKeywords.LastState();
            top.Controls.Add(Note("쿠팡 광고센터 → 광고 보고서에서 한 달씩 엑셀을 받아 Downloads(이름에 '광고'·'report'·'보고서'가 든 파일)나 광고보고서 폴더에 두면, 상품별 넣을 키워드(광고로 팔린 말·검색어 사전)·제외 키워드(클릭만 받고 안 팔린 말)·광고 끄기 추천을 Downloads\\쿠팡광고키워드_날짜.csv 로 만듭니다." +
                                  (adSt.LastRun != "" ? "\n마지막: " + adSt.LastRun + " → " + Path.GetFileName(adSt.LastFile) : "")));
            var rec0 = OrderSync.LoadRecord();
            top.Controls.Add(Note("발주한 주문 " + rec0.Done.Count + "건 · 송장 입력 " + rec0.Done.Values.Count(d => !string.IsNullOrEmpty(d.Tracking)) + "건 · 결과 확인 필요 " + rec0.Pending.Count + "건" +
                                  (rec0.LastShortage != null ? "   |   마지막 적립금 부족: " + rec0.LastShortage : "") +
                                  "\n상품번호: 네이버 판매자관리코드(22021x2 = 22021 2개), 쿠팡 등록상품명 + 옵션(60정 3개 = 3개). 적립금이 모자라면 얼마 모자란지 알려 주고 발주하지 않습니다. [설정]에 msgood 셀러로그인 정보가 있어야 합니다."));
            top.Controls.Add(Section("판매 실적 (최근 30일 주문 → 팔린 상품명의 단어를 다음 상품명에 먼저 씀)"));
            top.Controls.Add(Row(Btn("판매 실적 불러오기", async () =>
            {
                var problems = new List<string>();
                var rows = await Task.Run(() => SalesStats.Load(set, 30, StockLog, problems));
                grid.Rows.Clear();
                foreach (var r in rows) grid.Rows.Add(r.Market, r.Code ?? "-", r.Name, r.Count, r.Amount.ToString("#,0"));
                int n = SalesStats.Learn(rows, learned);
                Store.Save(Store.LearnPath, learned);
                foreach (var p in problems) StockLog("※ " + p);
                StockLog("판매 실적 " + rows.Count + "개 상품, " + rows.Sum(r => r.Count) + "개 팔림 → 상품명 단어 " + learned.SoldWords.Count + "개를 학습했습니다.");
            }), Btn("내 판매 자료(엑셀) 넣기", () =>
            {
                using (var dlg = new OpenFileDialog { Filter = "엑셀 (*.xlsx)|*.xlsx", Title = "팔린 상품명·팔린 검색어 엑셀 고르기", InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") })
                {
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    try { StockLog(SalesBookImport.Import(dlg.FileName) + " 다음 상품명·쿠팡 검색어부터 씁니다. (이 PC에만 저장, 다른 사장님 PC와 섞이지 않음)"); }
                    catch (Exception ex) { StockLog("※ 판매 자료를 못 넣음: " + ex.Message); }
                }
            }), Btn("키워드 자료 코드 넣기", EnterPackCode)));
            top.Controls.Add(Note("학습 자료는 PC마다 따로입니다 (업데이트로 다른 PC에 안 감). [내 판매 자료 넣기] 엑셀: 첫 줄에 '상품명'·'검색어' 열 (있으면 '상품번호'·'검색량'·'주문수'도). 시트 이름에 '쿠팡'이 있으면 쿠팡 자료. 검색어는 한 칸에 쉼표로 여러 개 가능. 상품번호별 키워드 정리 엑셀(A열 상품번호·B열 상품명·C~E열 검색어/검색량/상품수)은 그대로 넣으면 됩니다."));
            stockTab.Controls.Add(stockLog); stockTab.Controls.Add(grid); stockTab.Controls.Add(top);
        }

        // ── 학습 내역
        void BuildLearnTab()
        {
            ClearDispose(learnTab);
            var lb = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, SelectionMode = SelectionMode.MultiExtended };
            var items = new List<Tuple<string, Action>>();
            foreach (var kv in learned.Excluded.OrderBy(k => k.Key)) { var k = kv.Key; items.Add(Tuple.Create("뺄 단어: " + kv.Key + " (" + kv.Value + "회)", (Action)(() => learned.Excluded.Remove(k)))); }
            foreach (var kv in learned.Brands.OrderBy(k => k.Key)) { var k = kv.Key; items.Add(Tuple.Create("브랜드: " + kv.Key + " (상품명 X, 검색량 많으면 쿠팡 검색어)", (Action)(() => learned.Brands.Remove(k)))); }
            foreach (var kv in learned.TagOnly.OrderBy(k => k.Key)) { var k = kv.Key; items.Add(Tuple.Create("쿠팡 검색어로만: " + kv.Key + " (" + kv.Value + "회)", (Action)(() => learned.TagOnly.Remove(k)))); }
            foreach (var kv in learned.Preferred.OrderBy(k => k.Key)) { var k = kv.Key; items.Add(Tuple.Create("우선 단어: " + kv.Key + " (" + kv.Value + "회)", (Action)(() => learned.Preferred.Remove(k)))); }
            foreach (var kv in learned.SeedFor) { var k = kv.Key; items.Add(Tuple.Create("시작 단어: 상품명에 '" + kv.Key + "' → " + kv.Value, (Action)(() => learned.SeedFor.Remove(k)))); }
            foreach (var kv in learned.NaverCatFor) { var k = kv.Key; items.Add(Tuple.Create("네이버 카테고리: " + kv.Key + " → " + kv.Value, (Action)(() => learned.NaverCatFor.Remove(k)))); }
            foreach (var kv in learned.CoupangCatFor) { var k = kv.Key; items.Add(Tuple.Create("쿠팡 카테고리: " + kv.Key + " → " + kv.Value, (Action)(() => learned.CoupangCatFor.Remove(k)))); }
            foreach (var t in items) lb.Items.Add(t.Item1);
            var hist = new TextBox { Dock = DockStyle.Bottom, Height = 180, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                Text = "고친 기록 (최근 순)\r\n" + string.Join("\r\n", Enumerable.Reverse(learned.History)) };
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(4) };
            bar.Controls.Add(Btn("고른 규칙 지우기", () =>
            {
                foreach (int i in lb.SelectedIndices.Cast<int>().ToList()) items[i].Item2();
                Store.Save(Store.LearnPath, learned); BuildLearnTab();
            }));
            bar.Controls.Add(Note("검토 화면에서 상품명 단어를 빼거나 넣고, 시작 단어·카테고리를 바꾸면 등록할 때 여기에 쌓여 다음 상품부터 반영됩니다."));
            learnTab.Controls.Add(lb); learnTab.Controls.Add(hist); learnTab.Controls.Add(bar);
        }

        // ── 작은 도우미
        static List<string> Tags(string text)
        {
            return Regex.Split(text ?? "", @"[,\n]+").Select(t => t.Trim()).Where(t => t.Length > 0 && t.Length <= 20).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
        }

        static string Won(long v) { return v.ToString("#,0") + "원"; }
        static Label Lbl(string t, int w = 0) { var l = new Label { Text = t, Margin = new Padding(3, 6, 4, 0) }; if (w > 0) l.Width = w; else l.AutoSize = true; return l; }
        static Label Note(string t, Color? c = null) { return new Label { Text = t, AutoSize = true, MaximumSize = new Size(900, 0), ForeColor = c ?? Color.DimGray, Margin = new Padding(3, 6, 4, 2) }; }
        Label Section(string t) { return new Label { Text = t, AutoSize = true, Font = BoldFont, ForeColor = Color.FromArgb(30, 60, 120), Margin = new Padding(3, 14, 3, 4) }; }
        static FlowLayoutPanel Row(params Control[] cs) { var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 1, 0, 1) }; p.Controls.AddRange(cs); return p; }
        Button Btn(string t, Action a) { var b = new Button { Text = t, AutoSize = true, Height = 28, Margin = new Padding(2, 1, 4, 0) }; b.Click += (s, e) => a(); return b; }
        Button Btn(string t, Func<Task> a) { var b = new Button { Text = t, AutoSize = true, Height = 28, Margin = new Padding(2, 1, 4, 0) }; b.Click += async (s, e) => await a(); return b; }

        // 화면을 다시 그릴 때 이전 컨트롤·이미지를 실제로 없앰 (Controls.Clear만 하면 창 핸들이 쌓여 프로그램이 꺼짐)
        static void ClearDispose(Control parent)
        {
            var old = new List<Control>(); foreach (Control c in parent.Controls) old.Add(c);
            parent.Controls.Clear();
            // 버튼 클릭 중에 화면을 다시 그리는 경우가 있어, 지금 이벤트가 끝난 뒤에 없앰
            Action kill = () => { foreach (var c in old) { try { DisposeTree(c); } catch { } } };
            if (parent.IsHandleCreated && !parent.IsDisposed) parent.BeginInvoke(kill); else kill();
        }
        static void DisposeTree(Control c)
        {
            var kids = new List<Control>(); foreach (Control k in c.Controls) kids.Add(k);
            foreach (var k in kids) DisposeTree(k);
            var pb = c as PictureBox;
            if (pb != null && pb.Image != null) { var im = pb.Image; pb.Image = null; im.Dispose(); }
            c.Dispose();
        }
        // 굵은 글꼴은 한 번만 만들어 같이 씀 (클릭할 때마다 새로 만들면 GDI 핸들이 쌓임)
        Font boldFont; Font BoldFont { get { return boldFont ?? (boldFont = new Font(Font, FontStyle.Bold)); } }
        readonly Dictionary<string, Font> fontCache = new Dictionary<string, Font>();
        Font Fnt(float size, FontStyle st)
        {
            string k = size + "|" + st; Font f;
            if (!fontCache.TryGetValue(k, out f)) { f = new Font(Font.FontFamily, size, st); fontCache[k] = f; }
            return f;
        }

        // 파일을 만든 다음(시간이 걸림) 보여 주는 칸. 위에 작은 설명 글자
        static Control Thumb(Func<string> make, string caption)
        {
            var pb = new PictureBox { Width = 140, Height = 140, SizeMode = PictureBoxSizeMode.Zoom, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(3), Cursor = Cursors.Hand, BackColor = Color.WhiteSmoke };
            var tip = new ToolTip(); tip.SetToolTip(pb, caption);
            string file = null;
            pb.Click += (s, e) => { if (file != null && File.Exists(file)) Process.Start(file); };
            pb.Paint += (s, e) => { using (var f = new Font("맑은 고딕", 8f, FontStyle.Bold)) { var sz = e.Graphics.MeasureString(caption, f); e.Graphics.FillRectangle(Brushes.White, 0, 0, sz.Width + 4, sz.Height); e.Graphics.DrawString(caption, f, Brushes.Black, 2, 0); } };
            var load = Task.Run(() =>
            {
                file = make();
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var im = Image.FromStream(fs, false, false)) return new Bitmap(im, 140, 140);
            });
            Action hook = () => load.ContinueWith(t =>
            {
                if (t.Status != TaskStatus.RanToCompletion) return;
                var bmp = t.Result;
                try { pb.BeginInvoke(new Action(() => { if (pb.IsDisposed) bmp.Dispose(); else pb.Image = bmp; })); } catch { bmp.Dispose(); }
            });
            if (pb.IsHandleCreated) hook(); else pb.HandleCreated += (s2, e2) => hook();
            return pb;
        }

        static PictureBox Thumb(string file)
        {
            var pb = new PictureBox { Width = 140, Height = 140, SizeMode = PictureBoxSizeMode.Zoom, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(3), Cursor = Cursors.Hand, BackColor = Color.WhiteSmoke };
            if (File.Exists(file))
            {
                pb.Click += (s, e) => Process.Start(file);
                var load = Task.Run(() =>
                {
                    using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var im = Image.FromStream(fs, false, false)) return new Bitmap(im, 140, 140);
                });
                // 화면에 붙은 뒤(창 핸들이 생긴 뒤)에 다 읽힌 사진을 넣음
                Action hook = () => load.ContinueWith(t =>
                {
                    if (t.Status != TaskStatus.RanToCompletion) return;
                    var bmp = t.Result;
                    try { pb.BeginInvoke(new Action(() => { if (pb.IsDisposed) bmp.Dispose(); else pb.Image = bmp; })); } catch { bmp.Dispose(); }
                });
                if (pb.IsHandleCreated) hook(); else pb.HandleCreated += (s2, e2) => hook();
            }
            return pb;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            CrashLog.Log("창 닫는 중: " + (e.CloseReason == CloseReason.UserClosing ? "사용자가 닫음" : e.CloseReason == CloseReason.WindowsShutDown ? "윈도우 종료" : e.CloseReason == CloseReason.TaskManagerClosing ? "작업 관리자에서 끝냄" : e.CloseReason.ToString()));
            if (current != null && current.Keywords.Count > 0 && current.Status != "대기" && current.Status != "진행 중") ReadBack(current);
            base.OnFormClosing(e);
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // 화면 오류가 나도 프로그램이 꺼지지 않게: 오류창 대신 error.log에 기록 (창을 만들 수 없는 상황에서도 안전)
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            CrashLog.Start(AutoUpdater.CurrentVersion);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => CrashLog.Log("처리 못 한 오류로 꺼짐" + (e.IsTerminating ? "" : "(안 꺼짐)") + ": " + e.ExceptionObject);
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) => { CrashLog.Log("뒤쪽 작업 오류(무시함): " + e.Exception.GetBaseException().Message); e.SetObserved(); };
            Microsoft.Win32.SystemEvents.SessionEnding += (s, e) => CrashLog.Log("윈도우 로그오프·종료 시작 (" + e.Reason + ")");
            Microsoft.Win32.SystemEvents.PowerModeChanged += (s, e) => CrashLog.Log("전원 상태: " + e.Mode);
            Application.ThreadException += (s, e) =>
            {
                CrashLog.Log("화면 오류(안 꺼짐): " + e.Exception.GetBaseException().Message);
                try { File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "error.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + e.Exception + Environment.NewLine + Environment.NewLine); } catch { }
            };
            // 판매도구는 한 번만 켜지게: 이미 켜져 있으면 (자동 업데이트로 다시 켜지는 중이면 앞 것이 꺼질 때까지 20초 기다림) 기존 창을 앞으로
            bool own = false;
            var mutex = new System.Threading.Mutex(false, "SalesTool_SingleInstance_v1");
            try { own = mutex.WaitOne(TimeSpan.FromSeconds(20)); }
            catch (System.Threading.AbandonedMutexException) { own = true; }
            if (!own)
            {
                try
                {
                    var me = Process.GetCurrentProcess();
                    foreach (var p in Process.GetProcessesByName(me.ProcessName))
                        if (p.Id != me.Id && p.MainWindowHandle != IntPtr.Zero) { ShowWindow(p.MainWindowHandle, 9); SetForegroundWindow(p.MainWindowHandle); break; }
                }
                catch { }
                MessageBox.Show("판매도구가 이미 켜져 있습니다. 켜져 있는 창을 쓰세요.\n(창이 안 보이거나 '응답 없음'이면 작업 관리자에서 판매도구를 모두 끝낸 뒤 다시 켜세요.)", "판매도구");
                return;
            }
            try { Application.Run(new MainForm()); CrashLog.CleanExit("창 닫힘"); }
            catch (Exception ex) { CrashLog.Log("프로그램 오류로 꺼짐: " + ex); throw; }
            finally { try { mutex.ReleaseMutex(); } catch { } }
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    }
}
