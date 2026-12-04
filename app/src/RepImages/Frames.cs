using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace RepImages
{
    // 네이버 대표이미지 틀에 넣을 글자 (상품마다 프로그램이 상품명·포장 글자·상세 글자에서 뽑음)
    public class FrameInfo
    {
        public string Head = "";                              // 상품 종류 이름 (위 유산균, 갱년기 유산균, 100억 유산균)
        public string Big = "";                               // 핵심 한 줄 (100억CFU 17종 유산균). 숫자가 없으면 Head
        public List<string[]> Pairs = new List<string[]>();   // 크게 쓸 숫자와 작은 말 ("100억","CFU 보장"), ("17종","유산균")
        public List<string> Chips = new List<string>();       // 짧은 특징 (캐나다 완제품, 장용성 캡슐, 60캡슐, 하루 한 캡슐)
        public string Origin;                                 // 나라 (캐나다)
        public string Count;                                  // 60캡슐
        public string Unit = "개";                            // 수량 단위 (1박스, 1병)
    }

    // 계정(사업자)마다 다른 네이버 대표이미지 틀
    //  내 PC: 가운데 띠 / 위쪽 머리띠 / 테두리 액자,  장 대표 PC: 이름표+수량 / 대각선 리본 / 좌우 나눔
    public static class Frames
    {
        public const string Plain = "기본(사진만)";
        public static readonly string[] Names = { Plain, "가운데 띠", "이름표+수량", "위쪽 머리띠", "테두리 액자", "대각선 리본", "좌우 나눔" };
        const int S = 1000;

        static PrivateFontCollection fonts;
        static FontFamily round, square, plainFont;
        static void LoadFonts()
        {
            if (fonts != null) return;
            fonts = new PrivateFontCollection();
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fonts");
            foreach (var f in new[] { "BlackHanSans-Regular.ttf", "Jua-Regular.ttf" })
                if (File.Exists(Path.Combine(dir, f))) fonts.AddFontFile(Path.Combine(dir, f));
            plainFont = new FontFamily("맑은 고딕");
            round = fonts.Families.FirstOrDefault(f => f.Name.Contains("Jua")) ?? plainFont;
            square = fonts.Families.FirstOrDefault(f => f.Name.Contains("Black Han") || f.Name.Contains("검은고딕")) ?? plainFont;
        }

        // ── 상품 오려 내기: 가장자리에서 이어진 흰 바탕을 지우고, 작은 조각(국기·로고)은 버림
        public static Bitmap Cutout(Bitmap src)
        {
            int w = src.Width, h = src.Height;
            var px = Pixels(src);
            var white = new bool[w * h];
            for (int i = 0; i < px.Length; i++) { int c = px[i]; int r = (c >> 16) & 255, g = (c >> 8) & 255, b = c & 255; white[i] = Math.Min(r, Math.Min(g, b)) >= 244; }
            var lab = new int[w * h];   // -1 = 바탕, 0 = 아직, 1.. = 조각 번호
            var q = new Queue<int>();
            Action<int> seed = i => { if (white[i] && lab[i] == 0) { lab[i] = -1; q.Enqueue(i); } };
            for (int x = 0; x < w; x++) { seed(x); seed((h - 1) * w + x); }
            for (int y = 0; y < h; y++) { seed(y * w); seed(y * w + w - 1); }
            while (q.Count > 0)
            {
                int i = q.Dequeue(), x = i % w, y = i / w;
                if (x > 0) seed(i - 1); if (x < w - 1) seed(i + 1); if (y > 0) seed(i - w); if (y < h - 1) seed(i + w);
            }
            int bgCount = lab.Count(v => v == -1);
            if (bgCount < w * h * 0.05) return new Bitmap(src);   // 흰 바탕이 아닌 사진은 그대로

            var area = new List<int> { 0 };
            for (int s = 0; s < lab.Length; s++)
            {
                if (lab[s] != 0) continue;
                int id = area.Count; area.Add(0); lab[s] = id; q.Enqueue(s);
                while (q.Count > 0)
                {
                    int i = q.Dequeue(), x = i % w, y = i / w; area[id]++;
                    foreach (int j in new[] { x > 0 ? i - 1 : -1, x < w - 1 ? i + 1 : -1, y > 0 ? i - w : -1, y < h - 1 ? i + w : -1 })
                        if (j >= 0 && lab[j] == 0) { lab[j] = id; q.Enqueue(j); }
                }
            }
            int max = area.Max();
            var keep = new HashSet<int>(Enumerable.Range(1, area.Count - 1).Where(k => area[k] >= Math.Max(400, max * 0.12)));
            // 조각마다 줄 단위로 왼끝~오른끝을 채움 (상자의 흰 테두리가 바탕과 붙어 지워지지 않게)
            var mask = new bool[w * h];
            int x0 = w, y0 = h, x1 = -1, y1 = -1;
            foreach (int k in keep)
            {
                for (int y = 0; y < h; y++)
                {
                    int lo = -1, hi = -1;
                    for (int x = 0; x < w; x++) if (lab[y * w + x] == k) { if (lo < 0) lo = x; hi = x; }
                    if (lo < 0) continue;
                    for (int x = lo; x <= hi; x++) mask[y * w + x] = true;
                    x0 = Math.Min(x0, lo); x1 = Math.Max(x1, hi); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
                }
            }
            if (x1 < 0) return new Bitmap(src);
            int cw = x1 - x0 + 1, ch = y1 - y0 + 1;
            var outPx = new int[cw * ch];
            for (int y = 0; y < ch; y++)
                for (int x = 0; x < cw; x++)
                {
                    int i = (y + y0) * w + x + x0;
                    outPx[y * cw + x] = mask[i] ? (px[i] | unchecked((int)0xFF000000)) : 0;
                }
            var bmp = new Bitmap(cw, ch, PixelFormat.Format32bppArgb);
            var d = bmp.LockBits(new Rectangle(0, 0, cw, ch), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            for (int y = 0; y < ch; y++) Marshal.Copy(outPx, y * cw, d.Scan0 + y * d.Stride, cw);
            bmp.UnlockBits(d);
            return bmp;
        }

        static int[] Pixels(Bitmap src)
        {
            int w = src.Width, h = src.Height;
            using (var b = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(b)) { g.Clear(Color.White); g.DrawImage(src, 0, 0, w, h); }
                var d = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                var px = new int[w * h];
                for (int y = 0; y < h; y++) Marshal.Copy(d.Scan0 + y * d.Stride, px, y * w, w);
                b.UnlockBits(d);
                return px;
            }
        }

        // 상품의 대표 색 (가장 많은 진한 색). 없으면 남색
        public static Color MainColor(Bitmap cut)
        {
            var px = Pixels(cut);
            var bins = new long[36, 4];
            for (int i = 0; i < px.Length; i += 3)
            {
                int c = px[i]; int r = (c >> 16) & 255, g = (c >> 8) & 255, b = c & 255;
                var col = Color.FromArgb(r, g, b);
                float sat = col.GetSaturation(), br = col.GetBrightness();
                if (sat < 0.3f || br < 0.15f || br > 0.85f) continue;
                int k = (int)(col.GetHue() / 10) % 36;
                bins[k, 0]++; bins[k, 1] += r; bins[k, 2] += g; bins[k, 3] += b;
            }
            int best = -1; long n = 0;
            for (int k = 0; k < 36; k++) if (bins[k, 0] > n) { n = bins[k, 0]; best = k; }
            if (best < 0 || n < 300) return Color.FromArgb(38, 56, 120);
            var m = Color.FromArgb((int)(bins[best, 1] / n), (int)(bins[best, 2] / n), (int)(bins[best, 3] / n));
            return Luma(m) > 150 ? Shade(m, 0.6f) : m;
        }

        static double Luma(Color c) { return 0.299 * c.R + 0.587 * c.G + 0.114 * c.B; }
        static Color Shade(Color c, float f) { return Color.FromArgb(Clamp(c.R * f), Clamp(c.G * f), Clamp(c.B * f)); }
        static int Clamp(float v) { return Math.Max(0, Math.Min(255, (int)v)); }
        static readonly Color Gold = Color.FromArgb(255, 200, 40), Navy = Color.FromArgb(28, 40, 84), Ink = Color.FromArgb(25, 25, 28);

        public static string Qty(int count) { return count + "개"; }

        // ── 1000×1000 대표이미지
        public static Bitmap Render(string style, Bitmap cut, FrameInfo info, int count)
        {
            LoadFonts();
            var bmp = new Bitmap(S, S, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                var acc = MainColor(cut);
                string qty = Qty(count);   // 쿠팡 대표이미지: 1개 2개 … 6개 (1+1 같은 표시 안 씀)
                switch (style)
                {
                    case "가운데 띠": CenterBand(g, cut, info, acc, count); break;
                    case "이름표+수량": TagAndQty(g, cut, info, acc, qty); break;
                    case "위쪽 머리띠": TopHeader(g, cut, info, acc, count); break;
                    case "테두리 액자": FrameBorder(g, cut, info, count, acc); break;
                    case "대각선 리본": Ribbon(g, cut, info, acc, count, qty); break;
                    case "좌우 나눔": Split(g, cut, info, count, acc); break;
                    default:   // 기본(사진만): 상품 사진 + 오른쪽 아래 수량
                        Product(g, cut, new RectangleF(50, 50, 820, 820), 0, true);
                        QtyBadge(g, new PointF(855, 860), 125, count, acc); break;
                }
            }
            return bmp;
        }

        // 내 #1: 가운데 가로 띠 + 아래 둥근 정보 막대
        static void CenterBand(Graphics g, Bitmap cut, FrameInfo f, Color acc, int count)
        {
            var chips = f.Chips.Take(3).ToList();
            Product(g, cut, new RectangleF(90, 50, 820, chips.Count > 0 ? 770 : 890), 0, true);
            float by = chips.Count > 0 ? 360 : 400;   // 띠는 가운데에
            var inner = new RectangleF(80, by + 16, 840, 168);
            if (!string.IsNullOrWhiteSpace(f.Head))   // 띠에 쓸 기능성 말이 없으면 띠를 그리지 않음
            {
                Fill(g, new RectangleF(60, by, 880, 200), Shade(acc, 1.15f));
                Fill(g, inner, Shade(acc, 0.55f));
            }
            var tbox = Inset(inner, 40, 28); tbox.Width -= 190;   // 수량 표시는 띠 오른쪽 끝에 (상품 위에 두면 상품을 가림)
            Text(g, f.Head, round, tbox, Color.White, Shade(acc, 0.3f), 6);   // 띠: 상품 종류 이름 (위 유산균, 100억 유산균)
            if (chips.Count > 0)
            {
                var bar = new RectangleF(100, 830, 800, 125);
                using (var p = Rounded(new RectangleF(bar.X + 4, bar.Y + 8, bar.Width, bar.Height), 62)) using (var b = new SolidBrush(Color.FromArgb(55, 0, 0, 0))) g.FillPath(b, p);
                using (var p = Rounded(bar, 62)) { g.FillPath(Brushes.White, p); using (var pen = new Pen(Color.FromArgb(225, 225, 232), 3)) g.DrawPath(pen, p); }
                float cw = (bar.Width - 60) / chips.Count;
                for (int i = 0; i < chips.Count; i++)
                {
                    var r = new RectangleF(bar.X + 30 + i * cw, bar.Y, cw, bar.Height);
                    Text(g, chips[i], round, Inset(r, 14, 34), Shade(acc, 0.7f), null, 0);
                    if (i > 0) using (var pen = new Pen(Color.FromArgb(210, 210, 220), 2) { DashStyle = DashStyle.Dot }) g.DrawLine(pen, r.X, bar.Y + 25, r.X, bar.Bottom - 25);
                }
            }
            QtyBadge(g, new PointF(825, by + 100), 122, count, acc);
        }

        // 장 대표 #1: 왼쪽 위 이름표 + 오른쪽 아래 수량
        static void TagAndQty(Graphics g, Bitmap cut, FrameInfo f, Color acc, string qty)
        {
            Product(g, cut, new RectangleF(40, 190, 900, 760), 0, true);
            var tag = new RectangleF(25, 22, 560, 280);
            using (var p = Rounded(new RectangleF(tag.X + 6, tag.Y + 10, tag.Width, tag.Height), 44)) using (var b = new SolidBrush(Color.FromArgb(60, 0, 0, 0))) g.FillPath(b, p);
            using (var p = Rounded(tag, 44)) using (var b = new SolidBrush(acc)) g.FillPath(b, p);
            string sub = f.Big != f.Head ? f.Big : string.Join(" · ", f.Chips.Take(2));
            Text(g, f.Head, square, new RectangleF(50, 40, 510, string.IsNullOrEmpty(sub) ? 240 : 140), Color.White, null, 0);
            if (!string.IsNullOrEmpty(sub)) Text(g, sub, square, new RectangleF(60, 200, 490, 80), Color.White, Ink, 7);
            QtyBadge(g, new PointF(835, 820), 140, int.Parse(qty.TrimEnd('개')), acc);
        }

        // 내 #2: 위쪽 머리띠 + 왼쪽 동그라미 특징
        static void TopHeader(Graphics g, Bitmap cut, FrameInfo f, Color acc, int count)
        {
            var dark = Shade(acc, 0.6f);
            Fill(g, new RectangleF(0, 0, S, 232), dark);
            Fill(g, new RectangleF(0, 232, S, 18), Gold);
            string sub = f.Big != f.Head ? f.Big : string.Join(" · ", f.Chips.Take(3));
            float tw = 720;   // 수량 표시는 머리띠 오른쪽에 (상품 위에 두면 상품을 가림)
            Text(g, f.Head, round, new RectangleF(50, 22, tw, string.IsNullOrEmpty(sub) ? 190 : 110), Color.White, null, 0);
            if (!string.IsNullOrEmpty(sub)) Text(g, sub, round, new RectangleF(70, 145, tw - 40, 62), Gold, null, 0);
            var chips = f.Chips.Take(3).ToList();
            float left = chips.Count > 0 ? 250 : 60;
            Product(g, cut, new RectangleF(left, 290, 990 - left, 660), 0, true);
            for (int i = 0; i < chips.Count; i++)
            {
                var c = new PointF(125, 370 + i * 200);
                using (var b = new SolidBrush(Gold)) g.FillEllipse(b, c.X - 94, c.Y - 94, 188, 188);
                using (var b = new SolidBrush(acc)) g.FillEllipse(b, c.X - 88, c.Y - 88, 176, 176);
                var two = TwoLines(chips[i]);
                if (two.Length == 1) Text(g, two[0], round, new RectangleF(c.X - 70, c.Y - 30, 140, 60), Color.White, null, 0);
                else { Text(g, two[0], round, new RectangleF(c.X - 70, c.Y - 52, 140, 48), Color.White, null, 0); Text(g, two[1], round, new RectangleF(c.X - 70, c.Y + 4, 140, 48), Color.White, null, 0); }
            }
            QtyBadge(g, new PointF(870, 130), 115, count, acc);
        }

        // 내 #3: 둥근 테두리 액자 + 아래 이름표 + 오른쪽 위 동그라미 스티커
        static void FrameBorder(Graphics g, Bitmap cut, FrameInfo f, int count, Color acc)
        {
            var Navy = acc;   // 테두리·글자·아래 이름표는 상품 포장색
            using (var p = Rounded(new RectangleF(18, 18, 964, 964), 60)) using (var pen = new Pen(Navy, 26)) g.DrawPath(pen, p);
            Product(g, cut, new RectangleF(90, 215, 820, 610), 0, true);
            var two = TwoLines(f.Head);
            Text(g, two[0], round, new RectangleF(60, 55, 330, 85), Navy, null, 0, StringAlignment.Near);
            if (two.Length > 1) Text(g, two[1], round, new RectangleF(60, 140, 330, 60), Navy, null, 0, StringAlignment.Near);
            QtyBadge(g, new PointF(835, 160), 125, count, acc);   // 스티커: 수량 (1개 … 6개)
            bool originShown = false;
            var words = f.Chips.Where(x => !(originShown && x.StartsWith(f.Origin))).Take(2).ToList();
            string tab = words.Count > 0 ? string.Join(" · ", words) : f.Big;
            var t = new RectangleF(150, 838, 700, 130);
            using (var p = Rounded(t, 42)) using (var b = new SolidBrush(Navy)) g.FillPath(b, p);
            Text(g, tab, round, Inset(t, 40, 30), Color.White, null, 0);
        }

        // 장 대표 #2: 오른쪽 위 대각선 리본 + 살짝 기울인 상품 + 아래 형광펜 문구
        static void Ribbon(Graphics g, Bitmap cut, FrameInfo f, Color acc, int count, string qty)
        {
            using (var b = new SolidBrush(QtyLook == 2 ? Ink : QtyLook == 1 ? acc : Reddish(acc) ? Shade(Gold, 0.95f) : QtyRed)) g.FillPolygon(b, new[] { new PointF(560, 0), new PointF(760, 0), new PointF(1000, 240), new PointF(1000, 440) });   // 수량 리본은 눈에 띄게 빨강
            using (var b = new SolidBrush(QtyLook == 2 ? Color.White : Gold))
            {
                g.FillPolygon(b, new[] { new PointF(560, 0), new PointF(582, 0), new PointF(1000, 418), new PointF(1000, 440) });
                g.FillPolygon(b, new[] { new PointF(738, 0), new PointF(760, 0), new PointF(1000, 240), new PointF(1000, 262) });
            }
            string rib = qty;
            var st = g.Save();
            g.TranslateTransform(835, 175); g.RotateTransform(45);   // 리본 가운데 줄 (y = x - 660)
            if (QtyLook == 2) Text(g, rib, plainFont, new RectangleF(-150, -56, 300, 112), Color.White, null, 0, StringAlignment.Center, FontStyle.Bold);   // 검은 리본 + 흰 굵은 고딕
            else Text(g, rib, square, new RectangleF(-150, -56, 300, 112), QtyLook != 1 && Reddish(acc) ? Color.FromArgb(120, 10, 20) : Color.White, QtyLook != 1 && Reddish(acc) ? Color.White : Color.FromArgb(120, 0, 10), 5);
            g.Restore(st);
            Text(g, f.Head, square, new RectangleF(40, 36, 480, 60), acc, null, 0, StringAlignment.Near);
            Product(g, cut, new RectangleF(70, 150, 780, 660), 6, true);
            string line = f.Big != f.Head ? f.Big : string.Join(" · ", f.Chips.Take(2));
            if (string.IsNullOrEmpty(line)) line = f.Head;
            var box = new RectangleF(60, 845, 880, 95);
            if (!string.IsNullOrWhiteSpace(line))
            {
                float w = TextWidth(g, line, square, box);
                using (var b = new SolidBrush(Color.FromArgb(255, 220, 90))) g.FillRectangle(b, 500 - w / 2 - 12, 915, w + 24, 28);
            }
            Text(g, line, square, box, Ink, null, 0);
        }

        // 장 대표 #3: 왼쪽 검정 면에 숫자를 크게 + 오른쪽 상품
        public static int SplitLook = 3;   // 좌우 나눔 왼쪽 면 (사용자 선택: 3 상품색 그라데이션). 0 검정, 1 상품색 진하게, 2 상품색 파스텔, 3 상품색 그라데이션, 4 흰 면 + 상품색 줄
        static Color Tint(Color c, float t) { return Color.FromArgb(Clamp(c.R + (255 - c.R) * t), Clamp(c.G + (255 - c.G) * t), Clamp(c.B + (255 - c.B) * t)); }
        static void Split(Graphics g, Bitmap cut, FrameInfo f, int count, Color acc)
        {
            Color panel = Color.FromArgb(22, 22, 26), line = Gold, big = Color.White, big2 = Gold, small = Color.FromArgb(200, 200, 210), small2 = Color.White, circ = Gold, circTxt = Ink, ring = panel;
            var dark = Shade(acc, 0.7f);
            switch (SplitLook)
            {
                case 1: panel = dark; small = Tint(acc, 0.75f); ring = panel; break;
                case 2: panel = Tint(acc, 0.86f); line = acc; big = Shade(acc, 0.55f); big2 = acc; small = Shade(acc, 0.6f); small2 = Shade(acc, 0.45f); circ = acc; circTxt = Color.White; ring = panel; break;
                case 3: panel = acc; small = Tint(acc, 0.8f); ring = dark; break;
                case 4: panel = Color.FromArgb(246, 246, 248); line = acc; big = Ink; big2 = acc; small = Color.FromArgb(110, 110, 120); small2 = Ink; circ = acc; circTxt = Color.White; ring = panel; break;
            }
            if (SplitLook == 3)
                using (var b = new LinearGradientBrush(new RectangleF(0, 0, 400, S), Shade(acc, 1.1f), Shade(acc, 0.5f), 90f)) g.FillRectangle(b, 0, 0, 400, S);
            else Fill(g, new RectangleF(0, 0, 400, S), panel);
            Fill(g, new RectangleF(400, 0, SplitLook == 4 ? 8 : 12, S), line);
            Product(g, cut, new RectangleF(440, 140, 540, 720), 0, true);
            var pairs = f.Pairs.Take(2).ToList();
            if (pairs.Count == 0) { var two = TwoLines(f.Head); pairs.Add(new[] { two[0], two.Length > 1 ? two[1] : "" }); }
            Text(g, pairs[0][0], square, new RectangleF(40, 80, 330, 140), big, null, 0, StringAlignment.Near);
            if (pairs[0][1] != "") Text(g, pairs[0][1], square, new RectangleF(44, 225, 320, 60), small, null, 0, StringAlignment.Near);
            if (pairs.Count > 1)
            {
                using (var pen = new Pen(line, 4)) g.DrawLine(pen, 44, 320, 300, 320);
                Text(g, pairs[1][0], square, new RectangleF(40, 350, 330, 150), big2, null, 0, StringAlignment.Near);
                if (pairs[1][1] != "") Text(g, pairs[1][1], square, new RectangleF(44, 505, 320, 70), small2, null, 0, StringAlignment.Near);
            }
            QtyBadge(g, new PointF(200, 705), 112, count, acc);
            var chips = f.Chips.Take(2).ToList();
            for (int i = 0; i < chips.Count; i++) Text(g, chips[i], square, new RectangleF(44, 840 + i * 55, 330, 46), small, null, 0, StringAlignment.Near);
        }

        // ── 그리기 도구
        static void Product(Graphics g, Bitmap cut, RectangleF area, float turn, bool shadow)
        {
            float s = Math.Min(area.Width / cut.Width, area.Height / cut.Height);
            if (turn != 0) s *= 0.92f;
            float w = cut.Width * s, h = cut.Height * s;
            float cx = area.X + area.Width / 2, bottom = area.Bottom - (area.Height - h) / 2 * 0.2f;
            var dst = new RectangleF(cx - w / 2, bottom - h, w, h);
            if (shadow)
                for (int i = 0; i < 8; i++)
                {
                    float sw = w * (0.95f - i * 0.03f), sh = 46 - i * 4;
                    using (var b = new SolidBrush(Color.FromArgb(9, 0, 0, 0))) g.FillEllipse(b, cx - sw / 2, bottom - sh / 2 + 6, sw, sh);
                }
            var st = g.Save();
            if (turn != 0) { g.TranslateTransform(cx, bottom - h / 2); g.RotateTransform(turn); g.TranslateTransform(-cx, -(bottom - h / 2)); }
            g.DrawImage(cut, dst);
            g.Restore(st);
        }

        static void Fill(Graphics g, RectangleF r, Color c) { using (var b = new SolidBrush(c)) g.FillRectangle(b, r); }
        static RectangleF Inset(RectangleF r, float dx, float dy) { return new RectangleF(r.X + dx, r.Y + dy, r.Width - 2 * dx, r.Height - 2 * dy); }

        static void Circle(Graphics g, PointF c, float r, Color fill, Color ring, string text, FontFamily ff, Color textColor)
        {
            using (var b = new SolidBrush(Color.FromArgb(60, 0, 0, 0))) g.FillEllipse(b, c.X - r + 4, c.Y - r + 8, 2 * r, 2 * r);
            using (var b = new SolidBrush(ring)) g.FillEllipse(b, c.X - r - 6, c.Y - r - 6, 2 * r + 12, 2 * r + 12);
            using (var b = new SolidBrush(fill)) g.FillEllipse(b, c.X - r, c.Y - r, 2 * r, 2 * r);
            Text(g, text, ff, new RectangleF(c.X - r * 0.72f, c.Y - r * 0.45f, r * 1.44f, r * 0.9f), textColor, null, 0);
        }

        // 수량 스티커: 눈에 띄게 크게 (빨강 + 흰 테두리 + 그림자, 숫자는 크게 "개"는 작게). 상품이 빨간 계열이면 노랑
        static readonly Color QtyRed = Color.FromArgb(232, 30, 44);
        static bool Reddish(Color c) { float h = c.GetHue(); return c.GetSaturation() > 0.35f && (h < 22 || h > 330); }
        public static int QtyFont = 0;   // 흰 원 스티커 글꼴: 0 맑은 고딕 굵게, 1 둥근 글꼴
        public static int QtyLook = 2;   // 0 빨강(빨간 상품은 노랑), 1 상품색 + 금색 테, 2 흰 원 + 검은 테 + 굵은 검은 글자
        static void QtyBadge(Graphics g, PointF c, float r, int count, Color acc)
        {
            if (QtyLook == 2)   // 흰 원 + 두꺼운 검은 테 + 굵은 검은 글자 (맑은 고딕 굵게, 덧그리기 없음)
            {
                using (var b = new SolidBrush(Color.FromArgb(70, 0, 0, 0))) g.FillEllipse(b, c.X - r + 6, c.Y - r + 12, 2 * r + 4, 2 * r + 4);
                using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, c.X - r - 4, c.Y - r - 4, 2 * r + 8, 2 * r + 8);
                using (var pen = new Pen(Ink, r * 0.11f)) g.DrawEllipse(pen, c.X - r + r * 0.05f, c.Y - r + r * 0.05f, 2 * r - r * 0.1f, 2 * r - r * 0.1f);
                string n2 = count.ToString();
                // 글자: 쿠팡 목록에서 흔히 보는 굵은 고딕 (검은고딕처럼 뭉툭하지 않게, 덧그리기 없이)
                var qf = QtyFont == 1 ? round : plainFont; var qs = QtyFont == 1 ? FontStyle.Regular : FontStyle.Bold;
                Text(g, n2, qf, new RectangleF(c.X - r * 0.74f, c.Y - r * 0.6f, r * 0.94f, r * 1.2f), Ink, null, 0, StringAlignment.Far, qs);
                Text(g, "개", qf, new RectangleF(c.X + r * 0.24f, c.Y - r * 0.08f, r * 0.56f, r * 0.58f), Ink, null, 0, StringAlignment.Near, qs);
                return;
            }
            bool red = !Reddish(acc);
            Color fill = red ? QtyRed : Gold, txt = red ? Color.White : Color.FromArgb(120, 10, 20), edge = red ? Color.FromArgb(120, 0, 10) : Color.White;
            if (QtyLook == 1) { fill = Shade(acc, 0.9f); txt = Color.White; edge = Shade(acc, 0.4f); }
            using (var b = new SolidBrush(Color.FromArgb(80, 0, 0, 0))) g.FillEllipse(b, c.X - r + 6, c.Y - r + 12, 2 * r + 4, 2 * r + 4);
            using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, c.X - r - 10, c.Y - r - 10, 2 * r + 20, 2 * r + 20);
            using (var b = new LinearGradientBrush(new RectangleF(c.X - r, c.Y - r, 2 * r, 2 * r), Tint(fill, 0.18f), Shade(fill, 0.82f), 90f)) g.FillEllipse(b, c.X - r, c.Y - r, 2 * r, 2 * r);
            if (QtyLook == 1) using (var pen = new Pen(Gold, 9)) g.DrawEllipse(pen, c.X - r + 4, c.Y - r + 4, 2 * r - 8, 2 * r - 8);
            else using (var pen = new Pen(Color.FromArgb(90, 255, 255, 255), 3)) g.DrawEllipse(pen, c.X - r + 9, c.Y - r + 9, 2 * r - 18, 2 * r - 18);
            string n = count.ToString();
            var nb = new RectangleF(c.X - r * 0.78f, c.Y - r * 0.62f, r * 1.0f, r * 1.24f);   // 숫자
            var ub = new RectangleF(c.X + r * 0.18f, c.Y - r * 0.08f, r * 0.62f, r * 0.62f);  // 개
            if (n.Length > 1) { nb = new RectangleF(c.X - r * 0.85f, c.Y - r * 0.5f, r * 1.15f, r * 1.0f); }
            Text(g, n, square, nb, txt, edge, r * 0.07f, StringAlignment.Far);
            Text(g, "개", square, ub, txt, edge, r * 0.05f, StringAlignment.Near);
        }

        static string[] TwoLines(string t)
        {
            t = (t ?? "").Trim();
            int sp = t.IndexOf(' ');
            if (sp > 0) return new[] { t.Substring(0, sp), t.Substring(sp + 1).Trim() };
            return new[] { t };
        }

        static GraphicsPath TextPath(string text, FontFamily ff, float size, FontStyle fs)
        {
            var p = new GraphicsPath();
            p.AddString(text ?? "", ff, (int)fs, size, new PointF(0, 0), StringFormat.GenericTypographic);
            return p;
        }

        static float FitSize(string text, FontFamily ff, RectangleF box, FontStyle fs)
        {
            float size = box.Height * 1.25f;
            for (; size > 8; size *= 0.95f)
                using (var p = TextPath(text, ff, size, fs))
                {
                    var b = p.GetBounds();
                    if (b.Width <= box.Width && b.Height <= box.Height) break;
                }
            return size;
        }

        static float TextWidth(Graphics g, string text, FontFamily ff, RectangleF box)
        {
            using (var p = TextPath(text, ff, FitSize(text, ff, box, FontStyle.Regular), FontStyle.Regular)) return p.GetBounds().Width;
        }

        // 상자 안에 꽉 차게 (가운데 또는 왼쪽 맞춤), 필요하면 테두리
        static void Text(Graphics g, string text, FontFamily ff, RectangleF box, Color fill, Color? outline, float outlineW,
                         StringAlignment align = StringAlignment.Center, FontStyle fs = FontStyle.Regular)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            float size = FitSize(text, ff, box, fs);
            using (var p = TextPath(text, ff, size, fs))
            {
                var b = p.GetBounds();
                float x = align == StringAlignment.Near ? box.X - b.X : box.X + (box.Width - b.Width) / 2 - b.X;
                float y = box.Y + (box.Height - b.Height) / 2 - b.Y;
                using (var m = new Matrix()) { m.Translate(x, y); p.Transform(m); }
                if (outline.HasValue && outlineW > 0)
                    using (var pen = new Pen(outline.Value, outlineW * 2) { LineJoin = LineJoin.Round }) g.DrawPath(pen, p);
                using (var br = new SolidBrush(fill)) g.FillPath(br, p);
            }
        }

        static GraphicsPath Rounded(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Max(1, Math.Min(rad * 2, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
