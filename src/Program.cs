using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("ClearTunnel")]
[assembly: AssemblyDescription("ClearTunnel - Proxy chống DPI, DNS mã hoá")]
[assembly: AssemblyProduct("ClearTunnel")]
[assembly: AssemblyCompany("ClearTunnel")]
[assembly: AssemblyCopyright("© 2026 ClearTunnel")]
[assembly: AssemblyVersion("2.3.0.0")]
[assembly: AssemblyFileVersion("2.3.0.0")]
[assembly: AssemblyInformationalVersion("2.3.0")]
[assembly: ComVisible(false)]
// Báo cho runtime biết app nhắm .NET 4.8 → dùng TLS 1.2/1.3 theo hệ điều hành.
[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace ClearTunnel
{
    static class Program
    {
        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

        static TunnelService _service;

        [STAThread]
        static int Main(string[] args)
        {
            string langArg = Arg(args, "--lang");
            if (langArg != null) L.Set(langArg);
            bool headless = Has(args, "--headless");
            if (Has(args, "--reset-proxy")) { SystemProxy.ForceOff(); return 0; }
            string watched = Arg(args, "--watchdog");
            if (watched != null) return Watchdog.Run(watched, Has(args, "--dry-run"));
            if (Has(args, "--probe")) return RunProbeCli();
            if (Has(args, "--dns-bench")) return RunDnsBenchCli();

            bool created;
            using (var mutex = new Mutex(true, @"Local\ClearTunnel2_SingleInstance", out created))
            {
                // Chạy nền không đụng proxy Windows thì được chạy song song (để thử nghiệm / dùng riêng một cổng).
                bool isolated = headless && Has(args, "--no-sys-proxy");
                if (!created && !isolated)
                {
                    if (!headless) MessageBox.Show(L.T("ClearTunnel đang chạy rồi. Xem biểu tượng ở khay hệ thống."), "ClearTunnel", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 1;
                }

                // Bản chạy riêng (isolated) không được "khôi phục" proxy Windows của bản đang chạy thật.
                if (!isolated) SystemProxy.RecoverStale();
                var cfg = Config.Load();
                int port;
                string portArg = Arg(args, "--port");
                if (portArg != null && int.TryParse(portArg, out port) && port > 0 && port < 65536) cfg.Port = port;
                int mode;
                string modeArg = Arg(args, "--mode");
                if (modeArg != null && int.TryParse(modeArg, out mode) && mode >= 0 && mode <= 8) cfg.Mode = mode;
                Log.Verbose = Has(args, "--verbose");

                _service = new TunnelService(cfg, !isolated) { NoSystemProxy = Has(args, "--no-sys-proxy") };
                AppDomain.CurrentDomain.UnhandledException += (s, e) => SafeStop();
                Microsoft.Win32.SystemEvents.SessionEnding += (s, e) => SafeStop();

                return headless ? RunHeadless() : RunGui(Has(args, "--minimized") || cfg.StartMinimized);
            }
        }

        static int RunProbeCli()
        {
            AttachConsole(-1);
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
            var cfg = Config.Load();
            var rows = ModeProbe.RunAsync(cfg, ModeProbe.DefaultHosts, m => Console.WriteLine(m)).GetAwaiter().GetResult();
            Console.WriteLine();
            foreach (var r in rows)
                Console.WriteLine(Config.ModeShortName(r.Mode).PadRight(24) + (r.Ok + "/" + r.Total).PadRight(8) + (r.Ok > 0 ? r.AvgMs + " ms" : "-"));
            return 0;
        }

        static int RunDnsBenchCli()
        {
            AttachConsole(-1);
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
            var cfg = Config.Load();
            var rows = DohBench.RunAsync(cfg, m => Console.WriteLine(m)).GetAwaiter().GetResult();
            Console.WriteLine();
            var best = DohBench.Best(rows);
            foreach (var r in rows)
                Console.WriteLine(r.Name.PadRight(24) + (r.Ok + "/" + r.Total).PadRight(8) + (r.Ok > 0 ? r.MedianMs + L.T(" ms (lần đầu ") + r.FirstMs + " ms)" : "-") + (r == best ? L.T("   <- nhanh nhất") : ""));
            return 0;
        }

        static int RunHeadless()
        {
            AttachConsole(-1);
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
            Log.Added += e => Console.WriteLine(e.ToString());
            var exit = new ManualResetEvent(false);
            Console.CancelKeyPress += (s, e) => { e.Cancel = true; exit.Set(); };
            try { _service.Start(); }
            catch (Exception ex) { Console.WriteLine(L.T("Không khởi động được: ") + ex.Message); return 2; }
            Console.WriteLine(L.T("ClearTunnel đang chạy ở chế độ nền. Nhấn Ctrl+C để dừng."));
            exit.WaitOne();
            SafeStop();
            return 0;
        }

        static int RunGui(bool minimized)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += (s, e) => Log.Error("UI", e.Exception.Message);
            var form = new MainForm(_service, minimized);
            Application.Run(new TrayContext(form, _service, minimized));
            SafeStop();
            return 0;
        }

        static void SafeStop() { try { if (_service != null) _service.Stop(); } catch { } }

        static bool Has(string[] a, string flag)
        {
            foreach (var s in a) if (string.Equals(s, flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static string Arg(string[] a, string flag)
        {
            for (int i = 0; i < a.Length - 1; i++) if (string.Equals(a[i], flag, StringComparison.OrdinalIgnoreCase)) return a[i + 1];
            return null;
        }
    }
}
