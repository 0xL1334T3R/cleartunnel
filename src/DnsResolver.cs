using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace ClearTunnel
{
    // Phân giải tên miền qua DNS-over-HTTPS (RFC 8484), có cache theo TTL và gộp truy vấn trùng.
    public sealed class DnsResolver : IDisposable
    {
        sealed class CacheEntry { public IPAddress[] Addrs; public DateTime Expires; }

        const int MaxTtl = 3600, StaleSeconds = 600, DohConnections = 8;
        public int MinTtlSeconds = 60;
        readonly HttpClient _http;
        volatile string[] _endpoints;
        readonly bool _doh, _fallback, _ipv6;
        readonly ConcurrentDictionary<string, CacheEntry> _cache = new ConcurrentDictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        readonly ConcurrentDictionary<string, Task<IPAddress[]>> _inflight = new ConcurrentDictionary<string, Task<IPAddress[]>>(StringComparer.OrdinalIgnoreCase);

        public DnsResolver(Config cfg)
        {
            _doh = cfg.EnableDoh;
            _fallback = cfg.FallbackSystemDns;
            _ipv6 = cfg.EnableIpv6;
            _endpoints = DohPresets.EndpointsFor(cfg.DohUrl);
            var handler = new HttpClientHandler { UseProxy = false, Proxy = null, AllowAutoRedirect = false };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            Tune(_endpoints);
        }

        public void ClearCache() { _cache.Clear(); }

        // Đổi máy chủ DoH đang dùng ngay, không cần khởi động lại proxy.
        public void SetEndpoint(string url) { _endpoints = DohPresets.EndpointsFor(url); Tune(_endpoints); _cache.Clear(); }

        // .NET Framework mặc định chỉ mở 2 kết nối tới một máy chủ và chèn thêm một lượt "100-continue" cho mỗi POST:
        // cả hai làm DoH chậm khi một trang cần phân giải nhiều tên miền cùng lúc.
        static void Tune(string[] urls)
        {
            foreach (string url in urls)
            {
                Uri u;
                if (!Uri.TryCreate(url, UriKind.Absolute, out u)) continue;
                ServicePoint sp = ServicePointManager.FindServicePoint(u);
                sp.ConnectionLimit = DohConnections;
                sp.Expect100Continue = false;
                sp.UseNagleAlgorithm = false;
            }
        }

        // Thời gian (ms) một truy vấn DoH tới đúng máy chủ này (không cache, không dự phòng).
        public async Task<long> TimeQueryAsync(string url, string host)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            DnsAnswer r = await QueryAsync(url, host, 1).ConfigureAwait(false);
            if (r.Addresses.Count == 0) throw new Exception(L.T("Không có bản ghi A"));
            return sw.ElapsedMilliseconds;
        }

        public Task<IPAddress[]> ResolveAsync(string host)
        {
            IPAddress literal;
            if (IPAddress.TryParse(host, out literal)) return Task.FromResult(new[] { literal });

            CacheEntry e;
            if (_cache.TryGetValue(host, out e))
            {
                DateTime now = DateTime.UtcNow;
                // Mới hết hạn: trả ngay kết quả cũ và làm mới ở nền, người dùng không phải chờ.
                if (e.Expires.AddSeconds(StaleSeconds) > now)
                {
                    System.Threading.Interlocked.Increment(ref Stats.DnsCacheHits);
                    if (e.Expires <= now) Lookup(host).ContinueWith(t => { var x = t.Exception; });
                    return Task.FromResult(e.Addrs);
                }
            }
            return Lookup(host);
        }

        Task<IPAddress[]> Lookup(string host)
        {
            var tcs = new TaskCompletionSource<IPAddress[]>();
            var existing = _inflight.GetOrAdd(host, tcs.Task);
            if (existing != tcs.Task) return existing;
            var _ = RunAsync(host, tcs);
            return tcs.Task;
        }

        async Task RunAsync(string host, TaskCompletionSource<IPAddress[]> tcs)
        {
            try
            {
                System.Threading.Interlocked.Increment(ref Stats.DnsQueries);
                DnsAnswer r = await ResolveCoreAsync(host).ConfigureAwait(false);
                IPAddress[] addrs = r.Addresses.ToArray();
                if (_cache.Count >= 4096) _cache.Clear();   // không để cache phình mãi khi chạy nhiều ngày
                _cache[host] = new CacheEntry { Addrs = addrs, Expires = DateTime.UtcNow.AddSeconds(Math.Max(MinTtlSeconds, Math.Min(MaxTtl, r.Ttl))) };
                tcs.TrySetResult(addrs);
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
            finally { Task<IPAddress[]> t; _inflight.TryRemove(host, out t); }
        }

        async Task<DnsAnswer> ResolveCoreAsync(string host)
        {
            string dohError = null;
            if (_doh)
            {
                foreach (string url in _endpoints)
                {
                    try
                    {
                        var a = QueryAsync(url, host, 1);
                        Task<DnsAnswer> aaaa = _ipv6 ? QueryAsync(url, host, 28) : null;
                        DnsAnswer ra = await a.ConfigureAwait(false);
                        DnsAnswer r6 = null;
                        if (aaaa != null) { try { r6 = await aaaa.ConfigureAwait(false); } catch { } }
                        var list = new List<IPAddress>();
                        int ttl = ra.Ttl;
                        // Ưu tiên IPv4 trước để kết nối nhanh và ổn định hơn.
                        list.AddRange(ra.Addresses);
                        if (r6 != null) { list.AddRange(r6.Addresses); if (r6.Addresses.Count > 0) ttl = Math.Min(ttl, r6.Ttl); }
                        if (list.Count > 0) return new DnsAnswer { Addresses = list, Ttl = ttl };
                        if (ra.Rcode == 3) throw new Exception(L.T("Tên miền không tồn tại (NXDOMAIN)"));
                        dohError = L.T("DoH không trả về địa chỉ nào");
                        break;
                    }
                    catch (Exception ex)
                    {
                        dohError = ex.Message;
                        if (ex.Message.StartsWith(L.T("Tên miền không tồn tại"))) throw;
                    }
                }
                if (!_fallback) throw new Exception(L.T("DoH lỗi: ") + dohError);
                Log.Warn("DNS", L.T("DoH lỗi với ") + host + " (" + dohError + L.T("), chuyển sang DNS hệ thống."));
            }

            IPAddress[] sys = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
            var filtered = new List<IPAddress>();
            foreach (var ip in sys) if (ip.AddressFamily == AddressFamily.InterNetwork) filtered.Add(ip);
            if (_ipv6) foreach (var ip in sys) if (ip.AddressFamily == AddressFamily.InterNetworkV6) filtered.Add(ip);
            if (filtered.Count == 0) throw new Exception(L.T("Không tìm thấy địa chỉ IP cho ") + host);
            return new DnsAnswer { Addresses = filtered, Ttl = 300 };
        }

        async Task<DnsAnswer> QueryAsync(string url, string host, ushort qtype)
        {
            byte[] query = DnsWire.BuildQuery(host, qtype);
            using (var req = new HttpRequestMessage(HttpMethod.Post, url))
            {
                req.Content = new ByteArrayContent(query);
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));
                using (var resp = await _http.SendAsync(req).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) throw new Exception("HTTP " + (int)resp.StatusCode);
                    byte[] body = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    return DnsWire.Parse(body, qtype);
                }
            }
        }

        public async Task<string> TestAsync()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            DnsAnswer r = await QueryAsync(_endpoints[0], "cloudflare.com", 1).ConfigureAwait(false);
            if (r.Addresses.Count == 0) throw new Exception(L.T("Máy chủ trả lời nhưng không có bản ghi A"));
            return "cloudflare.com → " + r.Addresses[0] + " (" + sw.ElapsedMilliseconds + " ms)";
        }

        public void Dispose() { _http.Dispose(); }
    }

    public sealed class DnsAnswer
    {
        public List<IPAddress> Addresses = new List<IPAddress>();
        public int Ttl = int.MaxValue;
        public int Rcode;
    }

    public static class DnsWire
    {
        public static byte[] BuildQuery(string host, ushort qtype)
        {
            host = host.TrimEnd('.');
            if (host.Length == 0 || host.Length > 253) throw new ArgumentException(L.T("Tên miền không hợp lệ"));
            var buf = new List<byte>(host.Length + 18);
            buf.AddRange(new byte[] { 0, 0, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 }); // ID=0 (RFC 8484), RD=1, QDCOUNT=1
            foreach (string label in host.Split('.'))
            {
                if (label.Length == 0 || label.Length > 63) throw new ArgumentException(L.T("Nhãn tên miền không hợp lệ: ") + host);
                buf.Add((byte)label.Length);
                foreach (char ch in label) buf.Add((byte)ch);
            }
            buf.Add(0);
            buf.Add((byte)(qtype >> 8)); buf.Add((byte)qtype);
            buf.Add(0); buf.Add(1);
            return buf.ToArray();
        }

        public static DnsAnswer Parse(byte[] d, ushort qtype)
        {
            if (d.Length < 12) throw new Exception(L.T("Gói DNS quá ngắn"));
            var res = new DnsAnswer();
            res.Rcode = d[3] & 0x0F;
            int qd = (d[4] << 8) | d[5];
            int an = (d[6] << 8) | d[7];
            int p = 12;
            for (int i = 0; i < qd; i++) { p = SkipName(d, p); p += 4; }
            for (int i = 0; i < an; i++)
            {
                p = SkipName(d, p);
                if (p + 10 > d.Length) throw new Exception(L.T("Bản ghi DNS bị cắt"));
                int type = (d[p] << 8) | d[p + 1];
                long ttl = ((long)d[p + 4] << 24) | ((long)d[p + 5] << 16) | ((long)d[p + 6] << 8) | d[p + 7];
                int rdlen = (d[p + 8] << 8) | d[p + 9];
                p += 10;
                if (p + rdlen > d.Length) throw new Exception(L.T("Dữ liệu DNS bị cắt"));
                if (type == qtype && ((type == 1 && rdlen == 4) || (type == 28 && rdlen == 16)))
                {
                    var raw = new byte[rdlen];
                    Buffer.BlockCopy(d, p, raw, 0, rdlen);
                    res.Addresses.Add(new IPAddress(raw));
                    res.Ttl = (int)Math.Min(res.Ttl, Math.Min(ttl, int.MaxValue));
                }
                p += rdlen;
            }
            if (res.Ttl == int.MaxValue) res.Ttl = 300;
            return res;
        }

        static int SkipName(byte[] d, int p)
        {
            for (int guard = 0; guard < 128; guard++)
            {
                if (p >= d.Length) throw new Exception(L.T("Tên DNS chưa kết thúc"));
                int len = d[p];
                if (len == 0) return p + 1;
                if ((len & 0xC0) == 0xC0) { if (p + 1 >= d.Length) throw new Exception(L.T("Con trỏ tên DNS bị cắt")); return p + 2; }
                if ((len & 0xC0) != 0) throw new Exception(L.T("Nhãn DNS không hợp lệ"));
                p += 1 + len;
            }
            throw new Exception(L.T("Chuỗi nhãn DNS quá dài"));
        }
    }
}
