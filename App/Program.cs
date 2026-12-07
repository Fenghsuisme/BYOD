using System;
using System.Collections.Generic;
using System.IO;
using Avalonia;
using ByodKioskBrowser.Browser;
using Xilium.CefGlue;
using Xilium.CefGlue.Common;
using Xilium.CefGlue.Common.Shared;

namespace ByodKioskBrowser;

internal static class Program
{
    /// <summary>本次執行的 CEF 快取資料夾（位於 TEMP，關閉時刪除以達零殘留）。</summary>
    public static string CachePath { get; private set; } = string.Empty;

    [STAThread]
    public static int Main(string[] args)
    {
        // 不開視窗的 MySQL 自我測試（CI / 開發機確認內附 mysqld 可用）
        if (args.Length > 0 && args[0] == "--mysql-selftest")
        {
            return ByodKioskBrowser.Execution.MySqlSelfTest.RunAsync(args.Length > 1 ? args[1] : null, args.Length > 2 ? args[2] : null)
                .GetAwaiter().GetResult();
        }

        CachePath = Path.Combine(
            Path.GetTempPath(), "ByodKiosk_" + Guid.NewGuid().ToString("N"));

        // 即使異常結束也盡量清除快取
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Cleanup();

        // Linux 由 run.sh 清理上次被強制結束留下的暫存；Windows 直接執行 exe，改在啟動時清
        if (OperatingSystem.IsWindows())
        {
            DeleteStaleTempFiles();
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            Cleanup();
        }

        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace()
            .AfterSetup(_ => InitializeCef());

        if (OperatingSystem.IsLinux())
        {
            var options = new X11PlatformOptions
            {
                // Avalonia 介面沒有文字輸入框；關閉它的輸入法整合，避免與 CEF（Chromium）搶 ibus / fcitx
                // 的輸入焦點，導致編輯器無法打中文
                EnableIme = false
            };
            // Linux 於虛擬機 / 無獨立 GPU 環境，Avalonia 以 OpenGL 合成常導致 segfault。
            // 預設改用軟體渲染（kiosk 不需 GPU 效能）；設 BYOD_GPU=1 可在真實硬體上改回 GPU。
            if (Environment.GetEnvironmentVariable("BYOD_GPU") != "1")
            {
                options.RenderingMode = new[] { X11RenderingMode.Software };
            }
            builder = builder.With(options);
        }

        return builder;
    }

    private static void InitializeCef()
    {
        var debug = Environment.GetEnvironmentVariable("BYOD_DEBUG") == "1";

        // CEF 自身日誌，方便診斷 Linux 啟動崩潰（segfault 時仍可能留下線索）
        var logDir = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(logDir);
        var cefLog = Path.Combine(logDir, "cef.log");

        var settings = new CefSettings
        {
            RootCachePath = CachePath,
            WindowlessRenderingEnabled = false,
            PersistSessionCookies = false,
            // Linux 免 root 設定 chrome-sandbox 的必要條件（可攜綠色程式標準做法）。
            // 本 App 僅載入受控評測網域，關閉 renderer sandbox 對防弊無實質影響。
            NoSandbox = true,
            LogFile = cefLog,
            LogSeverity = debug ? CefLogSeverity.Verbose : CefLogSeverity.Warning
        };

        // 以環境變數切換 Linux 常見的相容性旗標（無須重新編譯）：
        //   BYOD_DISABLE_GPU=1  在 VM / 無 GPU 環境避免 GPU 初始化崩潰
        //   BYOD_NO_ZYGOTE=1    停用 zygote 行程（部分發行版需要）
        var flags = new List<KeyValuePair<string, string>>();
        if (Environment.GetEnvironmentVariable("BYOD_DISABLE_GPU") == "1")
        {
            flags.Add(new KeyValuePair<string, string>("disable-gpu", ""));
            flags.Add(new KeyValuePair<string, string>("disable-gpu-compositing", ""));
        }
        if (Environment.GetEnvironmentVariable("BYOD_NO_ZYGOTE") == "1")
        {
            flags.Add(new KeyValuePair<string, string>("no-zygote", ""));
        }

        CefRuntimeLoader.Initialize(
            settings: settings,
            flags: flags.Count > 0 ? flags.ToArray() : null,
            customSchemes: new[]
            {
                new CustomScheme
                {
                    SchemeName = LocalAssetSchemeHandlerFactory.Scheme,
                    DomainName = LocalAssetSchemeHandlerFactory.Host,
                    SchemeHandlerFactory = new LocalAssetSchemeHandlerFactory()
                }
            });
    }

    private static bool _cleaned;

    private static void Cleanup()
    {
        if (_cleaned)
        {
            return;
        }
        _cleaned = true;

        // 題目暫存檔（PDF / docx / db，放在 CEF 關閉前：CEF 關閉可能卡住而被保底 Kill）
        try
        {
            foreach (var cached in LocalAssetSchemeHandlerFactory.CachedFilePaths)
            {
                try { if (File.Exists(cached)) File.Delete(cached); } catch { }
            }
        }
        catch
        {
            // 忽略
        }

        // 資料庫模式的 mysqld（關閉並刪除 TEMP 裡的資料目錄）
        try { ByodKioskBrowser.Execution.MySqlService.Current?.Dispose(); } catch { }

        try
        {
            CefRuntime.Shutdown(); // 先關閉 CEF 才能釋放快取檔案鎖
        }
        catch
        {
            // 忽略
        }

        DeleteCacheDir();
    }

    /// <summary>刪除上次異常結束留在 TEMP 的 CEF 快取、題目 PDF 與編譯暫存（與 run.sh 的 cleanup 相同）。</summary>
    private static void DeleteStaleTempFiles()
    {
        var tmp = Path.GetTempPath();
        foreach (var pattern in new[] { "ByodKiosk_*", "byod_run_*", "byod_mysql_*" })
        {
            foreach (var dir in SafeEnumerate(() => Directory.EnumerateDirectories(tmp, pattern)))
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* 可能仍被使用中 */ }
            }
        }
        foreach (var file in SafeEnumerate(() => Directory.EnumerateFiles(tmp, "byod_exam_*")))
        {
            try { File.Delete(file); } catch { }
        }
    }

    private static IEnumerable<string> SafeEnumerate(Func<IEnumerable<string>> enumerate)
    {
        try { return enumerate().ToList(); } catch { return Array.Empty<string>(); }
    }

    private static void DeleteCacheDir()
    {
        try
        {
            if (!string.IsNullOrEmpty(CachePath) && Directory.Exists(CachePath))
            {
                Directory.Delete(CachePath, recursive: true);
            }
        }
        catch
        {
            // 檔案可能仍被釋放中的行程鎖定；忽略
        }
    }

    /// <summary>
    /// 立即結束整個程式，不經過 CefRuntime.Shutdown（它在 Linux 上可能卡住）。
    /// 先刪暫存（Linux 可刪除仍開啟中的檔案），再殺 CEF 子行程，最後殺自己。
    /// 注意：Process.Kill(entireProcessTree: true) 不可用在自己身上（會丟 InvalidOperationException），
    /// 所以子行程逐一以 tree 方式殺，自己用一般 Kill()。
    /// </summary>
    public static void HardExit()
    {
        try
        {
            foreach (var cached in LocalAssetSchemeHandlerFactory.CachedFilePaths)
            {
                try { if (File.Exists(cached)) File.Delete(cached); } catch { }
            }
        }
        catch
        {
            // 忽略
        }

        // mysqld 自己關（等它結束才能刪資料目錄）；下面再殺其餘子行程
        try { ByodKioskBrowser.Execution.MySqlService.Current?.Dispose(); } catch { }

        foreach (var child in ChildProcessIds())
        {
            try { System.Diagnostics.Process.GetProcessById(child).Kill(entireProcessTree: true); } catch { }
        }

        DeleteCacheDir();

        try { Console.Out.Flush(); } catch { }
        System.Diagnostics.Process.GetCurrentProcess().Kill();
    }

    /// <summary>
    /// 找出 CEF 子行程（renderer / gpu 等）。
    /// Linux：掃描 /proc 找父行程為自己者。Windows：找執行檔位於本程式資料夾內的其他行程
    /// （CEF 子行程未結束時會鎖住快取檔案，HardExit 刪不掉而留下殘留）。
    /// </summary>
    private static List<int> ChildProcessIds()
    {
        var result = new List<int>();
        var self = Environment.ProcessId;
        if (OperatingSystem.IsWindows())
        {
            var baseDir = AppContext.BaseDirectory;
            foreach (var process in System.Diagnostics.Process.GetProcesses())
            {
                try
                {
                    if (process.Id != self &&
                        process.MainModule?.FileName?.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        result.Add(process.Id);
                    }
                }
                catch
                {
                    // 其他使用者 / 系統行程無法讀取路徑
                }
                finally
                {
                    process.Dispose();
                }
            }
            return result;
        }
        if (!OperatingSystem.IsLinux())
        {
            return result;
        }

        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out var pid) || pid == self)
                {
                    continue;
                }
                try
                {
                    // /proc/<pid>/stat：「pid (comm) state ppid …」，comm 可能含空白，故從最後的 ')' 之後解析
                    var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                    var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                    if (fields.Length > 1 && int.TryParse(fields[1], out var ppid) && ppid == self)
                    {
                        result.Add(pid);
                    }
                }
                catch
                {
                    // 行程可能已結束
                }
            }
        }
        catch
        {
            // 忽略
        }
        return result;
    }
}
