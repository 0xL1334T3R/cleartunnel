using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClearTunnel
{
    public sealed class ProxyServer
    {
        const int MaxHeader = 32 * 1024;
        const int RelayBuffer = 64 * 1024;
        const int ResponseTimeoutMs = 300000;

        // Chế độ Tự động thử lần lượt: đi thẳng trước (trang không bị chặn thì khỏi tách gói), rồi tới các cách tách.
        static readonly DesyncMode[] Ladder = { DesyncMode.Off, DesyncMode.SniSplit, DesyncMode.FirstByte, DesyncMode.TlsRecordSplit, DesyncMode.Chunked, DesyncMode.DeepSplit, DesyncMode.Disorder, DesyncMode.Oob };

        readonly Config _cfg;
        readonly DnsResolver _dns;
        readonly StrategyStore _store;
        readonly string[] _bypass;
        readonly bool _needAuth;
        readonly string _authToken;
        TcpListener _listener;
        volatile bool _running;
        readonly ConcurrentDictionary<TcpClient, byte> _open = new ConcurrentDictionary<TcpClient, byte>();

        // Quiet = proxy thử nghiệm (nút "Dò chế độ"): không ghi nhật ký, không cộng vào thống kê.
        public bool Quiet { get; set; }
        public int ActualPort { get; private set; }
        // Giới hạn để một thiết bị lỗi (hoặc kẻ xấu trong LAN) không làm cạn tài nguyên máy.
        public int MaxClients { get; set; }
        // Một chiều đã đóng mà chiều còn lại im lặng quá lâu thì đóng hẳn, tránh kết nối treo tích dần.
        public int HalfCloseIdleMs { get; set; }
        // Chế độ Tự động: chờ bao lâu thì mở thêm lần thử song song.
        public int HedgeDelayMs { get; set; }
        public int PreferGraceMs { get; set; }
        int _clients;
        sealed class Activity { public long Ticks; }

        sealed class Session
        {
            public TcpClient Client;
            public NetworkStream Cs;
            public BufReader Cr;
            public TcpClient Origin;
            public BufReader Or;
            public string OriginKey;
        }

        sealed class Handshake { public TcpClient Remote; public byte[] First; public int FirstLen; }
        sealed class Probe { public bool Ok; public byte[] Data; public int Len; }

        public ProxyServer(Config cfg, DnsResolver dns, StrategyStore store = null)
        {
            MaxClients = 2048;
            HalfCloseIdleMs = 120000;
            HedgeDelayMs = 700;
            PreferGraceMs = 600;
            _cfg = cfg;
            _dns = dns;
            _store = store ?? new StrategyStore(null);
            _bypass = ParseBypass(cfg.BypassDomains);
            _needAuth = cfg.AllowLan;
            if (_needAuth)
            {
                string pass = cfg.GetProxyPassword();
                if (string.IsNullOrEmpty(cfg.ProxyUser) || string.IsNullOrEmpty(pass))
                    throw new InvalidOperationException(L.T("Chế độ LAN cần tên đăng nhập và mật khẩu proxy."));
                _authToken = Convert.ToBase64String(Encoding.UTF8.GetBytes(cfg.ProxyUser + ":" + pass));
            }
        }

        void Note(string c, string m) { if (!Quiet) Log.Info(c, m); }
        void Warn(string c, string m) { if (!Quiet) Log.Warn(c, m); }
        void Dbg(string c, string m) { if (!Quiet) Log.Debug(c, m); }
        void Inc(ref long f) { if (!Quiet) Interlocked.Increment(ref f); }
        void Add(ref long f, long n) { if (!Quiet) Interlocked.Add(ref f, n); }

        public void Start()
        {
            _listener = new TcpListener(IPAddress.Parse(_cfg.ListenAddress), _cfg.Port);
            _listener.Server.ExclusiveAddressUse = true;
            _listener.Start(1024);
            ActualPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _running = true;
            Task.Run(() => AcceptLoop());
            Note("Proxy", string.Format(L.T("Đang lắng nghe {0}:{1} — chế độ {2}"), _cfg.ListenAddress, ActualPort, Config.ModeShortName(_cfg.Mode)));
        }

        public void Stop()
        {
            _running = false;
            try { _listener.Stop(); } catch { }
            foreach (var c in _open.Keys) { try { c.Close(); } catch { } }
            _open.Clear();
        }

        async Task AcceptLoop()
        {
            while (_running)
            {
                TcpClient c = null;
                bool retry = false;
                try { c = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { break; }
                catch (InvalidOperationException) { break; }
                catch (SocketException ex)
                {
                    if (!_running) break;
                    Warn("Proxy", L.T("Lỗi nhận kết nối: ") + ex.Message);
                    retry = true;
                }
                if (retry) { await Task.Delay(50).ConfigureAwait(false); continue; }
                if (Volatile.Read(ref _clients) >= MaxClients) { try { c.Close(); } catch { } continue; }
                Interlocked.Increment(ref _clients);
                var _ = HandleAsync(c);
            }
        }

        // ---------------- Một kết nối từ trình duyệt (có thể mang nhiều yêu cầu HTTP) ----------------

        async Task HandleAsync(TcpClient client)
        {
            var s = new Session { Client = client };
            _open[client] = 0;
            Inc(ref Stats.Active);
            Inc(ref Stats.Total);
            try
            {
                client.NoDelay = true;
                s.Cs = client.GetStream();
                s.Cr = new BufReader(s.Cs, true, !Quiet);
                int b0 = await s.Cr.PeekAsync(20000).ConfigureAwait(false);
                if (b0 < 0) return;
                if (b0 == 0x05) { await HandleSocks5(s).ConfigureAwait(false); return; }
                bool first = true;
                while (_running)
                {
                    byte[] head = null;
                    bool tooBig = false;
                    // Yêu cầu đầu: chờ tối đa 20 giây; các yêu cầu sau (keep-alive): rảnh quá 30 giây thì đóng.
                    try { head = await s.Cr.ReadHeadAsync(MaxHeader, first ? 20000 : 30000).ConfigureAwait(false); }
                    catch (InvalidDataException) { tooBig = true; }
                    if (tooBig) { await Respond(s.Cs, 431, "Request Header Fields Too Large"); return; }
                    if (head == null) return;
                    first = false;
                    Add(ref Stats.BytesUp, head.Length);

                    var req = Request.Parse(head, head.Length);
                    if (req == null || !req.Validate()) { await Respond(s.Cs, 400, "Bad Request"); return; }

                    if (_needAuth && !CheckAuth(req))
                    {
                        // Gửi sai mật khẩu thì chờ 1 giây mới trả lời để làm chậm việc dò mật khẩu.
                        if (req.Header("Proxy-Authorization") != null) await Task.Delay(1000).ConfigureAwait(false);
                        await RespondRaw(s.Cs, "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"ClearTunnel\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        return;
                    }

                    if (req.IsConnect) { await HandleConnect(s, req).ConfigureAwait(false); return; }
                    if (!await HandleHttpRequest(s, req).ConfigureAwait(false)) return;
                }
            }
            catch (Exception ex)
            {
                if (_running && !(ex is ObjectDisposedException) && !(ex is IOException))
                {
                    Inc(ref Stats.Errors);
                    Dbg("Proxy", L.T("Lỗi kết nối: ") + Inner(ex).Message);
                }
            }
            finally
            {
                Close(client);
                if (s.Origin != null) Close(s.Origin);
                Interlocked.Decrement(ref _clients);
                if (!Quiet) Interlocked.Decrement(ref Stats.Active);
            }
        }

        // ---------------- HTTPS (CONNECT) ----------------

        async Task HandleConnect(Session s, Request req)
        {
            string host; int port;
            if (!req.ResolveTarget(out host, out port)) { await Respond(s.Cs, 400, "Bad Request"); return; }

            TcpClient remote = await ConnectTarget(s.Cs, host, port).ConfigureAwait(false);
            if (remote == null) return;
            byte[] leftover = s.Cr.TakeBuffered();
            await RespondRaw(s.Cs, "HTTP/1.1 200 Connection Established\r\n\r\n");
            await Tunnel(s, host, port, remote, leftover).ConfigureAwait(false);
        }

        // Phần dùng chung cho CONNECT và SOCKS5: sau khi đã báo "thành công" cho client thì tách gói ClientHello và chuyển tiếp.
        async Task Tunnel(Session s, string host, int port, TcpClient remote, byte[] leftover)
        {
            try
            {
                DesyncMode mode = _cfg.GetMode();
                // Chỉ chờ ClientHello ở cổng TLS thường gặp; cổng khác (SSH, SMTP... máy chủ nói trước) chuyển tiếp ngay.
                bool desync = (port == 443 || port == 8443) && mode != DesyncMode.Off && !IsBypassed(host);
                NetworkStream rs = remote.GetStream();

                if (!desync)
                {
                    if (leftover.Length > 0) { await rs.WriteAsync(leftover, 0, leftover.Length).ConfigureAwait(false); Add(ref Stats.BytesUp, leftover.Length); }
                    await Relay(s.Client, remote).ConfigureAwait(false);
                    return;
                }

                byte[] hello = new byte[RelayBuffer];
                int len = await ReadClientHello(s.Cs, hello, leftover).ConfigureAwait(false);
                if (len <= 0) return;
                Add(ref Stats.BytesUp, len);

                if (!TlsHello.LooksLikeHandshake(hello, len))
                {
                    await rs.WriteAsync(hello, 0, len).ConfigureAwait(false);
                }
                else if (mode == DesyncMode.Auto)
                {
                    Handshake hs = await AutoHandshake(host, port, remote, hello, len).ConfigureAwait(false);
                    if (hs == null) return;
                    remote = hs.Remote;
                    if (hs.FirstLen > 0)
                    {
                        await s.Cs.WriteAsync(hs.First, 0, hs.FirstLen).ConfigureAwait(false);
                        Add(ref Stats.BytesDown, hs.FirstLen);
                    }
                }
                else
                {
                    var parts = Desync.SplitTls(hello, len, mode, _cfg.ChunkSize);
                    if (parts.Count > 1) { Inc(ref Stats.Desynced); Dbg("DPI", host + " → " + parts.Count + L.T(" mảnh")); }
                    await SendParts(remote, parts, mode).ConfigureAwait(false);
                }
                await Relay(s.Client, remote).ConfigureAwait(false);
            }
            finally { Close(remote); }
        }

        // Đọc cho đủ trọn bản ghi ClientHello (ClientHello hậu lượng tử của Chrome thường dài hơn 1 gói TCP).
        async Task<int> ReadClientHello(NetworkStream cs, byte[] buf, byte[] leftover)
        {
            int got = Math.Min(leftover.Length, buf.Length);
            if (got > 0) Buffer.BlockCopy(leftover, 0, buf, 0, got);
            using (var guard = new CancellationTokenSource(15000))
            using (guard.Token.Register(() => { try { cs.Close(); } catch { } }))
            {
                if (got == 0)
                {
                    got = await cs.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false);
                    if (got <= 0) return 0;
                }
                if (TlsHello.LooksLikeHandshake(buf, got))
                {
                    while (got < 5) { int n = await cs.ReadAsync(buf, got, buf.Length - got).ConfigureAwait(false); if (n <= 0) break; got += n; }
                    int need = 5 + TlsHello.RecordLength(buf, got);
                    if (need > buf.Length) need = buf.Length;
                    while (got < need) { int n = await cs.ReadAsync(buf, got, need - got).ConfigureAwait(false); if (n <= 0) break; got += n; }
                }
            }
            return got;
        }

        // ---------------- Chế độ Tự động ----------------

        // Gửi ClientHello theo từng chế độ và chờ máy chủ trả ServerHello. Thử "gối đầu": cách đầu tiên chạy trước,
        // quá HedgeDelayMs chưa thấy trả lời (hoặc đã hỏng) thì mở thêm kết nối cho cách kế, bên nào có ServerHello trước thì dùng.
        // Mỗi lần thử vẫn được chờ đủ ProbeTimeoutMs nên máy chủ chậm không bị coi nhầm là bị chặn.
        // An toàn vì trình duyệt cũng đang chờ ServerHello nên chưa gửi thêm byte nào.
        async Task<Handshake> AutoHandshake(string host, int port, TcpClient remote, byte[] hello, int len)
        {
            const int MaxParallel = 4;
            int remembered;
            bool known = _store.TryGet(host, out remembered);
            var order = new List<DesyncMode>();
            if (known && remembered >= 0) order.Add((DesyncMode)remembered);
            if (!(known && remembered < 0))
            {
                if (!order.Contains(DesyncMode.Off)) order.Add(DesyncMode.Off);
                if (!order.Contains(DesyncMode.SniSplit)) order.Add(DesyncMode.SniSplit);
                if (!order.Contains(DesyncMode.FirstByte)) order.Add(DesyncMode.FirstByte);
                // Cách nào đang thắng nhiều trên mạng này thì thử trước cho trang mới.
                foreach (int m in _store.Popular())
                {
                    var pm = (DesyncMode)m;
                    if (Array.IndexOf(Ladder, pm) > 0 && !order.Contains(pm)) order.Add(pm);
                }
                foreach (var m in Ladder) if (!order.Contains(m)) order.Add(m);
            }

            var running = new List<Attempt>();
            int next = 0;
            bool startNext = true;
            TcpClient spare = remote;
            try
            {
                while (next < order.Count || running.Count > 0)
                {
                    // Hai cách chỉ cắt TCP luôn chạy cùng cách kế tiếp để còn so với nhau (xem PreferTcpOnly).
                    while (startNext && next < order.Count && running.Count < MaxParallel)
                    {
                        var at = new Attempt { Mode = order[next++] };
                        at.Task = TryMode(at, spare, host, port, hello, len);
                        spare = null;
                        running.Add(at);
                        startNext = at.Mode == DesyncMode.SniSplit || at.Mode == DesyncMode.FirstByte;
                    }
                    startNext = false;
                    if (running.Count == 0) { startNext = true; continue; }

                    var wait = new List<Task>(running.Count + 1);
                    foreach (var r in running) wait.Add(r.Task);
                    Task hedge = null;
                    var stop = new CancellationTokenSource();
                    if (next < order.Count && running.Count < MaxParallel) { hedge = Task.Delay(HedgeDelayMs, stop.Token); wait.Add(hedge); }
                    Task done = await Task.WhenAny(wait).ConfigureAwait(false);
                    stop.Cancel();
                    stop.Dispose();
                    if (done == hedge) { startNext = true; continue; }

                    Attempt a = running.Find(x => x.Task == done);
                    running.Remove(a);
                    Probe p = await a.Task.ConfigureAwait(false);
                    if (p.Ok)
                    {
                        Attempt better = await PreferTcpOnly(a, running).ConfigureAwait(false);
                        if (better != null)
                        {
                            running.Remove(better);
                            if (a.Remote != null) Close(a.Remote);
                            a = better;
                            p = a.Task.Result;
                        }
                        if (!known || remembered != (int)a.Mode)
                            Note(L.T("Tự động"), StrategyStore.KeyFor(host) + " → " + Config.ModeShortName((int)a.Mode));
                        _store.Set(host, (int)a.Mode);
                        return new Handshake { Remote = a.Remote, First = p.Data, FirstLen = p.Len };
                    }
                    if (a.Remote != null) Close(a.Remote);
                    if (known && remembered == (int)a.Mode) { _store.Forget(host); known = false; }
                    startNext = true;
                }
            }
            finally
            {
                // Đóng các lần thử thua cuộc.
                foreach (var r in running) { r.Abandoned = true; if (r.Remote != null) Close(r.Remote); }
                if (spare != null) Close(spare);
            }

            // Chế độ nào cũng không thấy trả lời (máy chủ có thể đang hỏng): gửi lần cuối kiểu mạnh nhất rồi cứ chuyển tiếp.
            TcpClient last = order.Count == 0 ? remote : await TryConnect(host, port).ConfigureAwait(false);
            if (last == null) return null;
            var fin = Desync.SplitTls(hello, len, DesyncMode.TlsRecordSplit, _cfg.ChunkSize);
            try { await SendParts(last, fin, DesyncMode.TlsRecordSplit).ConfigureAwait(false); }
            catch (IOException) { Close(last); return null; }
            if (order.Count > 0)
            {
                _store.MarkFailed(host);
                Warn(L.T("Tự động"), StrategyStore.KeyFor(host) + L.T(": không chế độ nào nhận được phản hồi, dùng chia bản ghi TLS."));
            }
            return new Handshake { Remote = last };
        }

        // Chia bản ghi TLS đổi cái máy chủ nhìn thấy: vài hệ chống DDoS không đọc được tên miền và trả chứng chỉ sai.
        // Cách chỉ cắt gói TCP thì máy chủ nhận y nguyên, nên nếu nó cũng trả lời trong chốc lát thì chọn nó.
        async Task<Attempt> PreferTcpOnly(Attempt winner, List<Attempt> running)
        {
            if (winner.Mode != DesyncMode.TlsRecordSplit && winner.Mode != DesyncMode.DeepSplit) return null;
            var others = running.FindAll(x => x.Mode != DesyncMode.Off && x.Mode != DesyncMode.TlsRecordSplit && x.Mode != DesyncMode.DeepSplit);
            var deadline = Task.Delay(PreferGraceMs);
            while (others.Count > 0)
            {
                var wait = new List<Task> { deadline };
                foreach (var o in others) wait.Add(o.Task);
                Task done = await Task.WhenAny(wait).ConfigureAwait(false);
                if (done == deadline) break;
                Attempt a = others.Find(x => x.Task == done);
                others.Remove(a);
                if (a.Task.Result.Ok) return a;
            }
            return null;
        }

        sealed class Attempt
        {
            public DesyncMode Mode;
            public volatile TcpClient Remote;
            public volatile bool Abandoned;
            public Task<Probe> Task;
        }

        async Task<Probe> TryMode(Attempt a, TcpClient ready, string host, int port, byte[] hello, int len)
        {
            a.Remote = ready ?? await TryConnect(host, port).ConfigureAwait(false);
            if (a.Remote == null) return new Probe();
            if (a.Abandoned) { Close(a.Remote); return new Probe(); }
            try
            {
                var parts = Desync.SplitTls(hello, len, a.Mode, _cfg.ChunkSize);
                if (parts.Count > 1) Inc(ref Stats.Desynced);
                return await SendAndProbe(a.Remote, parts, a.Mode, _cfg.ProbeTimeoutMs).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Lần thử thua bị đóng giữa chừng thì ném lỗi ở đây: coi là thất bại.
                Dbg("DPI", Inner(ex).Message);
                return new Probe();
            }
        }

        async Task<Probe> SendAndProbe(TcpClient remote, List<ArraySegment<byte>> parts, DesyncMode mode, int timeoutMs)
        {
            var fail = new Probe();
            NetworkStream rs = remote.GetStream();
            try { await SendParts(remote, parts, mode).ConfigureAwait(false); }
            catch (IOException) { return fail; }
            catch (SocketException) { return fail; }
            catch (ObjectDisposedException) { return fail; }

            byte[] b = new byte[16 * 1024];
            Task<int> read = rs.ReadAsync(b, 0, b.Length);
            Task done = await Task.WhenAny(read, Task.Delay(timeoutMs)).ConfigureAwait(false);
            if (done != read)
            {
                try { remote.Close(); } catch { }
                var observe = read.ContinueWith(t => { var e = t.Exception; });   // đọc lỗi để khỏi sinh ngoại lệ chưa xử lý
                return fail;
            }
            int n;
            try { n = await read.ConfigureAwait(false); }
            catch (IOException) { return fail; }
            catch (ObjectDisposedException) { return fail; }
            // ServerHello thật: bản ghi handshake (0x16) phiên bản TLS 3.x.
            if (n < 3 || b[0] != 0x16 || b[1] != 0x03) return fail;
            return new Probe { Ok = true, Data = b, Len = n };
        }

        async Task<TcpClient> TryConnect(string host, int port)
        {
            try
            {
                IPAddress[] ips = await _dns.ResolveAsync(host).ConfigureAwait(false);
                if (Forbidden(ips, port) != null) return null;
                TcpClient c = await Connect(ips, port, _cfg.ConnectTimeoutMs).ConfigureAwait(false);
                _open[c] = 0;
                return c;
            }
            catch { return null; }
        }

        async Task SendParts(TcpClient remote, List<ArraySegment<byte>> parts, DesyncMode mode)
        {
            NetworkStream s = remote.GetStream();
            for (int i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                if (i == 0 && parts.Count > 1 && mode == DesyncMode.Disorder) { SendLowTtl(remote.Client, p); continue; }
                if (i == 0 && parts.Count > 1 && mode == DesyncMode.Oob) { SendWithUrgentByte(remote.Client, p); continue; }
                await s.WriteAsync(p.Array, p.Offset, p.Count).ConfigureAwait(false);
                if (_cfg.SplitDelayMs > 0 && i < parts.Count - 1) await Task.Delay(_cfg.SplitDelayMs).ConfigureAwait(false);
            }
        }

        // Đảo thứ tự: mảnh đầu gửi với TTL = 1 nên chết ở router đầu tiên (hộp DPI không thấy), các mảnh sau tới trước,
        // rồi TCP tự gửi lại mảnh đầu với TTL bình thường. Máy chủ vẫn nhận đủ và đúng thứ tự.
        static void SendLowTtl(Socket sock, ArraySegment<byte> p)
        {
            short ttl = 0;
            try { ttl = sock.Ttl; sock.Ttl = 1; } catch (SocketException) { ttl = 0; }
            try { sock.Send(p.Array, p.Offset, p.Count, SocketFlags.None); }
            finally { if (ttl > 0) sock.Ttl = ttl; }
        }

        // Chèn một byte "khẩn" (OOB) sau mảnh đầu: máy chủ mặc định tách byte này ra khỏi luồng, còn DPI thường đọc luôn
        // vào giữa tên miền.
        static void SendWithUrgentByte(Socket sock, ArraySegment<byte> p)
        {
            var b = new byte[p.Count + 1];
            Buffer.BlockCopy(p.Array, p.Offset, b, 0, p.Count);
            b[p.Count] = (byte)'a';
            sock.Send(b, 0, b.Length, SocketFlags.OutOfBand);
        }

        // ---------------- HTTP thường (giữ kết nối) ----------------

        // Trả true nếu kết nối từ trình duyệt còn dùng tiếp được cho yêu cầu kế.
        async Task<bool> HandleHttpRequest(Session s, Request req)
        {
            string host; int port;
            if (!req.ResolveTarget(out host, out port)) { await Respond(s.Cs, 400, "Bad Request"); return false; }
            string key = host.ToLowerInvariant() + ":" + port;
            bool clientKeep = req.WantsKeepAlive();
            bool bodyless = !req.IsChunked && req.ContentLength <= 0;
            bool desync = _cfg.HttpDesync && _cfg.GetMode() != DesyncMode.Off && !IsBypassed(host);

            // Dùng lại kết nối tới máy chủ đích nếu cùng host:port và vẫn còn sống.
            bool reused = s.Origin != null && s.OriginKey == key && OriginAlive(s);
            if (!reused)
            {
                CloseOrigin(s);
                if (!await OpenOrigin(s, host, port, key).ConfigureAwait(false)) return false;
            }

            if (req.Expect100 && !bodyless) await RespondRaw(s.Cs, "HTTP/1.1 100 Continue\r\n\r\n");

            byte[] originHead = req.BuildOriginRequest(clientKeep);
            ResponseHead resp = null;
            byte[] rawHead = null;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                List<ArraySegment<byte>> parts = desync
                    ? Desync.SplitHttp(originHead, _cfg.MixHostCase, !reused)
                    : new List<ArraySegment<byte>> { new ArraySegment<byte>(originHead) };
                if (parts.Count > 1) Inc(ref Stats.Desynced);

                NetworkStream rs = s.Origin.GetStream();
                bool failed = false;
                try { await SendParts(s.Origin, parts, DesyncMode.Off).ConfigureAwait(false); Add(ref Stats.BytesUp, originHead.Length); }
                catch (IOException) { failed = true; }
                catch (ObjectDisposedException) { failed = true; }

                if (!failed && !bodyless) await ForwardRequestBody(s, req, rs).ConfigureAwait(false);

                rawHead = null;
                if (!failed)
                {
                    try { rawHead = await s.Or.ReadHeadAsync(MaxHeader, ResponseTimeoutMs).ConfigureAwait(false); }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                    catch (InvalidDataException) { }
                }
                if (rawHead != null)
                {
                    resp = ResponseHead.Parse(rawHead);
                    if (resp != null) break;
                }

                // Kết nối cũ bị máy chủ đóng ngầm: yêu cầu không có thân thì thử lại một lần bằng kết nối mới.
                CloseOrigin(s);
                if (reused && bodyless && attempt == 0)
                {
                    reused = false;
                    if (!await OpenOrigin(s, host, port, key).ConfigureAwait(false)) return false;
                    continue;
                }
                break;
            }
            if (resp == null) { await Respond(s.Cs, 502, "Bad Gateway"); return false; }

            // Phản hồi tạm 1xx (trừ 101) chuyển tiếp rồi chờ phản hồi chính.
            while (resp.Status >= 100 && resp.Status < 200 && resp.Status != 101)
            {
                await s.Cs.WriteAsync(rawHead, 0, rawHead.Length).ConfigureAwait(false);
                rawHead = await s.Or.ReadHeadAsync(MaxHeader, ResponseTimeoutMs).ConfigureAwait(false);
                if (rawHead == null) return false;
                resp = ResponseHead.Parse(rawHead);
                if (resp == null) { await Respond(s.Cs, 502, "Bad Gateway"); return false; }
            }

            await s.Cs.WriteAsync(rawHead, 0, rawHead.Length).ConfigureAwait(false);
            Add(ref Stats.BytesDown, rawHead.Length);

            if (resp.Status == 101)
            {
                // WebSocket/Upgrade: từ đây là đường hầm thô hai chiều.
                byte[] ob = s.Or.TakeBuffered();
                if (ob.Length > 0) await s.Cs.WriteAsync(ob, 0, ob.Length).ConfigureAwait(false);
                byte[] cb = s.Cr.TakeBuffered();
                if (cb.Length > 0) await s.Origin.GetStream().WriteAsync(cb, 0, cb.Length).ConfigureAwait(false);
                await Relay(s.Client, s.Origin).ConfigureAwait(false);
                return false;
            }

            bool noBody = string.Equals(req.Method, "HEAD", StringComparison.OrdinalIgnoreCase) || resp.Status == 204 || resp.Status == 304;
            bool closeDelimited = false;
            if (!noBody)
            {
                if (resp.IsChunked) await s.Or.CopyChunkedAsync(s.Cs).ConfigureAwait(false);
                else if (resp.ContentLength >= 0) await s.Or.CopyExactAsync(s.Cs, resp.ContentLength).ConfigureAwait(false);
                else { await s.Or.CopyUntilCloseAsync(s.Cs).ConfigureAwait(false); closeDelimited = true; }
            }

            bool originKeep = !closeDelimited && resp.WantsKeepAlive();
            if (!originKeep) CloseOrigin(s);
            return clientKeep && originKeep;
        }

        async Task ForwardRequestBody(Session s, Request req, NetworkStream rs)
        {
            if (req.IsChunked) await s.Cr.CopyChunkedAsync(rs).ConfigureAwait(false);
            else if (req.ContentLength > 0) await s.Cr.CopyExactAsync(rs, req.ContentLength).ConfigureAwait(false);
        }

        bool OriginAlive(Session s)
        {
            try
            {
                if (s.Origin == null || !s.Origin.Connected || s.Or.Buffered > 0) return false;
                Socket sock = s.Origin.Client;
                return !(sock.Poll(0, SelectMode.SelectRead) && sock.Available == 0);   // máy chủ đã gửi FIN → đã đóng
            }
            catch { return false; }
        }

        async Task<bool> OpenOrigin(Session s, string host, int port, string key)
        {
            TcpClient c = await ConnectTarget(s.Cs, host, port).ConfigureAwait(false);
            if (c == null) return false;
            s.Origin = c;
            s.Or = new BufReader(c.GetStream(), false, !Quiet);
            s.OriginKey = key;
            return true;
        }

        void CloseOrigin(Session s)
        {
            if (s.Origin != null) Close(s.Origin);
            s.Origin = null; s.Or = null; s.OriginKey = null;
        }

        // Phân giải + kiểm tra an toàn + kết nối; lỗi thì tự trả 502/403 cho trình duyệt và trả null.
        async Task<TcpClient> ConnectTarget(NetworkStream cs, string host, int port)
        {
            ConnResult r = await ConnectCore(host, port).ConfigureAwait(false);
            if (r.Client != null) return r.Client;
            await Respond(cs, r.Fail == FailForbidden ? 403 : 502, r.Fail == FailForbidden ? "Forbidden" : "Bad Gateway");
            return null;
        }

        const int FailDns = 1, FailForbidden = 2, FailConnect = 3;

        sealed class ConnResult { public TcpClient Client; public int Fail; }

        // Phân giải + kiểm tra an toàn + kết nối. Lỗi → Client = null và Fail cho biết lý do.
        async Task<ConnResult> ConnectCore(string host, int port)
        {
            string target = host + ":" + port;
            IPAddress[] ips = null;
            try { ips = await _dns.ResolveAsync(host).ConfigureAwait(false); }
            catch (Exception ex) { Warn("DNS", L.T("Không phân giải được ") + host + ": " + Inner(ex).Message); }
            if (ips == null) return new ConnResult { Fail = FailDns };

            string why = Forbidden(ips, port);
            if (why != null) { Warn(L.T("Bảo mật"), L.T("Chặn ") + target + ": " + why); return new ConnResult { Fail = FailForbidden }; }

            TcpClient c = null;
            try { c = await Connect(ips, port, _cfg.ConnectTimeoutMs).ConfigureAwait(false); }
            catch (Exception ex) { Warn("Proxy", L.T("Không kết nối được ") + target + ": " + Inner(ex).Message); Inc(ref Stats.Errors); }
            if (c == null) return new ConnResult { Fail = FailConnect };
            _open[c] = 0;
            return new ConnResult { Client = c };
        }

        // ---------------- SOCKS5 (cùng cổng với HTTP; nhận ra qua byte đầu 0x05) ----------------

        static readonly byte[] SocksZeroAddr = { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 };

        async Task SocksReply(NetworkStream cs, byte code)
        {
            var r = (byte[])SocksZeroAddr.Clone();
            r[1] = code;
            try { await cs.WriteAsync(r, 0, r.Length).ConfigureAwait(false); } catch { }
        }

        async Task HandleSocks5(Session s)
        {
            const int T = 15000;
            NetworkStream cs = s.Cs;
            byte[] hdr = await s.Cr.ReadExactAsync(2, T).ConfigureAwait(false);   // VER, NMETHODS
            byte[] methods = await s.Cr.ReadExactAsync(hdr[1], T).ConfigureAwait(false);
            bool noAuth = Array.IndexOf(methods, (byte)0) >= 0, userPass = Array.IndexOf(methods, (byte)2) >= 0;

            if (_needAuth)
            {
                if (!userPass) { await cs.WriteAsync(new byte[] { 5, 0xFF }, 0, 2).ConfigureAwait(false); return; }
                await cs.WriteAsync(new byte[] { 5, 2 }, 0, 2).ConfigureAwait(false);
                byte[] av = await s.Cr.ReadExactAsync(2, T).ConfigureAwait(false);          // VER(1), ULEN
                byte[] user = await s.Cr.ReadExactAsync(av[1], T).ConfigureAwait(false);
                byte[] pl = await s.Cr.ReadExactAsync(1, T).ConfigureAwait(false);
                byte[] pass = await s.Cr.ReadExactAsync(pl[0], T).ConfigureAwait(false);
                string token = Convert.ToBase64String(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(user) + ":" + Encoding.UTF8.GetString(pass)));
                bool ok = av[0] == 1 && FixedTimeEquals(token, _authToken);
                if (!ok) await Task.Delay(1000).ConfigureAwait(false);
                await cs.WriteAsync(new byte[] { 1, (byte)(ok ? 0 : 1) }, 0, 2).ConfigureAwait(false);
                if (!ok) { Warn(L.T("Bảo mật"), L.T("SOCKS5: sai tên đăng nhập hoặc mật khẩu.")); return; }
            }
            else
            {
                if (!noAuth) { await cs.WriteAsync(new byte[] { 5, 0xFF }, 0, 2).ConfigureAwait(false); return; }
                await cs.WriteAsync(new byte[] { 5, 0 }, 0, 2).ConfigureAwait(false);
            }

            byte[] rq = await s.Cr.ReadExactAsync(4, T).ConfigureAwait(false);             // VER CMD RSV ATYP
            if (rq[0] != 5) return;
            string host; 
            switch (rq[3])
            {
                case 1: host = new IPAddress(await s.Cr.ReadExactAsync(4, T).ConfigureAwait(false)).ToString(); break;
                case 4: host = new IPAddress(await s.Cr.ReadExactAsync(16, T).ConfigureAwait(false)).ToString(); break;
                case 3:
                {
                    byte[] l = await s.Cr.ReadExactAsync(1, T).ConfigureAwait(false);
                    byte[] n = await s.Cr.ReadExactAsync(l[0], T).ConfigureAwait(false);
                    host = Encoding.ASCII.GetString(n);
                    break;
                }
                default: await SocksReply(cs, 8).ConfigureAwait(false); return;           // kiểu địa chỉ không hỗ trợ
            }
            byte[] pb = await s.Cr.ReadExactAsync(2, T).ConfigureAwait(false);
            int port = (pb[0] << 8) | pb[1];

            if (rq[1] != 1) { await SocksReply(cs, 7).ConfigureAwait(false); return; }     // chỉ hỗ trợ CONNECT (không có UDP)
            if (host.Length == 0 || host.Length > 253 || port == 0 || host.IndexOfAny(new[] { ' ', '\r', '\n', '\0', '/', '\\' }) >= 0)
            { await SocksReply(cs, 1).ConfigureAwait(false); return; }

            ConnResult r = await ConnectCore(host, port).ConfigureAwait(false);
            if (r.Client == null)
            {
                await SocksReply(cs, (byte)(r.Fail == FailForbidden ? 2 : r.Fail == FailDns ? 4 : 5)).ConfigureAwait(false);
                return;
            }
            byte[] leftover = s.Cr.TakeBuffered();
            await SocksReply(cs, 0).ConfigureAwait(false);
            Dbg("SOCKS5", host + ":" + port);
            await Tunnel(s, host, port, r.Client, leftover).ConfigureAwait(false);
        }

        // ---------------- Kết nối tới máy chủ đích (song song kiểu Happy Eyeballs) ----------------

        static async Task<TcpClient> Connect(IPAddress[] ips, int port, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            var pending = new List<Task<TcpClient>>();
            Exception last = null;
            int next = 0;
            while (true)
            {
                if (next < ips.Length) pending.Add(ConnectOne(ips[next++], port));
                if (pending.Count == 0) break;
                int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (remaining <= 0) break;
                // Nếu IP đầu chưa phản hồi sau 250 ms thì thử song song IP kế tiếp.
                var delay = Task.Delay(next < ips.Length ? Math.Min(250, remaining) : remaining);
                var all = new List<Task>(pending.Count + 1);
                foreach (var t in pending) all.Add(t);
                all.Add(delay);
                Task done = await Task.WhenAny(all).ConfigureAwait(false);
                if (done == delay) { if (next >= ips.Length) break; continue; }
                var ct = (Task<TcpClient>)done;
                pending.Remove(ct);
                if (ct.Status == TaskStatus.RanToCompletion)
                {
                    Abandon(pending);
                    return ct.Result;
                }
                last = ct.Exception != null ? ct.Exception.InnerException : null;
            }
            Abandon(pending);
            throw last ?? new TimeoutException(L.T("Hết thời gian kết nối"));
        }

        static void Abandon(List<Task<TcpClient>> pending)
        {
            foreach (var t in pending)
                t.ContinueWith(x => { if (x.Status == TaskStatus.RanToCompletion) x.Result.Close(); else { var e = x.Exception; } });
        }

        static async Task<TcpClient> ConnectOne(IPAddress ip, int port)
        {
            var c = new TcpClient(ip.AddressFamily);
            try
            {
                c.NoDelay = true;
                await c.ConnectAsync(ip, port).ConfigureAwait(false);
                return c;
            }
            catch { c.Close(); throw; }
        }

        // ---------------- Chuyển tiếp dữ liệu hai chiều ----------------

        async Task Relay(TcpClient a, TcpClient b)
        {
            var seen = new Activity();
            var up = Pump(a, b, true, seen);
            var down = Pump(b, a, false, seen);
            Task first = await Task.WhenAny(up, down).ConfigureAwait(false);
            Task rest = first == up ? down : up;
            while (!rest.IsCompleted)
            {
                long before = Interlocked.Read(ref seen.Ticks);
                using (var stop = new CancellationTokenSource())
                {
                    await Task.WhenAny(rest, Task.Delay(HalfCloseIdleMs, stop.Token)).ConfigureAwait(false);
                    stop.Cancel();
                }
                if (!rest.IsCompleted && Interlocked.Read(ref seen.Ticks) == before) { Close(a); Close(b); break; }
            }
            await rest.ConfigureAwait(false);
        }

        async Task Pump(TcpClient from, TcpClient to, bool upload, Activity seen)
        {
            var buf = new byte[RelayBuffer];
            try
            {
                var src = from.GetStream();
                var dst = to.GetStream();
                int n;
                while ((n = await src.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf, 0, n).ConfigureAwait(false);
                    Interlocked.Increment(ref seen.Ticks);
                    if (upload) Add(ref Stats.BytesUp, n); else Add(ref Stats.BytesDown, n);
                }
                // Bên này đã gửi xong: báo cho bên kia (half-close), chờ chiều ngược lại kết thúc.
                try { to.Client.Shutdown(SocketShutdown.Send); } catch { }
            }
            catch
            {
                // Một chiều lỗi thì đóng cả hai để chiều còn lại không bị treo.
                Close(from); Close(to);
            }
        }

        void Close(TcpClient c)
        {
            byte b;
            _open.TryRemove(c, out b);
            try { c.Close(); } catch { }
        }

        // ---------------- Bảo mật ----------------

        bool CheckAuth(Request req)
        {
            string v = req.Header("Proxy-Authorization");
            if (v == null || !v.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
            return FixedTimeEquals(v.Substring(6).Trim(), _authToken);
        }

        static bool FixedTimeEquals(string a, string b)
        {
            int diff = a.Length ^ b.Length;
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        string Forbidden(IPAddress[] ips, int port)
        {
            foreach (var raw in ips)
            {
                // ::ffff:127.0.0.1 và 0.0.0.0 / :: cũng là máy này, không được lọt qua kiểm tra.
                IPAddress ip = raw.IsIPv4MappedToIPv6 ? raw.MapToIPv4() : raw;
                bool any = ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any);
                if ((any || IPAddress.IsLoopback(ip)) && port == ActualPort) return L.T("vòng lặp proxy");
                if (_cfg.AllowLan && _cfg.BlockPrivateTargets && (any || IsPrivate(ip))) return L.T("địa chỉ mạng nội bộ");
            }
            return null;
        }

        static bool IsPrivate(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
                byte f = ip.GetAddressBytes()[0];
                return (f & 0xFE) == 0xFC; // fc00::/7
            }
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10 || b[0] == 0 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }

        static string[] ParseBypass(string raw)
        {
            var list = new List<string>();
            foreach (string s in (raw ?? "").Split(new[] { ';', ',', '\n', '\r', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                list.Add(s.Trim().ToLowerInvariant());
            return list.ToArray();
        }

        bool IsBypassed(string host)
        {
            host = host.ToLowerInvariant();
            foreach (string p in _bypass)
            {
                if (p.StartsWith("*.")) { if (host.EndsWith(p.Substring(1)) || host == p.Substring(2)) return true; }
                else if (host == p || host.EndsWith("." + p)) return true;
            }
            return false;
        }

        // ---------------- Tiện ích ----------------

        static Task Respond(NetworkStream s, int code, string reason)
        {
            return RespondRaw(s, "HTTP/1.1 " + code + " " + reason + "\r\nContent-Type: text/plain\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        }

        static async Task RespondRaw(NetworkStream s, string text)
        {
            byte[] b = Encoding.ASCII.GetBytes(text);
            try { await s.WriteAsync(b, 0, b.Length).ConfigureAwait(false); } catch { }
        }

        static Exception Inner(Exception e)
        {
            while ((e is AggregateException || e is System.Net.Http.HttpRequestException || e is WebException) && e.InnerException != null) e = e.InnerException;
            return e;
        }
    }

    // Yêu cầu HTTP gửi tới proxy (CONNECT hoặc HTTP thường).
    public sealed class Request
    {
        public string Method, Target, Version;
        public List<KeyValuePair<string, string>> Headers = new List<KeyValuePair<string, string>>();
        public long ContentLength = -1;
        public bool IsChunked;
        string _path = "/";

        public bool IsConnect { get { return string.Equals(Method, "CONNECT", StringComparison.OrdinalIgnoreCase); } }
        public bool Expect100 { get { return HttpUtil.HasToken(Header("Expect"), "100-continue"); } }
        public bool IsUpgrade { get { return HttpUtil.HasToken(Header("Connection"), "upgrade") && Header("Upgrade") != null; } }

        public static Request Parse(byte[] buf, int len)
        {
            // Từ chối CR/LF lẻ và byte NUL: kẻ xấu hay dùng chúng để "lách" header (request smuggling).
            for (int i = 0; i < len; i++)
            {
                byte c = buf[i];
                if (c == 0) return null;
                if (c == (byte)'\n' && (i == 0 || buf[i - 1] != (byte)'\r')) return null;
                if (c == (byte)'\r' && (i + 1 >= len || buf[i + 1] != (byte)'\n')) return null;
            }
            string text = HttpUtil.Latin1.GetString(buf, 0, len);
            string[] lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] first = lines[0].Split(' ');
            if (first.Length != 3 || !first[2].StartsWith("HTTP/1.")) return null;
            var r = new Request { Method = first[0], Target = first[1], Version = first[2] };
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
                int c = lines[i].IndexOf(':');
                if (c <= 0) return null;
                r.Headers.Add(new KeyValuePair<string, string>(lines[i].Substring(0, c).Trim(), lines[i].Substring(c + 1).Trim()));
            }
            return r;
        }

        // Kiểm tra cách khai báo độ dài thân: sai/mâu thuẫn thì từ chối (chống request smuggling).
        public bool Validate()
        {
            long cl = -1;
            bool seen = false;
            foreach (var h in Headers)
            {
                if (!string.Equals(h.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                long v;
                if (!long.TryParse(h.Value, NumberStyles.None, CultureInfo.InvariantCulture, out v)) return false;
                if (seen && v != cl) return false;
                cl = v; seen = true;
            }
            string te = Header("Transfer-Encoding");
            IsChunked = false;
            if (te != null)
            {
                if (!string.Equals(te.Trim(), "chunked", StringComparison.OrdinalIgnoreCase) || seen) return false;
                IsChunked = true;
            }
            ContentLength = cl;
            return true;
        }

        public bool WantsKeepAlive()
        {
            string c = Header("Connection");
            if (Version == "HTTP/1.0") return HttpUtil.HasToken(c, "keep-alive") || HttpUtil.HasToken(Header("Proxy-Connection"), "keep-alive");
            return !HttpUtil.HasToken(c, "close");
        }

        public string Header(string name) { return HttpUtil.Get(Headers, name); }

        public bool ResolveTarget(out string host, out int port)
        {
            host = null; port = 0;
            string authority;
            if (IsConnect) { authority = Target; port = 443; }
            else if (Target.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                string rest = Target.Substring(7);
                int slash = rest.IndexOf('/');
                authority = slash < 0 ? rest : rest.Substring(0, slash);
                _path = slash < 0 ? "/" : rest.Substring(slash);
                port = 80;
            }
            else if (Target.StartsWith("/")) { authority = Header("Host"); _path = Target; port = 80; }
            else return false;
            if (string.IsNullOrEmpty(authority)) return false;
            int at = authority.LastIndexOf('@');
            if (at >= 0) authority = authority.Substring(at + 1);

            string portStr = null;
            if (authority.StartsWith("["))
            {
                int close = authority.IndexOf(']');
                if (close < 0) return false;
                host = authority.Substring(1, close - 1);
                if (close + 1 < authority.Length && authority[close + 1] == ':') portStr = authority.Substring(close + 2);
            }
            else
            {
                int colon = authority.LastIndexOf(':');
                if (colon >= 0) { host = authority.Substring(0, colon); portStr = authority.Substring(colon + 1); }
                else host = authority;
            }
            if (portStr != null && (!int.TryParse(portStr, out port) || port < 1 || port > 65535)) return false;
            return ValidHost(host);
        }

        static bool ValidHost(string h)
        {
            if (string.IsNullOrEmpty(h) || h.Length > 253) return false;
            IPAddress ip;
            if (IPAddress.TryParse(h, out ip)) return true;
            foreach (char c in h)
                if (!(char.IsLetterOrDigit(c) && c < 128) && c != '-' && c != '.' && c != '_') return false;
            return true;
        }

        // Chuyển "GET http://a.com/x" thành "GET /x", bỏ header riêng của proxy.
        // keepAlive=false → báo máy chủ đóng sau phản hồi; true → giữ kết nối để dùng cho yêu cầu kế tiếp.
        public byte[] BuildOriginRequest(bool keepAlive)
        {
            var sb = new StringBuilder();
            sb.Append(Method).Append(' ').Append(_path).Append(' ').Append(Version).Append("\r\n");
            bool upgrade = IsUpgrade;
            foreach (var h in Headers)
            {
                string k = h.Key;
                if (Eq(k, "Proxy-Connection") || Eq(k, "Proxy-Authorization") || Eq(k, "Keep-Alive") || Eq(k, "Expect")) continue;
                if (!upgrade && Eq(k, "Connection")) continue;
                sb.Append(k).Append(": ").Append(h.Value).Append("\r\n");
            }
            if (!upgrade)
            {
                if (!keepAlive) sb.Append("Connection: close\r\n");
                else if (Version == "HTTP/1.0") sb.Append("Connection: keep-alive\r\n");
            }
            sb.Append("\r\n");
            return HttpUtil.Latin1.GetBytes(sb.ToString());
        }

        static bool Eq(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }
}
