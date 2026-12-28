using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace ClearTunnel
{
    public enum DesyncMode
    {
        SniSplit = 0,        // Tách gói TCP ở byte đầu, trước và giữa tên miền SNI
        TlsRecordSplit = 1,  // Chia ClientHello thành 2 bản ghi TLS + nhiều gói TCP (mặc định, mạnh nhất)
        Chunked = 2,         // Chia nhỏ phần đầu ClientHello thành nhiều mảnh (kiểu GreenTunnel)
        FirstByte = 3,       // Gửi 1 byte đầu rồi phần còn lại
        Off = 4,             // Không can thiệp, chỉ dùng DoH
        Auto = 5,            // Tự dò theo từng tên miền: đi thẳng trước, bị chặn thì thử các cách tách và nhớ lại
        DeepSplit = 6,       // Phân mảnh sâu: chia ClientHello thành nhiều bản ghi TLS nhỏ, SNI bị cắt giữa hai bản ghi
        Disorder = 7,        // Đảo thứ tự: mảnh đầu gửi TTL = 1, được TCP gửi lại sau
        Oob = 8              // Chèn một byte khẩn (OOB) giữa tên miền
    }

    public sealed class Config
    {
        public string ListenAddress { get; set; }
        public int Port { get; set; }
        public int Mode { get; set; }
        public int ChunkSize { get; set; }
        public int SplitDelayMs { get; set; }
        public bool HttpDesync { get; set; }
        public bool MixHostCase { get; set; }
        public bool EnableDoh { get; set; }
        public string DohUrl { get; set; }
        public bool FallbackSystemDns { get; set; }
        public bool EnableIpv6 { get; set; }
        public bool AutoSystemProxy { get; set; }
        public bool StartWithWindows { get; set; }
        public bool StartMinimized { get; set; }
        public bool MinimizeToTray { get; set; }
        public bool AllowLan { get; set; }
        public string ProxyUser { get; set; }
        public string ProxyPasswordEnc { get; set; }
        public bool BlockPrivateTargets { get; set; }
        public string BypassDomains { get; set; }
        public int ConnectTimeoutMs { get; set; }
        public int ProbeTimeoutMs { get; set; }   // chế độ Tự động: chờ ServerHello bao lâu thì coi là bị chặn
        public string Language { get; set; }      // "auto" (theo Windows) | "vi" | "en"
        public bool AutoPickDoh { get; set; }     // khi khởi động tự đo và chọn máy chủ DoH nhanh nhất

        public static readonly string[] ModeShort =
            { L.T("Tách SNI (TCP)"), L.T("Chia bản ghi TLS"), L.T("Chia nhỏ nhiều mảnh"), L.T("Tách byte đầu"), L.T("Tắt (đi thẳng)"), L.T("Tự động"), L.T("Phân mảnh sâu"), L.T("Đảo thứ tự (TTL)"), L.T("Byte khẩn (OOB)") };

        public static string ModeShortName(int m) { return m >= 0 && m < ModeShort.Length ? ModeShort[m] : "?"; }

        public Config()
        {
            ListenAddress = "127.0.0.1";
            Port = 8881;
            Mode = (int)DesyncMode.Auto;
            ChunkSize = 8;
            SplitDelayMs = 0;
            HttpDesync = true;
            MixHostCase = true;
            EnableDoh = true;
            DohUrl = DohPresets.Urls[0];
            FallbackSystemDns = true;
            EnableIpv6 = false;
            AutoSystemProxy = true;
            StartWithWindows = false;
            StartMinimized = false;
            MinimizeToTray = true;
            AllowLan = false;
            ProxyUser = "";
            ProxyPasswordEnc = "";
            BlockPrivateTargets = true;
            BypassDomains = "";
            ConnectTimeoutMs = 8000;
            ProbeTimeoutMs = 3000;
        }

        public DesyncMode GetMode()
        {
            if (Mode < 0 || Mode > 8) return DesyncMode.Auto;
            return (DesyncMode)Mode;
        }

        public string EffectiveListenAddress()
        {
            return AllowLan ? "0.0.0.0" : "127.0.0.1";
        }

        // Mật khẩu proxy được mã hoá bằng DPAPI (chỉ tài khoản Windows này giải mã được).
        public string GetProxyPassword()
        {
            if (string.IsNullOrEmpty(ProxyPasswordEnc)) return "";
            try
            {
                byte[] raw = ProtectedData.Unprotect(Convert.FromBase64String(ProxyPasswordEnc), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(raw);
            }
            catch { return ""; }
        }

        public void SetProxyPassword(string plain)
        {
            if (string.IsNullOrEmpty(plain)) { ProxyPasswordEnc = ""; return; }
            byte[] enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            ProxyPasswordEnc = Convert.ToBase64String(enc);
        }

        public void Normalize()
        {
            if (Language != "vi" && Language != "en") Language = "auto";
            if (Port < 1 || Port > 65535) Port = 8881;
            if (ChunkSize < 1) ChunkSize = 1;
            if (ChunkSize > 512) ChunkSize = 512;
            if (SplitDelayMs < 0) SplitDelayMs = 0;
            if (SplitDelayMs > 500) SplitDelayMs = 500;
            if (ConnectTimeoutMs < 1000) ConnectTimeoutMs = 1000;
            if (ConnectTimeoutMs > 60000) ConnectTimeoutMs = 60000;
            if (ProbeTimeoutMs < 1000) ProbeTimeoutMs = 1000;
            if (ProbeTimeoutMs > 10000) ProbeTimeoutMs = 10000;
            if (string.IsNullOrWhiteSpace(DohUrl) || !DohUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                DohUrl = DohPresets.Urls[0];
            if (ProxyUser == null) ProxyUser = "";
            if (ProxyPasswordEnc == null) ProxyPasswordEnc = "";
            if (BypassDomains == null) BypassDomains = "";
            ListenAddress = EffectiveListenAddress();
        }

        public Config Clone()
        {
            var s = new JavaScriptSerializer();
            return s.Deserialize<Config>(s.Serialize(this));
        }

        public static string AppDataDir
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClearTunnel");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        static string FilePath { get { return Path.Combine(AppDataDir, "config.json"); } }

        public static Config Load()
        {
            Config c = null;
            try
            {
                if (File.Exists(FilePath))
                    c = new JavaScriptSerializer().Deserialize<Config>(File.ReadAllText(FilePath, Encoding.UTF8));
            }
            catch (Exception ex)
            {
                Log.Warn("Config", L.T("Không đọc được config.json, dùng mặc định: ") + ex.Message);
            }
            if (c == null) c = new Config();
            c.Normalize();
            return c;
        }

        public void Save()
        {
            Normalize();
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(this), Encoding.UTF8);
            if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
            else File.Move(tmp, FilePath);
        }
    }

    public static class DohPresets
    {
        // Dùng URL theo IP: không cần DNS hệ thống để tìm máy chủ DoH và không lộ SNI.
        public static readonly string[] Names = { "Cloudflare (1.1.1.1)", "Google (8.8.8.8)", "Quad9 (9.9.9.9)", L.T("Tuỳ chỉnh") };
        public static readonly string[] Urls = { "https://1.1.1.1/dns-query", "https://8.8.8.8/dns-query", "https://9.9.9.9/dns-query" };
        public static readonly string[] Backups = { "https://1.0.0.1/dns-query", "https://8.8.4.4/dns-query", "https://149.112.112.112/dns-query" };

        public static int IndexOf(string url)
        {
            for (int i = 0; i < Urls.Length; i++)
                if (string.Equals(Urls[i], url, StringComparison.OrdinalIgnoreCase)) return i;
            return Names.Length - 1;
        }

        public static string[] EndpointsFor(string url)
        {
            int i = IndexOf(url);
            if (i < Urls.Length) return new[] { Urls[i], Backups[i] };
            return new[] { url, Urls[0] };
        }
    }
}
