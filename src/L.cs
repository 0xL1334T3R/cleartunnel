using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace ClearTunnel
{
    // Đa ngôn ngữ: mã nguồn viết bằng tiếng Việt, L.T("...") trả về bản dịch khi chọn English.
    // Ngôn ngữ đọc thẳng từ config.json ("Language": "auto" | "vi" | "en") để dùng được cả trong các trường static.
    public static class L
    {
        static bool? _en;

        public static bool English
        {
            get
            {
                if (_en == null) _en = Detect(Read());
                return _en.Value;
            }
        }

        public static string Read()
        {
            try
            {
                string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClearTunnel", "config.json");
                if (!File.Exists(p)) return "auto";
                Match m = Regex.Match(File.ReadAllText(p), "\"Language\"\\s*:\\s*\"(\\w+)\"");
                return m.Success ? m.Groups[1].Value : "auto";
            }
            catch { return "auto"; }
        }

        public static bool Detect(string setting)
        {
            if (setting == "en") return true;
            if (setting == "vi") return false;
            return !string.Equals(CultureInfo.InstalledUICulture.TwoLetterISOLanguageName, "vi", StringComparison.OrdinalIgnoreCase);
        }

        public static void Set(string setting) { _en = Detect(setting); }

        public static string T(string vi)
        {
            if (!English) return vi;
            string en;
            return Strings.En.TryGetValue(vi, out en) ? en : vi;
        }
    }
}
