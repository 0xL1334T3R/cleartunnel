using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace ClearTunnel
{
    // Nhớ chế độ vượt DPI nào đã chạy được cho từng tên miền (lưu 24 giờ, xoá khi đổi mạng).
    public sealed class StrategyStore : IDisposable
    {
        const int TtlSeconds = 24 * 3600;
        const int FailTtlSeconds = 60;

        sealed class Entry { public int Mode; public long Expires; }

        static readonly HashSet<string> SecondLevel = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "co", "com", "net", "org", "gov", "edu", "ac" };

        readonly string _path;   // null = chỉ giữ trong bộ nhớ
        readonly ConcurrentDictionary<string, Entry> _map = new ConcurrentDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        readonly Timer _timer;
        int _dirty;

        public StrategyStore(string path)
        {
            _path = path;
            if (path != null)
            {
                Load();
                _timer = new Timer(delegate { Flush(); }, null, Timeout.Infinite, Timeout.Infinite);
            }
        }

        static long Now()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        // store.steampowered.com và steamcommunity.com → 2 khoá riêng; a.b.steampowered.com dùng chung khoá steampowered.com.
        public static string KeyFor(string host)
        {
            if (string.IsNullOrEmpty(host)) return host;
            host = host.ToLowerInvariant().TrimEnd('.');
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip)) return host;
            string[] p = host.Split('.');
            if (p.Length <= 2) return host;
            int n = (p[p.Length - 1].Length == 2 && SecondLevel.Contains(p[p.Length - 2])) ? 3 : 2;
            return string.Join(".", p, p.Length - n, n);
        }

        // mode = -1: vừa thử hết các chế độ mà không được (nhớ 60 giây để khỏi thử lại liên tục).
        public bool TryGet(string host, out int mode)
        {
            mode = 0;
            string key = KeyFor(host);
            Entry e;
            if (!_map.TryGetValue(key, out e)) return false;
            if (e.Expires < Now()) { _map.TryRemove(key, out e); return false; }
            mode = e.Mode;
            return true;
        }

        // Các chế độ đang được dùng nhiều nhất (trừ đi thẳng), nhiều trước.
        public List<int> Popular()
        {
            var count = new Dictionary<int, int>();
            long now = Now();
            foreach (var e in _map.Values)
            {
                if (e.Mode < 0 || e.Mode == (int)DesyncMode.Off || e.Expires < now) continue;
                int c;
                count.TryGetValue(e.Mode, out c);
                count[e.Mode] = c + 1;
            }
            var list = new List<int>(count.Keys);
            list.Sort((x, y) => count[y] != count[x] ? count[y].CompareTo(count[x]) : x.CompareTo(y));
            return list;
        }

        public void Set(string host, int mode) { Put(host, mode, TtlSeconds); }
        public void MarkFailed(string host) { Put(host, -1, FailTtlSeconds); }

        void Put(string host, int mode, int ttl)
        {
            _map[KeyFor(host)] = new Entry { Mode = mode, Expires = Now() + ttl };
            MarkDirty();
        }

        public void Forget(string host)
        {
            Entry e;
            if (_map.TryRemove(KeyFor(host), out e)) MarkDirty();
        }

        public void Clear()
        {
            _map.Clear();
            MarkDirty();
        }

        public int Count
        {
            get
            {
                int n = 0; long now = Now();
                foreach (var kv in _map) if (kv.Value.Mode >= 0 && kv.Value.Expires >= now) n++;
                return n;
            }
        }

        // Danh sách trang đã học (không gồm mục "vừa thất bại"), mới nhất trước — để hiện trên giao diện.
        public List<KeyValuePair<string, int>> Snapshot()
        {
            var list = new List<KeyValuePair<string, int>>();
            var exp = new Dictionary<string, long>();
            long now = Now();
            foreach (var kv in _map)
                if (kv.Value.Mode >= 0 && kv.Value.Expires >= now)
                { list.Add(new KeyValuePair<string, int>(kv.Key, kv.Value.Mode)); exp[kv.Key] = kv.Value.Expires; }
            list.Sort((a, b) => exp[b.Key].CompareTo(exp[a.Key]));
            return list;
        }

        void MarkDirty()
        {
            if (_timer == null) return;
            Interlocked.Exchange(ref _dirty, 1);
            _timer.Change(3000, Timeout.Infinite);
        }

        public void Flush()
        {
            if (_path == null || Interlocked.Exchange(ref _dirty, 0) == 0) return;
            try
            {
                var d = new Dictionary<string, string>();
                long now = Now();
                foreach (var kv in _map)
                    if (kv.Value.Mode >= 0 && kv.Value.Expires >= now) d[kv.Key] = kv.Value.Mode + "|" + kv.Value.Expires;
                string tmp = _path + ".tmp";
                File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(d), Encoding.UTF8);
                if (File.Exists(_path)) File.Replace(tmp, _path, null); else File.Move(tmp, _path);
            }
            catch (Exception ex) { Log.Warn(L.T("Tự động"), L.T("Không lưu được strategies.json: ") + ex.Message); }
        }

        void Load()
        {
            try
            {
                if (!File.Exists(_path)) return;
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(_path, Encoding.UTF8));
                long now = Now();
                foreach (var kv in d)
                {
                    string[] p = (kv.Value ?? "").Split('|');
                    int mode; long exp;
                    if (p.Length == 2 && int.TryParse(p[0], out mode) && long.TryParse(p[1], out exp) && mode >= 0 && mode <= 4 && exp > now)
                        _map[kv.Key] = new Entry { Mode = mode, Expires = exp };
                }
            }
            catch (Exception ex) { Log.Warn(L.T("Tự động"), L.T("Không đọc được strategies.json: ") + ex.Message); }
        }

        public void Dispose()
        {
            Flush();
            if (_timer != null) _timer.Dispose();
        }
    }
}
