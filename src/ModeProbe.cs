using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace ClearTunnel
{
    public sealed class ProbeRow
    {
        public int Mode;
        public int Ok;
        public int Total;
        public long AvgMs;
    }

    // Dò xem chế độ nào vào được các trang mẫu trên mạng hiện tại.
    // Mỗi chế độ chạy trên một proxy tạm (cổng ngẫu nhiên, không đụng proxy Windows, không ghi thống kê).
    public static class ModeProbe
    {
        public static readonly string[] DefaultHosts =
            { "store.steampowered.com", "steamcommunity.com", "www.youtube.com", "www.google.com", "github.com" };

        // Thứ tự: Tự động (5) trước, rồi các chế độ cố định.
        static readonly int[] Modes = { 5, 1, 0, 2, 6, 7, 8, 3, 4 };

        public static async Task<List<ProbeRow>> RunAsync(Config baseCfg, string[] hosts, Action<string> progress)
        {
            var rows = new List<ProbeRow>();
            foreach (int m in Modes)
            {
                if (progress != null) progress(L.T("Đang dò: ") + Config.ModeShortName(m) + "...");
                rows.Add(await RunMode(baseCfg, m, hosts).ConfigureAwait(false));
            }
            return rows;
        }

        static async Task<ProbeRow> RunMode(Config baseCfg, int mode, string[] hosts)
        {
            var cfg = baseCfg.Clone();
            cfg.Mode = mode;
            cfg.Port = 0;
            cfg.ListenAddress = "127.0.0.1";
            cfg.AllowLan = false;
            cfg.BypassDomains = "";
            var row = new ProbeRow { Mode = mode, Total = hosts.Length };

            using (var dns = new DnsResolver(cfg))
            {
                // Bộ nhớ riêng (không lưu file) để chế độ Tự động học từ đầu, không dính kết quả cũ.
                var proxy = new ProxyServer(cfg, dns, new StrategyStore(null)) { Quiet = true };
                proxy.Start();
                try
                {
                    var handler = new HttpClientHandler
                    {
                        Proxy = new WebProxy("127.0.0.1", proxy.ActualPort),
                        UseProxy = true,
                        AllowAutoRedirect = false
                    };
                    using (var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) })
                    {
                        var tasks = new List<Task<long>>();
                        foreach (string h in hosts) tasks.Add(Fetch(http, h));
                        long[] ms = await Task.WhenAll(tasks).ConfigureAwait(false);
                        long sum = 0;
                        foreach (long v in ms) if (v >= 0) { row.Ok++; sum += v; }
                        row.AvgMs = row.Ok > 0 ? sum / row.Ok : 0;
                    }
                }
                finally { proxy.Stop(); }
            }
            return row;
        }

        // Có nhận được bất kỳ phản hồi HTTP nào (kể cả 403/404) nghĩa là bắt tay TLS đã qua.
        static async Task<long> Fetch(HttpClient http, string host)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using (var r = await http.GetAsync("https://" + host + "/", HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                    return sw.ElapsedMilliseconds;
            }
            catch { return -1; }
        }
    }
}
