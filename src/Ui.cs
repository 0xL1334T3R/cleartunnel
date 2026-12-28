using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace ClearTunnel
{
    // Các control tự vẽ (GDI+ có khử răng cưa) cho giao diện tối kiểu dashboard.
    static class Gfx
    {
        // Phần tự vẽ dùng toạ độ gốc 96 DPI rồi phóng cả khung vẽ theo Theme.S, nên phông ở đây tính bằng pixel gốc.
        static Font Px(string name, float pt) { return new Font(name, pt * 96f / 72f, GraphicsUnit.Pixel); }
        public static readonly Font Semi = Px("Segoe UI Semibold", 10.5f);
        public static readonly Font Big = Px("Segoe UI Semibold", 21f);
        public static readonly Font Small = Px("Segoe UI", 8.5f);
        public static readonly Font Icon = Px("Segoe MDL2 Assets", 12f);
        public static readonly Font IconBig = Px("Segoe MDL2 Assets", 15f);
        public static readonly Font Body = Px("Segoe UI", 9.5f);
        public static readonly Font Bold = Px("Segoe UI Semibold", 9.5f);

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void Setup(Graphics g)
        {
            g.ScaleTransform(Theme.S, Theme.S);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        }

        public static void Text(Graphics g, string s, Font f, Color c, RectangleF r, StringAlignment h, StringAlignment v)
        {
            if (string.IsNullOrEmpty(s)) return;
            using (var sf = new StringFormat(StringFormat.GenericDefault))
            using (var br = new SolidBrush(c))
            {
                sf.Alignment = h; sf.LineAlignment = v;
                sf.Trimming = StringTrimming.EllipsisCharacter;
                sf.FormatFlags = StringFormatFlags.NoWrap;
                g.DrawString(s, f, br, r, sf);
            }
        }

        public static void FillRound(Graphics g, RectangleF r, float rad, Color fill, Color? border)
        {
            using (var p = Round(r, rad))
            {
                using (var b = new SolidBrush(fill)) g.FillPath(b, p);
                if (border.HasValue) using (var pen = new Pen(border.Value)) g.DrawPath(pen, p);
            }
        }

        public static Color Mix(Color a, Color b, double t)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }
    }

    class Surface : Control
    {
        public Surface()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected Color Under { get { return Parent != null ? Parent.BackColor : Theme.Bg; } }
        // Kích thước theo toạ độ gốc (dùng khi vẽ).
        protected float W { get { return Width / Theme.S; } }
        protected float H { get { return Height / Theme.S; } }
    }

    // Thẻ bo góc có tiêu đề.
    class Card : Surface
    {
        public string Title = "";
        public Card() { BackColor = Theme.Card; }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Under);
            Gfx.Setup(g);
            Gfx.FillRound(g, new RectangleF(0.5f, 0.5f, W - 2, H - 2), 12, Theme.Card, Theme.Line);
            if (Title.Length > 0) Gfx.Text(g, Title, Gfx.Semi, Theme.Text, new RectangleF(18, 14, W - 36, 22), StringAlignment.Near, StringAlignment.Center);
            PaintBody(g);
        }

        protected virtual void PaintBody(Graphics g) { }
    }

    class StatCard : Card
    {
        public string Value = "0", Sub = "", Glyph = "";

        protected override void PaintBody(Graphics g)
        {
            if (Glyph.Length > 0) Gfx.Text(g, Glyph, Gfx.Icon, Theme.Muted, new RectangleF(W - 44, 12, 28, 24), StringAlignment.Far, StringAlignment.Center);
            Gfx.Text(g, Value, Gfx.Big, Theme.Text, new RectangleF(18, 36, W - 30, 36), StringAlignment.Near, StringAlignment.Center);
            Gfx.Text(g, Sub, Gfx.Small, Theme.Muted, new RectangleF(18, H - 28, W - 30, 18), StringAlignment.Near, StringAlignment.Center);
        }

        public void Set(string value, string sub)
        {
            if (value == Value && sub == Sub) return;
            Value = value; Sub = sub; Invalidate();
        }
    }

    // Nút chọn nhanh dạng viên thuốc.
    class SegBar : Surface
    {
        public string[] Items = new string[0];
        int _sel;
        int _hover = -1;
        readonly List<Rectangle> _rects = new List<Rectangle>();
        public event EventHandler SelectedChanged;

        public SegBar() { Height = Theme.D(34); Cursor = Cursors.Hand; BackColor = Theme.Card; }

        public int Selected
        {
            get { return _sel; }
            set { if (_sel != value) { _sel = value; Invalidate(); } }
        }

        public int PreferredWidth { get { return (int)Math.Ceiling(LogicalWidth * Theme.S); } }

        int LogicalWidth
        {
            get
            {
                int w = 6;
                foreach (string s in Items) w += TextRenderer.MeasureText(s, Gfx.Body).Width + 28;
                return w;
            }
        }

        void Measure()
        {
            _rects.Clear();
            int x = 3;
            foreach (string s in Items)
            {
                int w = TextRenderer.MeasureText(s, Gfx.Body).Width + 28;
                _rects.Add(new Rectangle(x, 3, w, (int)H - 6));
                x += w;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Under);
            Gfx.Setup(g);
            Measure();
            Gfx.FillRound(g, new RectangleF(0, 0, Math.Min(W - 1, LogicalWidth), H - 1), 9, Theme.Input, Theme.Line);
            for (int i = 0; i < Items.Length; i++)
            {
                var r = _rects[i];
                bool on = i == _sel;
                if (on) Gfx.FillRound(g, r, 7, Theme.Selected, null);
                else if (i == _hover) Gfx.FillRound(g, r, 7, Theme.Hover, null);
                Gfx.Text(g, Items[i], Gfx.Body, on ? Color.White : Theme.Muted, r, StringAlignment.Center, StringAlignment.Center);
            }
        }

        int Hit(Point p)
        {
            p = new Point((int)(p.X / Theme.S), (int)(p.Y / Theme.S));
            for (int i = 0; i < _rects.Count; i++) if (_rects[i].Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = Hit(e.Location);
            if (h != _hover) { _hover = h; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { _hover = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            int h = Hit(e.Location);
            if (h >= 0 && h != _sel)
            {
                _sel = h; Invalidate();
                if (SelectedChanged != null) SelectedChanged(this, EventArgs.Empty);
            }
            base.OnMouseClick(e);
        }
    }

    // Nút bo góc. Kế thừa Button để giữ Click/PerformClick/Enabled.
    sealed class RBtn : Button
    {
        public enum Kinds { Secondary, Accent, Danger }
        public Kinds Kind = Kinds.Secondary;
        bool _hover, _down;

        public RBtn()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            Height = Theme.D(34);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Bg);
            Gfx.Setup(g);
            Color fill, fg, border = Theme.Line;
            switch (Kind)
            {
                case Kinds.Accent: fill = Theme.Accent; fg = Color.FromArgb(4, 32, 29); break;
                case Kinds.Danger: fill = Color.FromArgb(200, 60, 60); fg = Color.White; break;
                default: fill = Theme.Input; fg = Theme.Text; break;
            }
            if (!Enabled) { fill = Gfx.Mix(fill, Theme.Card, 0.6); fg = Theme.Muted; }
            else if (_down) fill = Gfx.Mix(fill, Color.Black, 0.18);
            else if (_hover) fill = Kind == Kinds.Secondary ? Theme.Selected : Gfx.Mix(fill, Color.White, 0.10);
            float W = Width / Theme.S, H = Height / Theme.S;
            Gfx.FillRound(g, new RectangleF(0.5f, 0.5f, W - 2, H - 2), 8, fill, Kind == Kinds.Secondary ? (Color?)border : null);
            Gfx.Text(g, Text, Gfx.Bold, fg, new RectangleF(6, 0, W - 12, H), StringAlignment.Center, StringAlignment.Center);
        }
    }

    // Mục điều hướng ở thanh bên.
    sealed class NavItem : Surface
    {
        public string Glyph = "", Label = "";
        bool _sel, _hover;
        public NavItem() { Height = Theme.D(40); Cursor = Cursors.Hand; BackColor = Theme.Side; }
        public bool Selected { get { return _sel; } set { if (_sel != value) { _sel = value; Invalidate(); } } }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Under);
            Gfx.Setup(g);
            if (_sel) Gfx.FillRound(g, new RectangleF(0, 0, W - 1, H - 1), 9, Theme.Selected, null);
            else if (_hover) Gfx.FillRound(g, new RectangleF(0, 0, W - 1, H - 1), 9, Theme.Hover, null);
            Color c = _sel ? Color.White : Theme.Muted;
            Gfx.Text(g, Glyph, Gfx.Icon, _sel ? Theme.Accent : c, new RectangleF(12, 0, 28, H), StringAlignment.Center, StringAlignment.Center);
            Gfx.Text(g, Label, Gfx.Body, c, new RectangleF(46, 0, W - 50, H), StringAlignment.Near, StringAlignment.Center);
        }
    }

    sealed class Logo : Surface
    {
        public Logo() { Height = Theme.D(44); BackColor = Theme.Side; }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Under);
            Gfx.Setup(g);
            Gfx.FillRound(g, new RectangleF(2, 4, 34, 34), 9, Theme.Accent, null);
            Gfx.Text(g, "", Gfx.IconBig, Color.FromArgb(4, 32, 29), new RectangleF(2, 4, 34, 34), StringAlignment.Center, StringAlignment.Center);
            Gfx.Text(g, "ClearTunnel", Gfx.Semi, Theme.Text, new RectangleF(46, 2, W - 50, 22), StringAlignment.Near, StringAlignment.Center);
            Gfx.Text(g, L.T("Chống DPI • 2.3"), Gfx.Small, Theme.Muted, new RectangleF(46, 22, W - 50, 18), StringAlignment.Near, StringAlignment.Center);
        }
    }

    // Thẻ trạng thái ở đáy thanh bên (chứa nút bật/tắt).
    sealed class StatusCard : Card
    {
        public bool On;
        public string Detail = "";

        protected override void PaintBody(Graphics g)
        {
            Color c = On ? Theme.Accent : Theme.Muted;
            using (var b = new SolidBrush(c)) g.FillEllipse(b, 18, 21, 10, 10);
            if (On) using (var p = new Pen(Color.FromArgb(70, c), 3)) g.DrawEllipse(p, 15, 18, 16, 16);
            Gfx.Text(g, On ? L.T("Đang bảo vệ") : L.T("Đã tắt"), Gfx.Semi, Theme.Text, new RectangleF(38, 14, W - 50, 24), StringAlignment.Near, StringAlignment.Center);
            Gfx.Text(g, Detail, Gfx.Small, Theme.Muted, new RectangleF(18, 42, W - 30, 18), StringAlignment.Near, StringAlignment.Center);
        }
    }

    // Danh sách trang đã học.
    sealed class SitesList : Card
    {
        public List<KeyValuePair<string, int>> Items = new List<KeyValuePair<string, int>>();
        public string Empty = "";
        public int Reserved = 56;   // chỗ chừa cho nút ở đáy

        protected override void PaintBody(Graphics g)
        {
            Gfx.Text(g, Items.Count.ToString(), Gfx.Small, Theme.Muted, new RectangleF(W - 70, 14, 52, 22), StringAlignment.Far, StringAlignment.Center);
            int top = 46, rowH = 34;
            if (Items.Count == 0)
            {
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                using (var br = new SolidBrush(Theme.Muted))
                    g.DrawString(Empty, Gfx.Body, br, new RectangleF(24, top, W - 48, H - top - Reserved), sf);
                return;
            }
            int rows = Math.Max(0, ((int)H - top - Reserved) / rowH);
            using (var line = new Pen(Theme.Line))
            {
                for (int i = 0; i < rows && i < Items.Count; i++)
                {
                    int y = top + i * rowH;
                    if (i > 0) g.DrawLine(line, 18, y, W - 18, y);
                    bool direct = Items[i].Value == 4;
                    string label = direct ? L.T("Đi thẳng") : Config.ModeShortName(Items[i].Value);
                    var f = Gfx.Body;
                    int cw = TextRenderer.MeasureText(label, Gfx.Small).Width + 18;
                    var chip = new RectangleF(W - 18 - cw, y + 6, cw, 22);
                    Gfx.FillRound(g, chip, 11, direct ? Color.FromArgb(18, 58, 52) : Theme.Input, null);
                    Gfx.Text(g, label, Gfx.Small, direct ? Color.FromArgb(94, 234, 212) : Color.FromArgb(205, 210, 220), chip, StringAlignment.Center, StringAlignment.Center);
                    Gfx.Text(g, Items[i].Key, f, Theme.Text, new RectangleF(18, y, W - 36 - cw - 8, rowH), StringAlignment.Near, StringAlignment.Center);
                }
            }
            if (rows < Items.Count)
                Gfx.Text(g, "+" + (Items.Count - rows) + L.T(" trang nữa"), Gfx.Small, Theme.Muted, new RectangleF(18, top + rows * rowH, W - 36, 18), StringAlignment.Near, StringAlignment.Center);
        }
    }

    // Biểu đồ vùng mượt: tốc độ tải xuống / tải lên theo thời gian.
    sealed class AreaChart : Card
    {
        public const int Capacity = 600;                 // 600 mẫu x 0,5 giây = 5 phút
        public readonly SegBar Range = new SegBar();
        readonly List<float> _down = new List<float>(), _up = new List<float>();
        public int Samples = 60;                         // số mẫu đang hiển thị

        public AreaChart()
        {
            Title = L.T("Lưu lượng");
            Range.Items = new[] { L.T("30 giây"), L.T("2 phút"), L.T("5 phút") };
            Range.Height = Theme.D(30);
            Range.SelectedChanged += delegate
            {
                Samples = Range.Selected == 0 ? 60 : Range.Selected == 1 ? 240 : 600;
                Invalidate();
            };
            Controls.Add(Range);
            Layout += delegate { Range.Width = Range.PreferredWidth + 2; Range.Location = new Point(Width - Theme.D(18) - Range.Width, Theme.D(10)); };
        }

        public float LastDown { get { return _down.Count > 0 ? _down[_down.Count - 1] : 0; } }
        public float LastUp { get { return _up.Count > 0 ? _up[_up.Count - 1] : 0; } }

        public void Add(float down, float up)
        {
            _down.Add(down); _up.Add(up);
            if (_down.Count > Capacity) { _down.RemoveAt(0); _up.RemoveAt(0); }
            Invalidate();
        }

        float[] Window(List<float> src)
        {
            var w = new float[Samples];
            int n = Math.Min(Samples, src.Count);
            for (int i = 0; i < n; i++) w[Samples - n + i] = src[src.Count - n + i];
            // làm mượt nhẹ (trung bình trượt 3 điểm) cho đường cong đẹp
            var s = new float[Samples];
            for (int i = 0; i < Samples; i++)
            {
                float a = w[Math.Max(0, i - 1)], b = w[i], c = w[Math.Min(Samples - 1, i + 1)];
                s[i] = (a + 2 * b + c) / 4f;
            }
            return s;
        }

        static float NiceMax(float v)
        {
            if (v < 10240) return 10240;
            double p = Math.Pow(10, Math.Floor(Math.Log10(v)));
            double m = v / p;
            double step = m <= 1 ? 1 : m <= 2 ? 2 : m <= 5 ? 5 : 10;
            return (float)(step * p);
        }

        static string Speed(float b) { return Stats.FormatBytes((long)b) + "/s"; }

        protected override void PaintBody(Graphics g)
        {
            Gfx.Text(g, "↓ " + Speed(LastDown) + "     ↑ " + Speed(LastUp), Gfx.Small, Theme.Muted, new RectangleF(18, 36, W - 200, 18), StringAlignment.Near, StringAlignment.Center);
            var plot = new Rectangle(76, 66, Math.Max(40, (int)W - 76 - 22), Math.Max(40, (int)H - 66 - 34));
            var down = Window(_down); var up = Window(_up);
            float max = 0;
            for (int i = 0; i < Samples; i++) max = Math.Max(max, Math.Max(down[i], up[i]));
            max = NiceMax(max);

            using (var grid = new Pen(Color.FromArgb(34, 255, 255, 255)))
            {
                for (int i = 0; i <= 3; i++)
                {
                    int y = plot.Bottom - (int)(plot.Height * i / 3.0);
                    g.DrawLine(grid, plot.Left, y, plot.Right, y);
                    Gfx.Text(g, Stats.FormatBytes((long)(max * i / 3)) + "/s", Gfx.Small, Theme.Muted, new RectangleF(4, y - 9, 68, 18), StringAlignment.Far, StringAlignment.Center);
                }
            }

            DrawSeries(g, plot, up, max, Color.FromArgb(190, 196, 208), 60);
            DrawSeries(g, plot, down, max, Theme.Accent, 120);

            // nhãn thời gian
            string[] marks = Samples == 60 ? new[] { L.T("30 giây trước"), "20", "10", L.T("Bây giờ") }
                           : Samples == 240 ? new[] { L.T("2 phút trước"), L.T("1 phút 20"), L.T("40 giây"), L.T("Bây giờ") }
                           : new[] { L.T("5 phút trước"), L.T("3 phút 20"), L.T("1 phút 40"), L.T("Bây giờ") };
            for (int i = 0; i < 4; i++)
            {
                float x = plot.Left + plot.Width * i / 3f;
                var r = new RectangleF(x - 50, plot.Bottom + 8, 100, 18);
                if (i == 0) r.X = plot.Left - 4; if (i == 3) r.X = plot.Right - 96;
                Gfx.Text(g, marks[i], Gfx.Small, Theme.Muted, r, i == 0 ? StringAlignment.Near : i == 3 ? StringAlignment.Far : StringAlignment.Center, StringAlignment.Center);
            }
        }

        void DrawSeries(Graphics g, Rectangle plot, float[] data, float max, Color color, int alpha)
        {
            int n = data.Length;
            var pts = new PointF[n];
            for (int i = 0; i < n; i++)
            {
                float x = plot.Left + plot.Width * i / (float)(n - 1);
                float y = plot.Bottom - Math.Min(1f, data[i] / max) * plot.Height * 0.94f;
                pts[i] = new PointF(x, y);
            }
            var state = g.Save();
            g.SetClip(plot);
            using (var path = new GraphicsPath())
            {
                path.AddCurve(pts, 0.35f);
                var fillPath = (GraphicsPath)path.Clone();
                fillPath.AddLine(pts[n - 1].X, plot.Bottom + 4, pts[0].X, plot.Bottom + 4);
                fillPath.CloseFigure();
                using (var br = new LinearGradientBrush(new Rectangle(plot.Left, plot.Top, plot.Width, plot.Height + 1), Color.FromArgb(alpha, color), Color.FromArgb(0, color), 90f))
                    g.FillPath(br, fillPath);
                fillPath.Dispose();
                using (var pen = new Pen(color, 2f) { LineJoin = LineJoin.Round })
                    g.DrawPath(pen, path);
            }
            g.Restore(state);
        }
    }
}
