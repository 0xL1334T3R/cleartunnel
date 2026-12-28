using System;
using System.IO;
using System.Threading.Tasks;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace ClearTunnel
{
    // Bật/tắt proxy hệ thống Windows, luôn sao lưu cấu hình cũ để khôi phục được.
    public static class SystemProxy
    {
        const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        const string Override = "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;169.254.*;<local>";

        public sealed class Backup
        {
            public int ProxyEnable { get; set; }
            public string ProxyServer { get; set; }
            public string ProxyOverride { get; set; }
            public string Applied { get; set; }
        }

        [DllImport("wininet.dll", SetLastError = true)]
        static extern bool InternetSetOption(IntPtr hInternet, int option, IntPtr buffer, int len);

        static string BackupPath { get { return Path.Combine(Config.AppDataDir, "proxy-backup.v2.json"); } }

        static void Notify()
        {
            InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0); // SETTINGS_CHANGED
            InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0); // REFRESH
        }

        public static void Apply(int port)
        {
            string server = "127.0.0.1:" + port;
            using (var k = Registry.CurrentUser.OpenSubKey(KeyPath, true))
            {
                if (k == null) throw new InvalidOperationException("Không mở được khoá Internet Settings.");
                if (!File.Exists(BackupPath))
                {
                    var b = new Backup
                    {
                        ProxyEnable = Convert.ToInt32(k.GetValue("ProxyEnable", 0)),
                        ProxyServer = k.GetValue("ProxyServer") as string,
                        ProxyOverride = k.GetValue("ProxyOverride") as string,
                        Applied = server
                    };
                    File.WriteAllText(BackupPath, new JavaScriptSerializer().Serialize(b));
                }
                k.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                k.SetValue("ProxyServer", server, RegistryValueKind.String);
                k.SetValue("ProxyOverride", Override, RegistryValueKind.String);
            }
            Notify();
            Log.Info("Hệ thống", "Đã đặt proxy Windows → " + server);
        }

        public static void Restore()
        {
            if (!File.Exists(BackupPath)) return;
            try
            {
                var b = new JavaScriptSerializer().Deserialize<Backup>(File.ReadAllText(BackupPath));
                using (var k = Registry.CurrentUser.OpenSubKey(KeyPath, true))
                {
                    if (k == null) return;
                    k.SetValue("ProxyEnable", b.ProxyEnable, RegistryValueKind.DWord);
                    SetOrDelete(k, "ProxyServer", b.ProxyServer);
                    SetOrDelete(k, "ProxyOverride", b.ProxyOverride);
                }
                File.Delete(BackupPath);
                Notify();
                Log.Info("Hệ thống", "Đã khôi phục proxy Windows như cũ.");
            }
            catch (Exception ex) { Log.Error("Hệ thống", "Khôi phục proxy lỗi: " + ex.Message); }
        }

        // Nếu lần trước app bị tắt đột ngột, proxy Windows vẫn trỏ vào ClearTunnel → mất mạng. Sửa lại.
        public static void RecoverStale()
        {
            if (File.Exists(BackupPath))
            {
                Log.Warn("Hệ thống", "Phát hiện proxy còn sót từ lần chạy trước, đang khôi phục.");
                Restore();
            }
        }

        public static void ForceOff()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(KeyPath, true))
                if (k != null) k.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            try { File.Delete(BackupPath); } catch { }
            Notify();
            Log.Info("Hệ thống", "Đã tắt hẳn proxy Windows.");
        }

        public static string Describe()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(KeyPath, false))
            {
                if (k == null) return "không rõ";
                bool on = Convert.ToInt32(k.GetValue("ProxyEnable", 0)) == 1;
                return on ? "BẬT → " + (k.GetValue("ProxyServer") as string) : "TẮT";
            }
        }

        static void SetOrDelete(RegistryKey k, string name, string v)
        {
            if (v == null) { try { k.DeleteValue(name, false); } catch { } }
            else k.SetValue(name, v, RegistryValueKind.String);
        }
    }

    public static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static void Set(bool enable)
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (k == null) return;
                if (enable) k.SetValue("ClearTunnel", "\"" + System.Windows.Forms.Application.ExecutablePath + "\" --minimized");
                else k.DeleteValue("ClearTunnel", false);
            }
        }
    }

    // Điều phối: DNS + proxy + proxy hệ thống.
    public sealed class TunnelService
    {
        readonly object _lock = new object();
        ProxyServer _server;
        DnsResolver _dns;
        bool _appliedSysProxy;
        public Config Config { get; private set; }
        public StrategyStore Strategies { get; private set; }
        public bool NoSystemProxy { get; set; }
        public bool Running { get { return _server != null; } }
        public event Action StateChanged;
        bool _autoPicked;

        // Chọn máy chủ DoH nhanh nhất cho tới khi đóng app; chỉ đổi khi hơn rõ rệt. Đổi nóng, không khởi động lại proxy.
        public async Task AutoPickDohAsync()
        {
            try
            {
                var rows = await DohBench.RunAsync(Config, null).ConfigureAwait(false);
                var best = DohBench.Best(rows);
                if (DohBench.WorthSwitching(rows, best, Config.DohUrl)) SetDoh(best.Url, best.Name);
            }
            catch (Exception ex) { Log.Warn("DNS", "Không tự chọn được DoH: " + ex.Message); }
        }

        public void SetDoh(string url, string name)
        {
            var c = Config.Clone();
            c.DohUrl = url;
            lock (_lock)
            {
                Config = c;
                if (_dns != null) _dns.SetEndpoint(url);
            }
            try { c.Save(); } catch (Exception ex) { Log.Warn("DNS", "Không lưu được cài đặt: " + ex.Message); }
            Log.Info("DNS", "Đã chọn máy chủ DoH nhanh nhất: " + name);
            Raise();
        }

        // persist=false: bản chạy riêng (thử nghiệm) không đọc/ghi bộ nhớ chế độ của bản chính.
        public TunnelService(Config cfg, bool persist = true)
        {
            Config = cfg;
            Strategies = new StrategyStore(persist ? Path.Combine(Config.AppDataDir, "strategies.json") : null);
            // Đổi mạng (Wi-Fi khác, 4G...) thì cách chặn có thể khác → học lại từ đầu.
            NetworkChange.NetworkAddressChanged += delegate
            {
                if (Strategies.Count > 0) { Strategies.Clear(); Log.Info("Tự động", "Mạng thay đổi, xoá bộ nhớ chế độ để học lại."); }
            };
        }

        public void Start()
        {
            lock (_lock)
            {
                if (_server != null) return;
                Config.Normalize();
                _dns = new DnsResolver(Config);
                var s = new ProxyServer(Config, _dns, Strategies);
                try { s.Start(); }
                catch { _dns.Dispose(); _dns = null; throw; }
                _server = s;
                Stats.Reset();
                if (Config.AutoPickDoh && !_autoPicked) { _autoPicked = true; var __ = AutoPickDohAsync(); }
                if (Config.AutoSystemProxy && !NoSystemProxy)
                {
                    try { SystemProxy.Apply(Config.Port); _appliedSysProxy = true; }
                    catch (Exception ex) { Log.Error("Hệ thống", "Không đặt được proxy Windows: " + ex.Message); }
                }
            }
            Raise();
        }

        public void Stop()
        {
            lock (_lock)
            {
                if (_server == null) return;
                if (_appliedSysProxy) { SystemProxy.Restore(); _appliedSysProxy = false; }
                _server.Stop(); _server = null;
                _dns.Dispose(); _dns = null;
                Strategies.Flush();
                Log.Info("Proxy", "Đã dừng.");
            }
            Raise();
        }

        public void Apply(Config cfg)
        {
            bool was = Running;
            if (was) Stop();
            Config = cfg;
            if (was) Start();
        }

        public void ClearDns() { var d = _dns; if (d != null) d.ClearCache(); Log.Info("DNS", "Đã xoá cache DNS."); }

        void Raise() { var h = StateChanged; if (h != null) h(); }
    }
}
