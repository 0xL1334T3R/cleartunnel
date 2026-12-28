using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

namespace ClearTunnel
{
    public sealed class DohRow
    {
        public string Name, Url;
        public int Ok, Total;
        public long MedianMs, FirstMs;   // FirstMs = lần đầu (gồm cả bắt tay TLS tới máy chủ DoH)
    }

    // Đo tốc độ các máy chủ DoH có sẵn trên mạng hiện tại và chọn cái nhanh nhất.
    public static class DohBench
    {
        static readonly string[] Hosts =
            { "cloudflare.com", "www.google.com", "store.steampowered.com", "github.com", "www.wikipedia.org", "www.youtube.com" };

        public static async Task<List<DohRow>> RunAsync(Config cfg, Action<string> progress)
        {
            var rows = new List<DohRow>();
            var urls = new List<string>(DohPresets.Urls);
            var names = new List<string>(DohPresets.Names);
            names.RemoveAt(names.Count - 1);                         // bỏ mục "Tuỳ chỉnh"
            if (DohPresets.IndexOf(cfg.DohUrl) >= DohPresets.Urls.Length) { urls.Add(cfg.DohUrl); names.Add(L.T("Tuỳ chỉnh")); }

            for (int i = 0; i < urls.Count; i++)
            {
                if (progress != null) progress(L.T("Đang đo: ") + names[i] + "...");
                rows.Add(await MeasureAsync(cfg, names[i], urls[i]).ConfigureAwait(false));
            }
            return rows;
        }

        static async Task<DohRow> MeasureAsync(Config cfg, string name, string url)
        {
            var row = new DohRow { Name = name, Url = url, Total = Hosts.Length };
            var times = new List<long>();
            using (var dns = new DnsResolver(cfg))
            {
                // Lần đầu (bắt tay TLS) đo riêng, không tính vào trung vị: các truy vấn sau dùng lại kết nối.
                try { row.FirstMs = await dns.TimeQueryAsync(url, "example.com").ConfigureAwait(false); }
                catch { row.FirstMs = -1; }
                foreach (string h in Hosts)
                {
                    try { times.Add(await dns.TimeQueryAsync(url, h).ConfigureAwait(false)); row.Ok++; }
                    catch { }
                }
            }
            if (times.Count > 0) { times.Sort(); row.MedianMs = times[times.Count / 2]; }
            return row;
        }

        // Tốt nhất = trả lời được nhiều nhất, rồi nhanh nhất (trung vị).
        public static DohRow Best(List<DohRow> rows)
        {
            DohRow best = null;
            foreach (var r in rows)
            {
                if (r.Ok == 0) continue;
                if (best == null || r.Ok > best.Ok || (r.Ok == best.Ok && r.MedianMs < best.MedianMs)) best = r;
            }
            return best;
        }

        // Chỉ đổi khi hơn rõ rệt (tránh đổi qua đổi lại vì chênh vài ms).
        public static bool WorthSwitching(List<DohRow> rows, DohRow best, string currentUrl)
        {
            if (best == null || string.Equals(best.Url, currentUrl, StringComparison.OrdinalIgnoreCase)) return false;
            DohRow cur = null;
            foreach (var r in rows) if (string.Equals(r.Url, currentUrl, StringComparison.OrdinalIgnoreCase)) cur = r;
            if (cur == null || cur.Ok < best.Ok) return true;
            return cur.MedianMs > best.MedianMs * 1.25 + 8;
        }
    }
}
