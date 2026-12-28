// Bộ kiểm thử offline: không cần internet, không đụng proxy hay cài đặt Windows.
// Chạy: powershell -ExecutionPolicy Bypass -File tests\run.ps1 [-Soak]
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ClearTunnel;

static class Tests
{
    static int _pass, _fail, _skip;

    static void Check(string name, bool ok, string detail = "")
    {
        if (ok) _pass++; else _fail++;
        Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + name + (ok || detail == "" ? "" : "  -> " + detail));
    }

    static void Run(string name, Action test)
    {
        try { test(); }
        catch (Exception ex) { Check(name, false, ex.GetBaseException().Message); }
    }

    static int Main(string[] args)
    {
        string root = args.Length > 0 ? args[0] : ".";
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        L.Set("vi");
        Console.WriteLine("Unit");
        Run("desync", DesyncKeepsBytes);
        Run("sni", SniParser);
        Run("dns", DnsWireTests);
        Run("request", RequestParsing);
        Run("response", ResponseParsing);
        Run("strategy", StrategyKeys);
        Run("i18n", () => Translations(root));

        Console.WriteLine("Integration");
        Run("http", HttpKeepAlive);
        Run("connect", ConnectAndSocks);
        Run("auth", LanAuthAndPrivateBlock);
        Run("halfclose", HalfCloseTimeout);
        Run("limit", ClientLimit);
        Run("auto", AutoModeLearns);
        Run("hedge-slow", HedgeKeepsSlowDirect);
        Run("prefer-tcp", AutoPrefersTcpOnly);
        Run("new-modes", NewModesKeepBytes);
        Run("dns-parallel", DohParallelAndStale);
        if (Array.IndexOf(args, "--soak") >= 0) Run("soak", Soak);

        Console.WriteLine("\n" + _pass + " passed, " + _fail + " failed, " + _skip + " skipped");
        return _fail == 0 ? 0 : 1;
    }

    // ---------------- Dữ liệu mẫu ----------------

    static byte[] ClientHello(string host)
    {
        var name = Encoding.ASCII.GetBytes(host);
        var ext = new List<byte> { 0, 0, 0, (byte)(name.Length + 5), 0, (byte)(name.Length + 3), 0, 0, (byte)name.Length };
        ext.AddRange(name);
        var body = new List<byte> { 3, 3 };
        body.AddRange(new byte[32]);                       // random
        body.Add(0);                                       // session id
        body.AddRange(new byte[] { 0, 2, 0x13, 0x01 });    // cipher suites
        body.AddRange(new byte[] { 1, 0 });                // compression
        body.Add((byte)(ext.Count >> 8)); body.Add((byte)ext.Count);
        body.AddRange(ext);
        var hs = new List<byte> { 1, 0, (byte)(body.Count >> 8), (byte)body.Count };
        hs.AddRange(body);
        var rec = new List<byte> { 0x16, 3, 1, (byte)(hs.Count >> 8), (byte)hs.Count };
        rec.AddRange(hs);
        return rec.ToArray();
    }

    static string Join(IEnumerable<ArraySegment<byte>> parts)
    {
        var all = new List<byte>();
        foreach (var p in parts) for (int i = 0; i < p.Count; i++) all.Add(p.Array[p.Offset + i]);
        return Convert.ToBase64String(all.ToArray());
    }

    // Ghép nội dung các bản ghi TLS lại: phải đúng bằng nội dung bản ghi gốc.
    static byte[] Unrecord(byte[] d)
    {
        var all = new List<byte>();
        for (int p = 0; p + 5 <= d.Length; )
        {
            int n = (d[p + 3] << 8) | d[p + 4];
            for (int i = 0; i < n; i++) all.Add(d[p + 5 + i]);
            p += 5 + n;
        }
        return all.ToArray();
    }

    // ---------------- Unit ----------------

    static void DesyncKeepsBytes()
    {
        byte[] hello = ClientHello("store.steampowered.com");
        string payload = Convert.ToBase64String(Unrecord(hello));
        foreach (DesyncMode m in Enum.GetValues(typeof(DesyncMode)))
        {
            if (m == DesyncMode.Auto) continue;
            var parts = Desync.SplitTls(hello, hello.Length, m, 4);
            byte[] sent = Convert.FromBase64String(Join(parts));
            Check("desync " + m + ": nội dung handshake không đổi", Convert.ToBase64String(Unrecord(sent)) == payload);
            if (m != DesyncMode.Off) Check("desync " + m + ": có tách thành nhiều mảnh", parts.Count > 1);
        }
        var rng = new Random(1);
        bool ok = true; string why = "";
        for (int i = 0; i < 3000; i++)
        {
            byte[] junk = new byte[rng.Next(2, 200)];
            rng.NextBytes(junk);
            if (i % 2 == 0) { junk[0] = 0x16; if (junk.Length > 5) { junk[1] = 3; junk[5] = 1; } }
            foreach (DesyncMode m in Enum.GetValues(typeof(DesyncMode)))
            {
                try { Desync.SplitTls(junk, junk.Length, m, 1); }
                catch (Exception ex) { ok = false; why = m + ": " + ex.GetType().Name; }
            }
        }
        Check("desync: dữ liệu rác không làm sập", ok, why);
    }

    static void SniParser()
    {
        byte[] hello = ClientHello("example.org");
        var s = TlsHello.FindSni(hello, hello.Length);
        Check("sni: đọc đúng tên miền", s.Found && s.Host == "example.org");
        bool ok = true;
        for (int n = 0; n < hello.Length; n++) { try { TlsHello.FindSni(hello, n); } catch { ok = false; } }
        Check("sni: gói bị cắt ở mọi vị trí không làm sập", ok);
    }

    static void DnsWireTests()
    {
        byte[] q = DnsWire.BuildQuery("a.example.com", 1);
        var answer = new List<byte>(q);
        answer[7] = 1;
        answer.AddRange(new byte[] { 0xC0, 12, 0, 1, 0, 1, 0, 0, 0, 120, 0, 4, 93, 184, 216, 34 });
        var a = DnsWire.Parse(answer.ToArray(), 1);
        Check("dns: đọc bản ghi A và TTL", a.Addresses.Count == 1 && a.Addresses[0].ToString() == "93.184.216.34" && a.Ttl == 120);
        var rng = new Random(2);
        int crashed = 0;
        for (int i = 0; i < 3000; i++)
        {
            byte[] bad = answer.ToArray();
            for (int k = 0; k < 4; k++) bad[rng.Next(bad.Length)] = (byte)rng.Next(256);
            try { DnsWire.Parse(bad, 1); }
            catch (IndexOutOfRangeException) { crashed++; }
            catch (ArgumentException) { crashed++; }
            catch (Exception) { }                           // lỗi có kiểm soát
        }
        Check("dns: gói hỏng không gây truy cập ngoài mảng", crashed == 0, crashed + " lần");
    }

    static Request Req(string text)
    {
        byte[] b = Encoding.ASCII.GetBytes(text);
        return Request.Parse(b, b.Length);
    }

    static void RequestParsing()
    {
        Check("request: từ chối LF lẻ", Req("GET / HTTP/1.1\nHost: a\r\n\r\n") == null);
        var r = Req("POST http://a.com/ HTTP/1.1\r\nContent-Length: 3\r\nTransfer-Encoding: chunked\r\n\r\n");
        Check("request: từ chối Content-Length + chunked", r != null && !r.Validate());
        r = Req("POST http://a.com/ HTTP/1.1\r\nContent-Length: 3\r\nContent-Length: 4\r\n\r\n");
        Check("request: từ chối hai Content-Length khác nhau", r != null && !r.Validate());
        string host; int port;
        r = Req("GET http://user@[::1]:81/x HTTP/1.1\r\n\r\n");
        Check("request: đọc đích IPv6 kèm cổng", r.ResolveTarget(out host, out port) && host == "::1" && port == 81);
        r = Req("CONNECT a.com:99999 HTTP/1.1\r\n\r\n");
        Check("request: từ chối cổng sai", !r.ResolveTarget(out host, out port));
    }

    static void ResponseParsing()
    {
        var r = ResponseHead.Parse(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: -5\r\n\r\n"));
        Check("response: độ dài lạ thì đọc tới khi đóng", r != null && r.ContentLength == -1);
    }

    static void StrategyKeys()
    {
        Check("strategy: gộp theo tên miền gốc", StrategyStore.KeyFor("a.b.steampowered.com") == "steampowered.com");
        Check("strategy: giữ 3 nhãn cho .com.vn", StrategyStore.KeyFor("www.abc.com.vn") == "abc.com.vn");
    }

    static void Translations(string root)
    {
        var type = typeof(L).Assembly.GetType("ClearTunnel.Strings");
        var dict = (IDictionary)type.GetField("En").GetValue(null);
        var missing = new List<string>();
        foreach (string f in Directory.GetFiles(Path.Combine(root, "src"), "*.cs"))
            foreach (Match m in Regex.Matches(File.ReadAllText(f), "L\\.T\\(\"((?:[^\"\\\\]|\\\\.)*)\"\\)"))
            {
                string key = Regex.Unescape(m.Groups[1].Value);
                if (key != "..." && !dict.Contains(key)) missing.Add(Path.GetFileName(f) + ": " + key);
            }
        Check("i18n: mọi chuỗi L.T đều có bản English", missing.Count == 0, string.Join(" | ", missing.ToArray()));
    }

    // ---------------- Máy chủ giả ----------------

    sealed class Server : IDisposable
    {
        readonly TcpListener _l;
        public readonly int Port;
        public Server(Func<TcpClient, NetworkStream, Task> handle, int port = 0)
        {
            _l = new TcpListener(IPAddress.Loopback, port);
            _l.Start();
            Port = ((IPEndPoint)_l.LocalEndpoint).Port;
            var _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient c;
                    try { c = await _l.AcceptTcpClientAsync(); } catch { return; }
                    var __ = Task.Run(async () => { try { using (c) await handle(c, c.GetStream()); } catch { } });
                }
            });
        }
        public void Dispose() { _l.Stop(); }
    }

    static async Task<string> ReadHead(Stream s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (!sb.ToString().EndsWith("\r\n\r\n"))
        {
            if (await s.ReadAsync(one, 0, 1) <= 0) return sb.ToString();
            sb.Append((char)one[0]);
        }
        return sb.ToString();
    }

    static byte[] ReadN(Stream s, int n)
    {
        var b = new byte[n];
        for (int got = 0; got < n; )
        {
            int k = s.Read(b, got, n - got);
            if (k <= 0) throw new EndOfStreamException();
            got += k;
        }
        return b;
    }

    static string Head(Stream s) { return ReadHead(s).GetAwaiter().GetResult(); }
    static void Send(Stream s, string text) { byte[] b = Encoding.ASCII.GetBytes(text); s.Write(b, 0, b.Length); }
    static void Send(Stream s, params byte[] b) { s.Write(b, 0, b.Length); }

    static Server HttpOrigin()
    {
        return new Server(async (c, s) =>
        {
            while (true)
            {
                string head = await ReadHead(s);
                if (head.Length == 0) return;
                string resp = head.StartsWith("GET /chunked")
                    ? "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n"
                    : "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok";
                byte[] b = Encoding.ASCII.GetBytes(resp);
                await s.WriteAsync(b, 0, b.Length);
            }
        });
    }

    static Server Echo()
    {
        return new Server(async (c, s) => { await s.CopyToAsync(s); });
    }

    static Config Cfg()
    {
        return new Config { Port = 0, EnableDoh = false, ProbeTimeoutMs = 1000, AutoSystemProxy = false };
    }

    static ProxyServer Proxy(Config cfg, StrategyStore store = null)
    {
        var p = new ProxyServer(cfg, new DnsResolver(cfg), store) { Quiet = true };
        p.Start();
        return p;
    }

    static TcpClient Dial(int port)
    {
        var c = new TcpClient();
        c.Connect(IPAddress.Loopback, port);
        c.GetStream().ReadTimeout = 8000;
        return c;
    }

    // ---------------- Integration ----------------

    static void HttpKeepAlive()
    {
        using (var origin = HttpOrigin())
        {
            var p = Proxy(Cfg());
            try
            {
                using (var c = Dial(p.ActualPort))
                {
                    var s = c.GetStream();
                    int ok = 0;
                    for (int i = 0; i < 20; i++)
                    {
                        Send(s, "GET http://127.0.0.1:" + origin.Port + "/ HTTP/1.1\r\nHost: x\r\n\r\n");
                        if (Head(s).StartsWith("HTTP/1.1 200") && Encoding.ASCII.GetString(ReadN(s, 2)) == "ok") ok++;
                    }
                    Check("http: 20 yêu cầu trên một kết nối", ok == 20, ok + "/20");
                    Send(s, "GET http://127.0.0.1:" + origin.Port + "/chunked HTTP/1.1\r\nHost: x\r\n\r\n");
                    Head(s);
                    Check("http: phản hồi chunked nguyên vẹn", Encoding.ASCII.GetString(ReadN(s, 15)) == "5\r\nhello\r\n0\r\n\r\n");
                }
                using (var c = Dial(p.ActualPort))
                {
                    Send(c.GetStream(), "GET http://127.0.0.1:" + p.ActualPort + "/ HTTP/1.1\r\nHost: x\r\n\r\n");
                    Check("http: tự gọi chính mình bị chặn (403)", Head(c.GetStream()).StartsWith("HTTP/1.1 403"));
                }
                using (var c = Dial(p.ActualPort))
                {
                    Send(c.GetStream(), "GET http://[::ffff:127.0.0.1]:" + p.ActualPort + "/ HTTP/1.1\r\nHost: x\r\n\r\n");
                    Check("http: giả dạng localhost kiểu IPv6 cũng bị chặn", Head(c.GetStream()).StartsWith("HTTP/1.1 403"));
                }
            }
            finally { p.Stop(); }
        }
    }

    static byte[] SocksRequest(int port) { return new byte[] { 5, 1, 0, 1, 127, 0, 0, 1, (byte)(port >> 8), (byte)port }; }

    static void ConnectAndSocks()
    {
        using (var echo = Echo())
        {
            var p = Proxy(Cfg());
            try
            {
                using (var c = Dial(p.ActualPort))
                {
                    var s = c.GetStream();
                    Send(s, "CONNECT 127.0.0.1:" + echo.Port + " HTTP/1.1\r\n\r\n");
                    bool up = Head(s).StartsWith("HTTP/1.1 200");
                    Send(s, "ping");
                    Check("connect: đường hầm hai chiều", up && Encoding.ASCII.GetString(ReadN(s, 4)) == "ping");
                }
                using (var c = Dial(p.ActualPort))
                {
                    var s = c.GetStream();
                    Send(s, 5, 1, 0);
                    bool hello = ReadN(s, 2)[1] == 0;
                    Send(s, SocksRequest(echo.Port));
                    bool up = ReadN(s, 10)[1] == 0;
                    Send(s, "pong");
                    Check("socks5: CONNECT và chuyển dữ liệu", hello && up && Encoding.ASCII.GetString(ReadN(s, 4)) == "pong");
                }
                using (var c = Dial(p.ActualPort))
                {
                    var s = c.GetStream();
                    Send(s, 5, 1, 0); ReadN(s, 2);
                    Send(s, 5, 2, 0, 1, 127, 0, 0, 1, 0, 80);
                    Check("socks5: từ chối lệnh BIND", ReadN(s, 10)[1] == 7);
                }
            }
            finally { p.Stop(); }
        }
    }

    static void LanAuthAndPrivateBlock()
    {
        using (var echo = Echo())
        {
            var cfg = Cfg();
            cfg.AllowLan = true; cfg.ProxyUser = "test"; cfg.SetProxyPassword("test-only-password");
            var p = Proxy(cfg);
            try
            {
                using (var c = Dial(p.ActualPort))
                {
                    Send(c.GetStream(), "CONNECT 127.0.0.1:" + echo.Port + " HTTP/1.1\r\n\r\n");
                    Check("auth: không có mật khẩu → 407", Head(c.GetStream()).StartsWith("HTTP/1.1 407"));
                }
                using (var c = Dial(p.ActualPort))
                {
                    var sw = Stopwatch.StartNew();
                    Send(c.GetStream(), "CONNECT 127.0.0.1:" + echo.Port + " HTTP/1.1\r\nProxy-Authorization: Basic eDp5\r\n\r\n");
                    bool refused = Head(c.GetStream()).StartsWith("HTTP/1.1 407");
                    Check("auth: sai mật khẩu → 407 sau khoảng 1 giây", refused && sw.ElapsedMilliseconds >= 900, sw.ElapsedMilliseconds + " ms");
                }
                string token = Convert.ToBase64String(Encoding.UTF8.GetBytes("test:test-only-password"));
                foreach (string target in new[] { "127.0.0.1", "[::ffff:127.0.0.1]", "0.0.0.0", "192.168.1.1" })
                    using (var c = Dial(p.ActualPort))
                    {
                        Send(c.GetStream(), "CONNECT " + target + ":" + echo.Port + " HTTP/1.1\r\nProxy-Authorization: Basic " + token + "\r\n\r\n");
                        Check("lan: chặn đích nội bộ " + target, Head(c.GetStream()).StartsWith("HTTP/1.1 403"));
                    }
            }
            finally { p.Stop(); }
        }
    }

    static void HalfCloseTimeout()
    {
        // Máy chủ nhận xong rồi im lặng mãi.
        using (var mute = new Server(async (c, s) => { await Task.Delay(30000); }))
        {
            var p = new ProxyServer(Cfg(), new DnsResolver(Cfg())) { Quiet = true, HalfCloseIdleMs = 1000 };
            p.Start();
            try
            {
                using (var c = Dial(p.ActualPort))
                {
                    var s = c.GetStream();
                    Send(s, "CONNECT 127.0.0.1:" + mute.Port + " HTTP/1.1\r\n\r\n");
                    Head(s);
                    c.Client.Shutdown(SocketShutdown.Send);
                    var sw = Stopwatch.StartNew();
                    int n;
                    try { n = s.Read(new byte[1], 0, 1); } catch (IOException) { n = sw.ElapsedMilliseconds < 7000 ? 0 : -1; }
                    Check("halfclose: kết nối treo được đóng", n == 0 && sw.ElapsedMilliseconds < 7000, sw.ElapsedMilliseconds + " ms");
                }
            }
            finally { p.Stop(); }
        }
    }

    static void ClientLimit()
    {
        var p = new ProxyServer(Cfg(), new DnsResolver(Cfg())) { Quiet = true, MaxClients = 3 };
        p.Start();
        var held = new List<TcpClient>();
        try
        {
            for (int i = 0; i < 3; i++) held.Add(Dial(p.ActualPort));
            Thread.Sleep(300);
            using (var extra = Dial(p.ActualPort))
            {
                int n;
                try { n = extra.GetStream().Read(new byte[1], 0, 1); } catch (IOException) { n = 0; }
                Check("limit: kết nối vượt giới hạn bị đóng", n == 0);
            }
        }
        finally { foreach (var c in held) c.Close(); p.Stop(); }
    }

    // Giả lập DPI: ClientHello nằm trọn trong một bản ghi TLS thì im lặng (bị chặn), còn bị chia thì trả ServerHello.
    static void AutoModeLearns()
    {
        Server fake;
        try
        {
            fake = new Server(async (c, s) =>
            {
                var head = new byte[5];
                for (int got = 0; got < 5; ) { int k = await s.ReadAsync(head, got, 5 - got); if (k <= 0) return; got += k; }
                int first = (head[3] << 8) | head[4];
                if (first >= ClientHello("blocked.test").Length - 5) { await Task.Delay(10000); return; }
                byte[] reply = { 0x16, 3, 3, 0, 1, 0 };
                await s.WriteAsync(reply, 0, reply.Length);
                await Task.Delay(1500);
            }, 8443);
        }
        catch (SocketException) { _skip++; Console.WriteLine("  SKIP  auto: cổng 8443 đang bận"); return; }

        using (fake)
        {
            var store = new StrategyStore(null);
            var cfg = Cfg(); cfg.ProbeTimeoutMs = 5000;
            var p = new ProxyServer(cfg, new DnsResolver(cfg), store) { Quiet = true, HedgeDelayMs = 200 };
            p.Start();
            try
            {
                using (var c = Dial(p.ActualPort))
                {
                    var s = c.GetStream();
                    Send(s, "CONNECT 127.0.0.1:8443 HTTP/1.1\r\n\r\n");
                    Head(s);
                    var sw = Stopwatch.StartNew();
                    Send(s, ClientHello("blocked.test"));
                    byte[] r = ReadN(s, 6);
                    Check("auto: không chờ hết 5 giây mới đổi cách", sw.ElapsedMilliseconds < 1500, sw.ElapsedMilliseconds + " ms");
                    int mode;
                    bool learned = store.TryGet("127.0.0.1", out mode);
                    Check("auto: tự đổi cách và nhận được ServerHello", r[0] == 0x16);
                    Check("auto: nhớ chia bản ghi TLS cho lần sau", learned && mode == (int)DesyncMode.TlsRecordSplit, "mode " + mode);
                }
            }
            finally { p.Stop(); }
        }
    }

    // Máy chủ chậm nhưng không bị chặn: thử song song không được làm app tưởng nhầm và nhớ cách tách.
    static void HedgeKeepsSlowDirect()
    {
        Server slow;
        try
        {
            slow = new Server(async (c, s) =>
            {
                var b = new byte[4096];
                if (await s.ReadAsync(b, 0, b.Length) <= 0) return;
                await Task.Delay(600);
                byte[] reply = { 0x16, 3, 3, 0, 1, 0 };
                await s.WriteAsync(reply, 0, reply.Length);
                await Task.Delay(1500);
            }, 8443);
        }
        catch (SocketException) { _skip++; Console.WriteLine("  SKIP  hedge: cổng 8443 đang bận"); return; }

        using (slow)
        {
            var store = new StrategyStore(null);
            var cfg = Cfg(); cfg.ProbeTimeoutMs = 5000;
            var p = new ProxyServer(cfg, new DnsResolver(cfg), store) { Quiet = true, HedgeDelayMs = 200 };
            p.Start();
            try
            {
                using (var c = Dial(p.ActualPort))
                {
                    var s = c.GetStream();
                    Send(s, "CONNECT 127.0.0.1:8443 HTTP/1.1\r\n\r\n");
                    Head(s);
                    Send(s, ClientHello("slow.test"));
                    ReadN(s, 6);
                    int mode;
                    Check("hedge: máy chủ chậm vẫn được nhớ là đi thẳng", store.TryGet("127.0.0.1", out mode) && mode == (int)DesyncMode.Off, "mode " + mode);
                }
            }
            finally { p.Stop(); }
        }
    }

    // Máy chủ trả lời cả hai cách: app phải chọn cách chỉ cắt TCP (máy chủ nhận y nguyên), dù chia bản ghi trả lời trước.
    static void AutoPrefersTcpOnly()
    {
        Server fake;
        int full = ClientHello("picky.test").Length - 5;
        try
        {
            fake = new Server(async (c, s) =>
            {
                var b = new byte[4096];
                int n = await s.ReadAsync(b, 0, b.Length);
                if (n <= 0 || n == full + 5) { await Task.Delay(10000); return; }          // đi thẳng: bị chặn
                byte marker = 1;
                if (n >= 5) marker = 0;                                                     // chia bản ghi
                else await Task.Delay(300);                                                 // cắt TCP: trả lời chậm hơn chút
                byte[] reply = { 0x16, 3, 3, 0, 1, marker };
                await s.WriteAsync(reply, 0, reply.Length);
                await Task.Delay(1500);
            }, 8443);
        }
        catch (SocketException) { _skip++; Console.WriteLine("  SKIP  prefer: cổng 8443 đang bận"); return; }

        using (fake)
        {
            var store = new StrategyStore(null);
            var cfg = Cfg(); cfg.ProbeTimeoutMs = 5000; cfg.SplitDelayMs = 100;
            var p = new ProxyServer(cfg, new DnsResolver(cfg), store) { Quiet = true, HedgeDelayMs = 200 };
            p.Start();
            try
            {
                using (var c = Dial(p.ActualPort))
                {
                    var s = c.GetStream();
                    Send(s, "CONNECT 127.0.0.1:8443 HTTP/1.1\r\n\r\n");
                    Head(s);
                    Send(s, ClientHello("picky.test"));
                    byte[] r = ReadN(s, 6);
                    int mode;
                    bool learned = store.TryGet("127.0.0.1", out mode);
                    Check("prefer: chọn cách cắt TCP thay vì chia bản ghi", r[5] == 1 && learned && (mode == (int)DesyncMode.SniSplit || mode == (int)DesyncMode.FirstByte), "mode " + mode);
                }
            }
            finally { p.Stop(); }
        }
    }

    // Đảo thứ tự (TTL) và byte khẩn: máy chủ phải nhận đúng nguyên văn ClientHello, không thừa không thiếu.
    static void NewModesKeepBytes()
    {
        byte[] hello = ClientHello("example.org");
        foreach (DesyncMode m in new[] { DesyncMode.Disorder, DesyncMode.Oob })
        {
            var got = new MemoryStream();
            var finished = new ManualResetEvent(false);
            Server sink;
            try
            {
                sink = new Server(async (c, s) =>
                {
                    var b = new byte[4096];
                    int n;
                    while (got.Length < hello.Length && (n = await s.ReadAsync(b, 0, b.Length)) > 0) got.Write(b, 0, n);
                    await Task.Delay(300);
                    while (c.Available > 0 && (n = await s.ReadAsync(b, 0, b.Length)) > 0) got.Write(b, 0, n);
                    finished.Set();
                }, 8443);
            }
            catch (SocketException) { _skip++; Console.WriteLine("  SKIP  " + m + ": cổng 8443 đang bận"); return; }

            using (sink)
            {
                var cfg = Cfg(); cfg.Mode = (int)m;
                var p = Proxy(cfg);
                try
                {
                    using (var c = Dial(p.ActualPort))
                    {
                        var s = c.GetStream();
                        Send(s, "CONNECT 127.0.0.1:8443 HTTP/1.1\r\n\r\n");
                        Head(s);
                        Send(s, hello);
                        finished.WaitOne(8000);
                        Check(m + ": máy chủ nhận đúng nguyên văn", Convert.ToBase64String(got.ToArray()) == Convert.ToBase64String(hello),
                              got.Length + "/" + hello.Length + " byte");
                    }
                }
                finally { p.Stop(); }
            }
        }
    }

    // Máy chủ DoH giả (HTTP thường, chậm 500 ms mỗi truy vấn).
    static void DohParallelAndStale()
    {
        int queries = 0;
        using (var doh = new Server(async (c, s) =>
        {
            while (true)
            {
                string head = await ReadHead(s);
                var m = Regex.Match(head, "Content-Length: (\\d+)");
                if (!m.Success) return;
                var q = new byte[int.Parse(m.Groups[1].Value)];
                for (int got = 0; got < q.Length; ) { int k = await s.ReadAsync(q, got, q.Length - got); if (k <= 0) return; got += k; }
                Interlocked.Increment(ref queries);
                await Task.Delay(500);
                var a = new List<byte>(q);
                a[2] = 0x81; a[3] = 0x80; a[7] = 1;
                a.AddRange(new byte[] { 0xC0, 12, 0, 1, 0, 1, 0, 0, 0, 1, 0, 4, 10, 0, 0, 1 });
                byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/dns-message\r\nContent-Length: " + a.Count + "\r\n\r\n");
                await s.WriteAsync(h, 0, h.Length);
                await s.WriteAsync(a.ToArray(), 0, a.Count);
            }
        }))
        {
            var cfg = Cfg(); cfg.EnableDoh = true; cfg.FallbackSystemDns = false;
            cfg.DohUrl = "http://127.0.0.1:" + doh.Port + "/dns-query";
            using (var dns = new DnsResolver(cfg) { MinTtlSeconds = 1 })
            {
                var sw = Stopwatch.StartNew();
                var all = new List<Task>();
                for (int i = 0; i < 6; i++) all.Add(dns.ResolveAsync("host" + i + ".test"));
                Task.WaitAll(all.ToArray(), 10000);
                Check("dns: 6 truy vấn chạy song song", sw.ElapsedMilliseconds < 1400, sw.ElapsedMilliseconds + " ms");
                Thread.Sleep(1200);
                sw.Restart();
                var again = dns.ResolveAsync("host0.test");
                again.Wait(5000);
                Check("dns: vừa hết hạn thì trả ngay bản cũ", sw.ElapsedMilliseconds < 200, sw.ElapsedMilliseconds + " ms");
                Thread.Sleep(1200);
                Check("dns: và làm mới ở nền", queries == 7, queries + " truy vấn");
            }
        }
    }

    // Chạy tải liên tục để tìm rò rỉ handle/bộ nhớ.
    static void Soak()
    {
        using (var origin = HttpOrigin())
        using (var echo = Echo())
        {
            var p = Proxy(Cfg());
            try
            {
                int errors = 0;
                var kinds = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
                Action<string> note = k => { Interlocked.Increment(ref errors); kinds.AddOrUpdate(k, 1, (x, n) => n + 1); };
                Action<int> round = i =>
                {
                    try
                    {
                        using (var c = Dial(p.ActualPort))
                        {
                            var s = c.GetStream();
                            if (i % 2 == 0)
                            {
                                Send(s, "GET http://127.0.0.1:" + origin.Port + "/ HTTP/1.1\r\nHost: x\r\n\r\n");
                                string h = Head(s);
                                if (!h.StartsWith("HTTP/1.1 200")) { note("http: " + h.Split('\r')[0]); return; }
                                ReadN(s, 2);
                            }
                            else
                            {
                                Send(s, "CONNECT 127.0.0.1:" + echo.Port + " HTTP/1.1\r\n\r\n");
                                string h = Head(s);
                                if (!h.StartsWith("HTTP/1.1 200")) { note("connect: " + h.Split('\r')[0]); return; }
                                Send(s, "soak"); ReadN(s, 4);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        var se = ex.GetBaseException() as SocketException;
                        note(se != null ? "socket " + se.SocketErrorCode : ex.GetBaseException().GetType().Name);
                    }
                };
                var po = new ParallelOptions { MaxDegreeOfParallelism = 16 };
                var me = Process.GetCurrentProcess();
                int total = 0;
                // Mỗi đợt: tải rồi nghỉ 30 giây, sau đó mới đếm. Rò rỉ thì đợt sau phải cao hơn hẳn đợt trước.
                // Nhịp ~100 kết nối/giây: dồn hơn sẽ cạn cổng tạm của Windows, là giới hạn của máy chứ không phải của app.
                Func<int, Tuple<int, long>> phase = seconds =>
                {
                    var sw = Stopwatch.StartNew();
                    while (sw.Elapsed.TotalSeconds < seconds)
                    {
                        var one = Stopwatch.StartNew();
                        Parallel.For(0, 100, po, round); total += 100;
                        Thread.Sleep((int)Math.Max(0, 1000 - one.ElapsedMilliseconds));
                    }
                    Thread.Sleep(30000); GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    me.Refresh();
                    return Tuple.Create(me.HandleCount, GC.GetTotalMemory(true));
                };
                var first = phase(60);
                var second = phase(60);
                var third = phase(60);
                Console.WriteLine("        " + total + " kết nối, handle sau mỗi đợt: " + first.Item1 + ", " + second.Item1 + ", " + third.Item1 +
                                  "; bộ nhớ KB: " + first.Item2 / 1024 + ", " + second.Item2 / 1024 + ", " + third.Item2 / 1024);
                foreach (var k in kinds) Console.WriteLine("        " + k.Value + " x " + k.Key);
                Check("soak: không lỗi", errors == 0, errors + " lỗi");
                Check("soak: handle không tăng dần", third.Item1 < first.Item1 + 100);
                Check("soak: bộ nhớ không tăng dần", third.Item2 < first.Item2 + 10 * 1024 * 1024);
            }
            finally { p.Stop(); }
        }
    }
}
