using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

namespace ClearTunnel
{
    static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(12, 13, 16);
        public static readonly Color Side = Color.FromArgb(17, 18, 22);
        public static readonly Color Card = Color.FromArgb(22, 24, 29);
        public static readonly Color Input = Color.FromArgb(32, 35, 42);
        public static readonly Color Line = Color.FromArgb(42, 45, 53);
        public static readonly Color Hover = Color.FromArgb(28, 30, 36);
        public static readonly Color Selected = Color.FromArgb(46, 50, 60);
        public static readonly Color Text = Color.FromArgb(232, 236, 243);
        public static readonly Color Muted = Color.FromArgb(140, 150, 168);
        public static readonly Color Accent = Color.FromArgb(20, 184, 166);
        public static readonly Color Danger = Color.FromArgb(239, 68, 68);
        public static readonly Color Warn = Color.FromArgb(245, 158, 11);
        // Hệ số phóng to của Windows (125% → 1.25). Mọi kích thước viết theo gốc 96 DPI rồi nhân với hệ số này.
        public static readonly float S = DetectScale();
        public static int D(int v) { return (int)Math.Round(v * S); }
        public static Font F(string name, float pt) { return new Font(name, pt * 96f / 72f * S, GraphicsUnit.Pixel); }

        static float DetectScale()
        {
            float forced;   // CLEARTUNNEL_SCALE=1.5: xem thử giao diện ở mức phóng to khác
            if (float.TryParse(Environment.GetEnvironmentVariable("CLEARTUNNEL_SCALE"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out forced) && forced >= 1 && forced <= 3) return forced;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) return Math.Max(1f, g.DpiX / 96f);
        }

        public static readonly Font Body = F("Segoe UI", 9.5f);
        public static readonly Font Bold = F("Segoe UI Semibold", 9.5f);
        public static readonly Font Mono = F("Consolas", 9f);

        public static Icon LoadIcon(string name)
        {
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
                    if (s != null) return new Icon(s, SystemInformation.SmallIconSize);
            }
            catch { }
            return SystemIcons.Shield;
        }
    }

    public sealed class MainForm : Form
    {
        readonly TunnelService _svc;
        readonly ConcurrentQueue<LogEntry> _pendingLogs = new ConcurrentQueue<LogEntry>();
        bool _loading;

        Panel _dash, _settings, _logs, _side;
        NavItem _navDash, _navSet, _navLog;
        Logo _logo;
        StatusCard _statusCard;
        RBtn _toggle, _test, _clear, _reset;
        StatCard _c1, _c2, _c3, _c4;
        AreaChart _chart;
        SitesList _sites;
        Card _modeCard;
        SegBar _modeBar;
        Label _status, _sub, _saved, _probeLabel, _modeDesc, _hint;
        ComboBox _mode, _doh, _logFilter;
        NumericUpDown _chunk, _delay, _port, _timeout;
        ComboBox _lang;
        string _langOld;
        public Action RestartRequested;
        CheckBox _autoDoh, _httpDesync, _mixCase, _enableDoh, _fallback, _ipv6, _autoProxy, _autostart, _startMin, _tray, _lan, _blockPrivate, _verbose;
        TextBox _dohUrl, _user, _pass, _bypass, _logBox;
        Timer _timer;
        long _lastDown, _lastUp;
        readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        long _lastTick;

        static readonly string[] ModeNames =
        {
            L.T("Tách SNI (TCP)"),
            L.T("Chia bản ghi TLS (cố định)"),
            L.T("Chia nhỏ nhiều mảnh (kiểu GreenTunnel)"),
            L.T("Tách byte đầu (nhẹ nhất)"),
            L.T("Tắt — chỉ dùng DNS mã hoá"),
            L.T("Tự động — tự dò theo từng trang (khuyên dùng)"),
            L.T("Phân mảnh sâu — nhiều bản ghi TLS nhỏ, cắt đôi SNI"),
            L.T("Đảo thứ tự — mảnh đầu gửi TTL thấp (thử nghiệm)"),
            L.T("Byte khẩn — chèn byte OOB giữa tên miền (thử nghiệm)")
        };

        public MainForm(TunnelService svc, bool startHidden)
        {
            _svc = svc;
            Text = "ClearTunnel";
            Icon = Theme.LoadIcon("app.ico");
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.Body;
            AutoScaleMode = AutoScaleMode.None;   // tự phóng to bằng Theme.D, không để WinForms phóng thêm lần nữa
            Rectangle work = Screen.PrimaryScreen.WorkingArea;
            ClientSize = new Size(Math.Min(Theme.D(1120), work.Width - 16), Math.Min(Theme.D(740), work.Height - Theme.D(40)));
            MinimumSize = new Size(Math.Min(Theme.D(1000), work.Width), Math.Min(Theme.D(700), work.Height));
            StartPosition = FormStartPosition.CenterScreen;

            BuildLayout();
            LoadConfig();
            _svc.StateChanged += () => { if (IsHandleCreated) BeginInvoke(new Action(RefreshState)); };
            Log.Added += e => _pendingLogs.Enqueue(e);
            foreach (var e in Log.Recent()) _pendingLogs.Enqueue(e);

            _timer = new Timer { Interval = 500 };
            _timer.Tick += (s, e) => { RefreshStats(); FlushLogs(); };
            _timer.Start();
            ShowPanel(_dash, _navDash);
        }

        // ---------------- Bố cục ----------------

        static readonly int[] ModeOrder = { 5, 1, 0, 2, 6, 3, 4 };
        static readonly string[] ModeChips = { L.T("Tự động"), L.T("Chia bản ghi TLS"), L.T("Tách SNI"), L.T("Chia nhỏ"), L.T("Phân mảnh sâu"), L.T("Tách byte đầu"), L.T("Tắt") };
        static readonly string[] ModeDesc =
        {
            L.T("Tách SNI: cắt gói TCP trước và giữa tên miền (SNI)."),
            L.T("Tách ClientHello thành 2 bản ghi TLS: mạnh, hợp với Steam."),
            L.T("Chia phần đầu thành nhiều mảnh nhỏ (kiểu GreenTunnel)."),
            L.T("Gửi 1 byte trước, phần còn lại sau: nhẹ nhất."),
            L.T("Không tách gói, chỉ dùng DNS mã hoá."),
            L.T("Tự thử từng cách cho mỗi trang và nhớ lại cách chạy được."),
            L.T("Nhiều bản ghi TLS nhỏ, SNI bị cắt đôi: hợp khi nhà mạng ghép được 2 mảnh."),
            L.T("Gửi nửa sau tên miền trước, nửa đầu được gửi lại sau (thử nghiệm)."),
            L.T("Chèn một byte khẩn giữa tên miền để đánh lừa hộp lọc (thử nghiệm).")
        };

        void BuildLayout()
        {
            _side = new Panel { Dock = DockStyle.Left, Width = Theme.D(224), BackColor = Theme.Side };
            _logo = new Logo { Location = new Point(Theme.D(16), Theme.D(20)), Size = new Size(Theme.D(192), Theme.D(44)) };
            _navDash = Nav("\uE80F", L.T("Tổng quan"), 84);
            _navSet = Nav("\uE713", L.T("Cài đặt"), 128);
            _navLog = Nav("\uE8A5", L.T("Nhật ký"), 172);
            _statusCard = new StatusCard();
            _toggle = new RBtn();
            _toggle.Click += (s, e) => Toggle();
            _statusCard.Controls.Add(_toggle);
            _side.Controls.AddRange(new Control[] { _logo, _navDash, _navSet, _navLog, _statusCard });
            _side.Resize += (s, e) => LayoutSide();
            _navDash.Click += (s, e) => ShowPanel(_dash, _navDash);
            _navSet.Click += (s, e) => ShowPanel(_settings, _navSet);
            _navLog.Click += (s, e) => ShowPanel(_logs, _navLog);

            _dash = BuildDashboard();
            _settings = BuildSettings();
            _logs = BuildLogs();
            Controls.Add(_dash); Controls.Add(_settings); Controls.Add(_logs);
            Controls.Add(_side);
            LayoutSide();
        }

        void LayoutSide()
        {
            int h = _side.ClientSize.Height;
            _statusCard.SetBounds(Theme.D(12), Math.Max(Theme.D(240), h - Theme.D(12 + 128)), _side.Width - Theme.D(24), Theme.D(128));
            _toggle.SetBounds(Theme.D(14), Theme.D(128 - 14 - 36), _statusCard.Width - Theme.D(28), Theme.D(36));
        }

        NavItem Nav(string glyph, string text, int y)
        {
            return new NavItem { Glyph = glyph, Label = text, Location = new Point(Theme.D(12), Theme.D(y)), Size = new Size(Theme.D(200), Theme.D(40)) };
        }

        void ShowPanel(Panel p, NavItem nav)
        {
            foreach (var x in new[] { _dash, _settings, _logs }) x.Visible = x == p;
            foreach (var b in new[] { _navDash, _navSet, _navLog }) b.Selected = b == nav;
            p.BringToFront();
        }

        Panel BuildDashboard()
        {
            var p = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
            _status = new Label { Font = Theme.F("Segoe UI Semibold", 20f), AutoSize = true, BackColor = Theme.Bg };
            _sub = new Label { ForeColor = Theme.Muted, AutoSize = true, BackColor = Theme.Bg };

            _c1 = new StatCard { Title = L.T("Kết nối đang mở"), Glyph = "\uE774" };
            _c2 = new StatCard { Title = L.T("Tải xuống"), Glyph = "\uE896" };
            _c3 = new StatCard { Title = L.T("Tải lên"), Glyph = "\uE898" };
            _c4 = new StatCard { Title = L.T("Gói đã tách (DPI)"), Glyph = "\uE72C" };
            _chart = new AreaChart();
            _sites = new SitesList { Title = L.T("Trang đã học") };

            var probe = Secondary(L.T("Dò chế độ tốt nhất"), 0, 0, 100);
            probe.Click += (s, e) => RunProbe(probe);
            var forget = Secondary(L.T("Xoá bộ nhớ"), 0, 0, 100);
            forget.Click += (s, e) => { _svc.Strategies.Clear(); Log.Info(L.T("Tự động"), L.T("Đã xoá bộ nhớ chế độ theo từng trang.")); RefreshState(); };
            _sites.Controls.Add(probe); _sites.Controls.Add(forget);
            _sites.Layout += (s, e) =>
            {
                int w = (_sites.Width - Theme.D(36 + 8)) / 2, y = _sites.Height - Theme.D(18 + 34);
                probe.SetBounds(Theme.D(18), y, w, Theme.D(34));
                forget.SetBounds(Theme.D(18 + 8) + w, y, w, Theme.D(34));
            };
            _probeLabel = new Label { ForeColor = Theme.Muted, AutoSize = true, BackColor = Theme.Bg };

            _modeCard = new Card { Title = L.T("Chế độ vượt DPI") };
            _modeBar = new SegBar { Items = ModeChips };
            _modeBar.SelectedChanged += (s, e) =>
            {
                if (_loading) return;
                var c = _svc.Config.Clone(); c.Mode = ModeOrder[_modeBar.Selected]; Save(c);
            };
            _modeDesc = new Label { ForeColor = Theme.Muted, AutoSize = false, BackColor = Theme.Card, TextAlign = ContentAlignment.MiddleRight };
            _modeCard.Controls.Add(_modeBar); _modeCard.Controls.Add(_modeDesc);
            _modeCard.Layout += (s, e) =>
            {
                _modeBar.SetBounds(Theme.D(18), Theme.D(46), Math.Min(_modeCard.Width - Theme.D(36), _modeBar.PreferredWidth + 2), Theme.D(34));
                _modeDesc.SetBounds(Theme.D(220), Theme.D(12), _modeCard.Width - Theme.D(220 + 18), Theme.D(24));
            };

            _test = Secondary(L.T("Thử DNS mã hoá"), 0, 0, 150);
            _test.Click += async (s, e) =>
            {
                _test.Enabled = false; _test.Text = L.T("Đang thử...");
                try
                {
                    using (var r = new DnsResolver(_svc.Config))
                    {
                        string msg = await r.TestAsync();
                        Log.Info("DNS", L.T("DoH hoạt động: ") + msg);
                        MessageBox.Show(this, L.T("DNS mã hoá hoạt động tốt!\n") + msg, "ClearTunnel", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("DNS", L.T("Thử DoH lỗi: ") + ex.Message);
                    MessageBox.Show(this, L.T("DNS mã hoá lỗi:\n") + ex.Message, "ClearTunnel", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally { _test.Enabled = true; _test.Text = L.T("Thử DNS mã hoá"); }
            };
            _clear = Secondary(L.T("Xoá cache DNS"), 0, 0, 140);
            _clear.Click += (s, e) => _svc.ClearDns();
            _reset = Secondary(L.T("Tắt hẳn proxy Windows"), 0, 0, 190);
            _reset.Click += (s, e) =>
            {
                if (_svc.Running) _svc.Stop();
                SystemProxy.ForceOff();
                RefreshState();
            };
            _hint = new Label
            {
                Text = L.T("Mẹo: chế độ \"Tự động\" tự thử và nhớ cách vào từng trang. Trang vẫn bị chặn thì bấm \"Dò chế độ tốt nhất\". Trang ngân hàng hay lỗi thì thêm vào \"Bỏ qua tên miền\" trong Cài đặt."),
                ForeColor = Theme.Muted, BackColor = Theme.Bg
            };

            p.Controls.AddRange(new Control[] { _status, _sub, _c1, _c2, _c3, _c4, _chart, _sites, _modeCard, _test, _clear, _reset, _probeLabel, _hint });
            p.Resize += (s, e) => LayoutDash();
            return p;
        }

        void LayoutDash()
        {
            if (_dash == null || _c1 == null) return;
            Func<int, int> d = Theme.D;
            int m = d(24);
            int W = Math.Max(d(560), _dash.ClientSize.Width - 2 * m), H = _dash.ClientSize.Height;
            _status.Location = new Point(m, d(18));
            _sub.Location = new Point(m + d(2), d(58));

            int gap = d(12), cw = (W - 3 * gap) / 4, y0 = d(92), sh = d(104);
            var cards = new Control[] { _c1, _c2, _c3, _c4 };
            for (int i = 0; i < 4; i++) cards[i].SetBounds(m + i * (cw + gap), y0, cw, sh);

            int y1 = y0 + sh + gap;
            int modeH = d(94), toolsH = d(34), hintH = d(38);
            int chartH = Math.Max(d(200), H - y1 - gap - modeH - gap - toolsH - d(8) - hintH - d(14));
            int chartW = (int)(W * 0.63) - gap / 2;
            _chart.SetBounds(m, y1, chartW, chartH);
            _sites.SetBounds(m + chartW + gap, y1, W - chartW - gap, chartH);

            int y2 = y1 + chartH + gap;
            _modeCard.SetBounds(m, y2, W, modeH);
            int y3 = y2 + modeH + gap;
            _test.SetBounds(m, y3, d(150), toolsH);
            _clear.SetBounds(m + d(158), y3, d(140), toolsH);
            _reset.SetBounds(m + d(306), y3, d(190), toolsH);
            _probeLabel.Location = new Point(m + d(506), y3 + d(8));
            _hint.SetBounds(m, y3 + toolsH + d(8), W, hintH);
        }

        Panel BuildSettings()
        {
            var outer = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(Theme.D(20), Theme.D(12), Theme.D(20), Theme.D(12)) };
            var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(0, 0, 0, Theme.D(20)) };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Theme.D(230)));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            Section(t, L.T("Ngôn ngữ"));
            _lang = Combo(new[] { L.T("Tự động (theo Windows)"), "Tiếng Việt", "English" }); Row(t, L.T("Ngôn ngữ giao diện"), _lang);

            Section(t, L.T("Vượt DPI"));
            _mode = Combo(ModeNames); Row(t, L.T("Chế độ"), _mode);
            _chunk = Num(1, 512); Row(t, L.T("Kích thước mảnh (byte)"), _chunk);
            _delay = Num(0, 500); Row(t, L.T("Độ trễ giữa các mảnh (ms)"), _delay);
            _httpDesync = Check(L.T("Tách gói HTTP thường ở header Host")); Row(t, "", _httpDesync);
            _mixCase = Check(L.T("Đảo chữ hoa/thường của \"Host\"")); Row(t, "", _mixCase);

            Section(t, L.T("DNS mã hoá (DoH)"));
            _enableDoh = Check(L.T("Bật DNS-over-HTTPS")); Row(t, "", _enableDoh);
            _doh = Combo(DohPresets.Names); Row(t, L.T("Nhà cung cấp"), _doh);
            _dohUrl = Box(); Row(t, L.T("URL tuỳ chỉnh"), _dohUrl);
            _doh.SelectedIndexChanged += (s, e) =>
            {
                bool custom = _doh.SelectedIndex >= DohPresets.Urls.Length;
                _dohUrl.Enabled = custom;
                if (!custom) _dohUrl.Text = DohPresets.Urls[_doh.SelectedIndex];
            };
            var bench = Secondary(L.T("Đo tốc độ DoH"), 0, 0, 160);
            bench.Click += (s, e) => RunDohBench(bench);
            Row(t, "", bench);
            _autoDoh = Check(L.T("Tự chọn máy chủ DoH nhanh nhất mỗi lần mở app")); Row(t, "", _autoDoh);
            _fallback = Check(L.T("Dùng DNS hệ thống nếu DoH lỗi")); Row(t, "", _fallback);
            _ipv6 = Check(L.T("Dùng IPv6 (AAAA)")); Row(t, "", _ipv6);

            Section(t, L.T("Kết nối & Windows"));
            _port = Num(1, 65535); Row(t, L.T("Cổng proxy"), _port);
            _timeout = Num(1000, 60000); _timeout.Increment = 500; Row(t, L.T("Thời gian chờ kết nối (ms)"), _timeout);
            _autoProxy = Check(L.T("Tự đặt proxy Windows khi bật")); Row(t, "", _autoProxy);
            _autostart = Check(L.T("Khởi động cùng Windows")); Row(t, "", _autostart);
            _startMin = Check(L.T("Khởi động ẩn xuống khay")); Row(t, "", _startMin);
            _tray = Check(L.T("Bấm X thì thu nhỏ xuống khay")); Row(t, "", _tray);

            Section(t, L.T("Bảo mật"));
            _lan = Check(L.T("Cho thiết bị khác trong mạng LAN dùng (bắt buộc mật khẩu)")); Row(t, "", _lan);
            _user = Box(); Row(t, L.T("Tên đăng nhập proxy"), _user);
            _pass = Box(); _pass.UseSystemPasswordChar = true; Row(t, L.T("Mật khẩu proxy"), _pass);
            _blockPrivate = Check(L.T("Chặn truy cập mạng nội bộ qua proxy (khi bật LAN)")); Row(t, "", _blockPrivate);
            _lan.CheckedChanged += (s, e) => { _user.Enabled = _pass.Enabled = _blockPrivate.Enabled = _lan.Checked; };

            Section(t, L.T("Bỏ qua tên miền (không tách gói)"));
            _bypass = Box(); _bypass.Multiline = true; _bypass.Height = Theme.D(60); _bypass.ScrollBars = ScrollBars.Vertical;
            Row(t, L.T("Mỗi dòng một tên, ví dụ *.vietcombank.com.vn"), _bypass);

            var save = new RBtn { Text = L.T("Lưu & áp dụng"), Size = new Size(Theme.D(160), Theme.D(36)), Kind = RBtn.Kinds.Accent, Margin = new Padding(0, Theme.D(16), 0, 0) };
            save.Click += (s, e) => SaveFromUi();
            _saved = new Label { AutoSize = true, ForeColor = Theme.Accent, Margin = new Padding(0, Theme.D(26), 0, 0) };
            t.Controls.Add(save); t.Controls.Add(_saved);

            outer.Controls.Add(t);
            return outer;
        }

        Panel BuildLogs()
        {
            var p = new Panel { Dock = DockStyle.Fill, Padding = new Padding(Theme.D(20), Theme.D(12), Theme.D(20), Theme.D(20)) };
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = Theme.D(40), WrapContents = false };
            _logFilter = Combo(new[] { L.T("Tất cả"), L.T("Thông tin trở lên"), L.T("Cảnh báo & lỗi") });
            _logFilter.Width = Theme.D(170); _logFilter.SelectedIndex = 1;
            _logFilter.SelectedIndexChanged += (s, e) => RebuildLogs();
            _verbose = Check(L.T("Ghi chi tiết (debug)"));
            _verbose.Checked = Log.Verbose;
            _verbose.CheckedChanged += (s, e) => { Log.Verbose = _verbose.Checked; if (_verbose.Checked) _logFilter.SelectedIndex = 0; };
            var copy = Secondary(L.T("Sao chép"), 0, 0, 100);
            copy.Click += (s, e) => { if (_logBox.TextLength > 0) Clipboard.SetText(_logBox.Text); };
            var clr = Secondary(L.T("Xoá"), 0, 0, 80);
            clr.Click += (s, e) => _logBox.Clear();
            bar.Controls.AddRange(new Control[] { _logFilter, _verbose, copy, clr });
            _logBox = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Theme.Card, ForeColor = Theme.Text, Font = Theme.Mono, BorderStyle = BorderStyle.None, WordWrap = false };
            p.Controls.Add(_logBox); p.Controls.Add(bar);
            return p;
        }

        // ---------------- Helpers tạo control ----------------

        static void Section(TableLayoutPanel t, string text)
        {
            var l = new Label { Text = text.ToUpperInvariant(), ForeColor = Theme.Accent, Font = Theme.Bold, AutoSize = true, UseMnemonic = false, Margin = new Padding(0, Theme.D(18), 0, Theme.D(6)) };
            t.Controls.Add(l); t.SetColumnSpan(l, 2);
        }

        static void Row(TableLayoutPanel t, string label, Control c)
        {
            t.Controls.Add(new Label { Text = label, ForeColor = Theme.Muted, AutoSize = true, Margin = new Padding(0, Theme.D(7), Theme.D(8), Theme.D(4)), MaximumSize = new Size(Theme.D(225), 0) });
            c.Margin = new Padding(0, Theme.D(3), 0, Theme.D(3));
            if (!(c is CheckBox)) c.Width = Theme.D(400);
            t.Controls.Add(c);
        }

        static ComboBox Combo(string[] items)
        {
            var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = Theme.Input, ForeColor = Theme.Text };
            c.Items.AddRange(items);
            return c;
        }

        static NumericUpDown Num(int min, int max)
        {
            return new NumericUpDown { Minimum = min, Maximum = max, BackColor = Theme.Input, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Width = Theme.D(120) };
        }

        static CheckBox Check(string text) { return new CheckBox { Text = text, AutoSize = true, ForeColor = Theme.Text }; }

        static TextBox Box() { return new TextBox { BackColor = Theme.Input, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle }; }

        static RBtn Secondary(string text, int x, int y, int w)
        {
            return new RBtn { Text = text, Location = new Point(Theme.D(x), Theme.D(y)), Size = new Size(Theme.D(w), Theme.D(34)) };
        }

        // ---------------- Dữ liệu ----------------

        void LoadConfig()
        {
            _loading = true;
            var c = _svc.Config;
            _langOld = c.Language; _lang.SelectedIndex = c.Language == "vi" ? 1 : c.Language == "en" ? 2 : 0;
            _mode.SelectedIndex = (int)c.GetMode();
            _modeBar.Selected = Array.IndexOf(ModeOrder, (int)c.GetMode());
            _modeDesc.Text = ModeDesc[Math.Max(0, Math.Min(8, (int)c.GetMode()))];
            _chunk.Value = c.ChunkSize; _delay.Value = c.SplitDelayMs;
            _httpDesync.Checked = c.HttpDesync; _mixCase.Checked = c.MixHostCase;
            _enableDoh.Checked = c.EnableDoh; _autoDoh.Checked = c.AutoPickDoh;
            _doh.SelectedIndex = DohPresets.IndexOf(c.DohUrl); _dohUrl.Text = c.DohUrl;
            _dohUrl.Enabled = _doh.SelectedIndex >= DohPresets.Urls.Length;
            _fallback.Checked = c.FallbackSystemDns; _ipv6.Checked = c.EnableIpv6;
            _port.Value = c.Port; _timeout.Value = c.ConnectTimeoutMs;
            _autoProxy.Checked = c.AutoSystemProxy; _autostart.Checked = c.StartWithWindows;
            _startMin.Checked = c.StartMinimized; _tray.Checked = c.MinimizeToTray;
            _lan.Checked = c.AllowLan; _user.Text = c.ProxyUser; _pass.Text = c.GetProxyPassword();
            _blockPrivate.Checked = c.BlockPrivateTargets;
            _user.Enabled = _pass.Enabled = _blockPrivate.Enabled = c.AllowLan;
            _bypass.Text = c.BypassDomains.Replace(";", Environment.NewLine);
            _loading = false;
        }

        void SaveFromUi()
        {
            var c = _svc.Config.Clone();
            c.Mode = _mode.SelectedIndex; c.ChunkSize = (int)_chunk.Value; c.SplitDelayMs = (int)_delay.Value;
            c.Language = _lang.SelectedIndex == 1 ? "vi" : _lang.SelectedIndex == 2 ? "en" : "auto";
            c.HttpDesync = _httpDesync.Checked; c.MixHostCase = _mixCase.Checked;
            c.EnableDoh = _enableDoh.Checked; c.AutoPickDoh = _autoDoh.Checked; c.DohUrl = _dohUrl.Text.Trim();
            c.FallbackSystemDns = _fallback.Checked; c.EnableIpv6 = _ipv6.Checked;
            c.Port = (int)_port.Value; c.ConnectTimeoutMs = (int)_timeout.Value;
            c.AutoSystemProxy = _autoProxy.Checked; c.StartWithWindows = _autostart.Checked;
            c.StartMinimized = _startMin.Checked; c.MinimizeToTray = _tray.Checked;
            c.AllowLan = _lan.Checked; c.ProxyUser = _user.Text.Trim(); c.SetProxyPassword(_pass.Text);
            c.BlockPrivateTargets = _blockPrivate.Checked;
            c.BypassDomains = string.Join(";", _bypass.Text.Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries));

            if (!c.DohUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) { Warn(L.T("URL DoH phải bắt đầu bằng https://")); return; }
            if (c.AllowLan && (c.ProxyUser.Length == 0 || _pass.Text.Length < 8))
            { Warn(L.T("Chế độ LAN cần tên đăng nhập và mật khẩu từ 8 ký tự trở lên để tránh người lạ dùng ké.")); return; }
            Save(c);
        }

        void Save(Config c)
        {
            try
            {
                c.Save();
                try { AutoStart.Set(c.StartWithWindows); } catch (Exception ex) { Log.Warn(L.T("Hệ thống"), L.T("Không đặt được khởi động cùng Windows: ") + ex.Message); }
                _svc.Apply(c);
                LoadConfig();
                _saved.ForeColor = Theme.Accent;
                _saved.Text = L.T("Đã lưu & áp dụng lúc ") + DateTime.Now.ToString("HH:mm:ss");
                Log.Info(L.T("Cài đặt"), L.T("Đã lưu cài đặt."));
                if (c.Language != _langOld)
                {
                    _langOld = c.Language;
                    bool en = L.Detect(c.Language);
                    string msg = en ? "Language changed. Restart ClearTunnel now to apply it?" : "Đã đổi ngôn ngữ. Khởi động lại ClearTunnel ngay để áp dụng?";
                    if (MessageBox.Show(this, msg, "ClearTunnel", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes && RestartRequested != null) RestartRequested();
                }
            }
            catch (Exception ex) { Warn(L.T("Không áp dụng được cài đặt: ") + ex.Message); }
        }

        void Warn(string msg)
        {
            _saved.ForeColor = Theme.Danger; _saved.Text = msg;
            MessageBox.Show(this, msg, "ClearTunnel", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        public void Toggle()
        {
            try { if (_svc.Running) _svc.Stop(); else _svc.Start(); }
            catch (Exception ex)
            {
                Log.Error("Proxy", L.T("Không bật được: ") + ex.Message);
                MessageBox.Show(this, L.T("Không bật được bảo vệ:\n") + ex.Message + L.T("\n\nCó thể cổng ") + _svc.Config.Port + L.T(" đang bị app khác dùng — đổi cổng trong Cài đặt."), "ClearTunnel", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            RefreshState();
        }

        public void RefreshState()
        {
            bool on = _svc.Running;
            var c = _svc.Config;
            _status.Text = on ? L.T("Đang bảo vệ") : L.T("Đã tắt bảo vệ");
            _status.ForeColor = on ? Theme.Accent : Theme.Muted;
            _toggle.Text = on ? L.T("Tắt bảo vệ") : L.T("Bật bảo vệ");
            _toggle.Kind = on ? RBtn.Kinds.Danger : RBtn.Kinds.Accent;
            _toggle.Invalidate();
            _sub.Text = string.Format("Proxy {0}:{1}   •   DNS: {2}   •   Proxy Windows: {3}{4}",
                c.ListenAddress == "0.0.0.0" ? "LAN" : "127.0.0.1", c.Port,
                c.EnableDoh ? DohPresets.Names[Math.Min(DohPresets.IndexOf(c.DohUrl), DohPresets.Names.Length - 1)] : L.T("hệ thống"),
                SystemProxy.Describe(), c.AllowLan ? L.T("   •   ⚠ Mở cho LAN") : "");
            _statusCard.On = on;
            _statusCard.Detail = (c.ListenAddress == "0.0.0.0" ? "LAN" : "127.0.0.1") + ":" + c.Port;
            _statusCard.Invalidate();
            _sites.Empty = c.GetMode() == DesyncMode.Auto
                ? L.T("Chưa học trang nào.\nMở thử một trang bị chặn, app sẽ tự nhớ cách vào.")
                : L.T("Đang dùng chế độ cố định.\nChọn \"Tự động\" để app học theo từng trang.");
            _sites.Items = c.GetMode() == DesyncMode.Auto ? _svc.Strategies.Snapshot() : new List<KeyValuePair<string, int>>();
            _sites.Invalidate();
            LayoutDash();
        }

        void RefreshStats()
        {
            // lấy mẫu lưu lượng mỗi lần timer (kể cả khi cửa sổ đang ẩn) để biểu đồ liền mạch
            long now = _clock.ElapsedMilliseconds, dt = Math.Max(1, now - _lastTick);
            long down = Stats.BytesDown, up = Stats.BytesUp;
            if (_lastTick != 0) _chart.Add(Math.Max(0, down - _lastDown) * 1000f / dt, Math.Max(0, up - _lastUp) * 1000f / dt);
            _lastTick = now; _lastDown = down; _lastUp = up;
            if (!Visible) return;
            _c1.Set(Stats.Active.ToString(), L.T("Tổng ") + Stats.Total.ToString("N0") + L.T(" kết nối"));
            _c2.Set(Stats.FormatBytes(down), L.T("Đang tải ") + Stats.FormatBytes((long)_chart.LastDown) + "/s");
            _c3.Set(Stats.FormatBytes(up), L.T("Đang gửi ") + Stats.FormatBytes((long)_chart.LastUp) + "/s");
            _c4.Set(Stats.Desynced.ToString("N0"), "DNS " + Stats.DnsQueries + L.T(" truy vấn, ") + Stats.DnsCacheHits + L.T(" từ cache"));
            if (_dash.Visible)
            {
                var snap = _svc.Config.GetMode() == DesyncMode.Auto ? _svc.Strategies.Snapshot() : new List<KeyValuePair<string, int>>();
                if (snap.Count != _sites.Items.Count) { _sites.Items = snap; _sites.Invalidate(); }
            }
        }

        bool PassFilter(LogEntry e)
        {
            int f = _logFilter.SelectedIndex;
            return f == 0 || (f == 1 && e.Level >= LogLevel.Info) || (f == 2 && e.Level >= LogLevel.Warn);
        }

        void FlushLogs()
        {
            if (_pendingLogs.IsEmpty) return;
            var sb = new StringBuilder();
            LogEntry e;
            while (_pendingLogs.TryDequeue(out e)) if (PassFilter(e)) sb.AppendLine(e.ToString());
            if (sb.Length == 0) return;
            if (_logBox.TextLength > 200000) _logBox.Clear();
            _logBox.AppendText(sb.ToString());
        }

        void RebuildLogs()
        {
            var sb = new StringBuilder();
            foreach (var e in Log.Recent()) if (PassFilter(e)) sb.AppendLine(e.ToString());
            _logBox.Text = sb.ToString();
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }

        async void RunProbe(RBtn btn)
        {
            btn.Enabled = false;
            try
            {
                _probeLabel.Text = L.T("Đang dò, mất khoảng 10–60 giây...");
                var rows = await ModeProbe.RunAsync(_svc.Config, ModeProbe.DefaultHosts,
                    msg => { if (IsHandleCreated) BeginInvoke(new Action(() => _probeLabel.Text = msg)); });
                _probeLabel.Text = "";
                ShowProbeResult(rows);
            }
            catch (Exception ex) { _probeLabel.Text = ""; Warn(L.T("Dò chế độ lỗi: ") + ex.Message); }
            finally { btn.Enabled = true; }
        }

        async void RunDohBench(RBtn btn)
        {
            btn.Enabled = false; string old = btn.Text; btn.Text = L.T("Đang đo...");
            try
            {
                var rows = await DohBench.RunAsync(_svc.Config, msg => { if (IsHandleCreated) BeginInvoke(new Action(() => btn.Text = msg)); });
                ShowDohResult(rows);
            }
            catch (Exception ex) { Warn(L.T("Đo DoH lỗi: ") + ex.Message); }
            finally { btn.Enabled = true; btn.Text = old; }
        }

        void ShowDohResult(List<DohRow> rows)
        {
            var best = DohBench.Best(rows);
            var sb = new StringBuilder();
            sb.AppendLine(L.T("Máy chủ").PadRight(24) + L.T("Trả lời").PadRight(10) + L.T("Trung vị").PadRight(11) + L.T("Lần đầu"));
            foreach (var r in rows)
                sb.AppendLine(r.Name.PadRight(24) + (r.Ok + "/" + r.Total).PadRight(10) + (r.Ok > 0 ? r.MedianMs + " ms" : "-").PadRight(11) + (r.FirstMs >= 0 ? r.FirstMs + " ms" : "-"));
            sb.AppendLine();
            sb.AppendLine(L.T("Trung vị = tốc độ khi đã có kết nối; \"Lần đầu\" gồm cả bắt tay TLS."));
            sb.AppendLine(best == null ? L.T("Không máy chủ DoH nào trả lời — kiểm tra mạng hoặc tường lửa.") : L.T("Đề xuất: ") + best.Name);

            using (var f = new Form())
            {
                f.Text = L.T("Kết quả đo DoH"); f.StartPosition = FormStartPosition.CenterParent;
                f.FormBorderStyle = FormBorderStyle.FixedDialog; f.MaximizeBox = false; f.MinimizeBox = false;
                f.ClientSize = new Size(Theme.D(560), Theme.D(280)); f.BackColor = Theme.Bg; f.ForeColor = Theme.Text; f.Font = Theme.Body;
                var tb = new TextBox { Multiline = true, ReadOnly = true, Font = Theme.Mono, BackColor = Theme.Card, ForeColor = Theme.Text,
                    BorderStyle = BorderStyle.None, Location = new Point(Theme.D(12), Theme.D(12)), Size = new Size(Theme.D(536), Theme.D(190)), Text = sb.ToString() };
                var apply = new RBtn { Text = best != null ? L.T("Dùng: ") + best.Name : L.T("Dùng"), Location = new Point(Theme.D(12), Theme.D(224)), Size = new Size(Theme.D(260), Theme.D(36)),
                    Kind = RBtn.Kinds.Accent, DialogResult = DialogResult.Yes, Enabled = best != null };
                var close = new RBtn { Text = L.T("Đóng"), Location = new Point(Theme.D(284), Theme.D(224)), Size = new Size(Theme.D(100), Theme.D(36)), DialogResult = DialogResult.Cancel };
                f.Controls.AddRange(new Control[] { tb, apply, close });
                f.CancelButton = close;
                if (f.ShowDialog(this) == DialogResult.Yes && best != null)
                {
                    _svc.SetDoh(best.Url, best.Name);
                    LoadConfig(); RefreshState();
                }
            }
        }

        void ShowProbeResult(List<ProbeRow> rows)
        {
            int max = 0;
            foreach (var r in rows) if (r.Ok > max) max = r.Ok;
            // Hoà điểm thì ưu tiên "Tự động" (tự thích ứng); nếu không thì chọn chế độ nhanh nhất.
            ProbeRow best = null;
            foreach (var r in rows) if (r.Ok == max && r.Mode == 5) best = r;
            if (best == null) foreach (var r in rows) if (r.Ok == max && (best == null || r.AvgMs < best.AvgMs)) best = r;

            var sb = new StringBuilder();
            sb.AppendLine(L.T("Dò với: ") + string.Join(", ", ModeProbe.DefaultHosts));
            sb.AppendLine();
            sb.AppendLine(L.T("Chế độ").PadRight(26) + L.T("Vào được").PadRight(11) + "TB (ms)");
            foreach (var r in rows)
                sb.AppendLine(Config.ModeShortName(r.Mode).PadRight(26) + (r.Ok + "/" + r.Total).PadRight(11) + (r.Ok > 0 ? r.AvgMs.ToString() : "-"));
            sb.AppendLine();
            sb.AppendLine(max == 0 ? L.T("Không chế độ nào vào được trang nào — kiểm tra lại kết nối mạng.") : L.T("Đề xuất: ") + Config.ModeShortName(best.Mode));

            using (var f = new Form())
            {
                f.Text = L.T("Kết quả dò chế độ"); f.StartPosition = FormStartPosition.CenterParent;
                f.FormBorderStyle = FormBorderStyle.FixedDialog; f.MaximizeBox = false; f.MinimizeBox = false;
                f.ClientSize = new Size(Theme.D(560), Theme.D(320)); f.BackColor = Theme.Bg; f.ForeColor = Theme.Text; f.Font = Theme.Body;
                var tb = new TextBox { Multiline = true, ReadOnly = true, Font = Theme.Mono, BackColor = Theme.Card, ForeColor = Theme.Text,
                    BorderStyle = BorderStyle.None, Location = new Point(Theme.D(12), Theme.D(12)), Size = new Size(Theme.D(536), Theme.D(240)), Text = sb.ToString() };
                var apply = new RBtn { Text = best != null && max > 0 ? L.T("Áp dụng: ") + Config.ModeShortName(best.Mode) : L.T("Áp dụng"), Location = new Point(Theme.D(12), Theme.D(268)), Size = new Size(Theme.D(240), Theme.D(36)),
                    Kind = RBtn.Kinds.Accent, DialogResult = DialogResult.Yes, Enabled = max > 0 };
                var close = new RBtn { Text = L.T("Đóng"), Location = new Point(Theme.D(264), Theme.D(268)), Size = new Size(Theme.D(100), Theme.D(36)), DialogResult = DialogResult.Cancel };
                f.Controls.AddRange(new Control[] { tb, apply, close });
                f.CancelButton = close;
                if (f.ShowDialog(this) == DialogResult.Yes && best != null)
                {
                    var c = _svc.Config.Clone(); c.Mode = best.Mode; Save(c);
                }
            }
        }

        protected override void OnLoad(EventArgs e) { base.OnLoad(e); RefreshState(); }

        public bool AllowClose;

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!AllowClose && e.CloseReason == CloseReason.UserClosing && _svc.Config.MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }
    }

    // Biểu tượng khay hệ thống + vòng đời ứng dụng.
    public sealed class TrayContext : ApplicationContext
    {
        readonly MainForm _form;
        readonly TunnelService _svc;
        readonly NotifyIcon _icon;
        readonly Icon _on = Theme.LoadIcon("app.ico"), _off = Theme.LoadIcon("app_off.ico");
        readonly ToolStripMenuItem _toggleItem;
        bool _tipShown;

        public TrayContext(MainForm form, TunnelService svc, bool minimized)
        {
            _form = form; _svc = svc;
            _form.RestartRequested = Restart;
            var menu = new ContextMenuStrip();
            menu.Items.Add(L.T("Mở bảng điều khiển"), null, (s, e) => ShowForm());
            _toggleItem = new ToolStripMenuItem(L.T("Bật bảo vệ"), null, (s, e) => _form.Toggle());
            menu.Items.Add(_toggleItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(L.T("Thoát ClearTunnel"), null, (s, e) => Exit());
            _icon = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
            _icon.DoubleClick += (s, e) => ShowForm();
            _svc.StateChanged += () => { if (_form.IsHandleCreated) _form.BeginInvoke(new Action(UpdateIcon)); else UpdateIcon(); };
            _form.FormClosed += (s, e) => ExitThread();
            _form.VisibleChanged += (s, e) =>
            {
                if (!_form.Visible && !_tipShown && _svc.Config.MinimizeToTray)
                {
                    _tipShown = true;
                    _icon.ShowBalloonTip(3000, "ClearTunnel", L.T("Vẫn đang chạy dưới khay. Chuột phải vào biểu tượng để thoát."), ToolTipIcon.Info);
                }
            };

            try { _svc.Start(); }
            catch (Exception ex) { Log.Error("Proxy", L.T("Tự khởi động lỗi: ") + ex.Message); }
            UpdateIcon();

            if (minimized) { _tipShown = true; _form.CreateControl(); var h = _form.Handle; }
            else _form.Show();
        }

        void ShowForm()
        {
            _form.Show();
            if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
            _form.Activate();
        }

        void UpdateIcon()
        {
            bool on = _svc.Running;
            _icon.Icon = on ? _on : _off;
            _icon.Text = on ? L.T("ClearTunnel — đang bảo vệ (cổng ") + _svc.Config.Port + ")" : L.T("ClearTunnel — đã tắt");
            _toggleItem.Text = on ? L.T("Tắt bảo vệ") : L.T("Bật bảo vệ");
            _form.RefreshState();
        }

        void Restart()
        {
            try
            {
                string exe = Application.ExecutablePath;
                string args = Environment.CommandLine;
                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & start \"\" \"" + exe + "\"") { CreateNoWindow = true, UseShellExecute = false };
                System.Diagnostics.Process.Start(psi);
            }
            catch { }
            Exit();
        }

        void Exit()
        {
            _svc.Stop();
            _icon.Visible = false;
            _form.AllowClose = true;
            _form.Close();
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _icon.Dispose();
            base.Dispose(disposing);
        }
    }
}
