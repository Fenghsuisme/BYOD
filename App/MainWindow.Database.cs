using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using ByodKioskBrowser.Browser;
using ByodKioskBrowser.Execution;
using ByodKioskBrowser.Models;

namespace ByodKioskBrowser;

/// <summary>
/// 資料庫模式（BYOD_MODE=db）：
/// 左側 docx.html 編輯 Drive 上的 Word 題目檔，右側 sql.html 以 sql.js 對 Drive 上的 .db 執行 SQL。
/// 截圖（右）→ 插入文件游標處（左）；結束時把文件轉成 .docx 存到本場資料夾、log 資料夾與桌面。
/// </summary>
public partial class MainWindow
{
    private const string DocFallbackName = "資料庫作答";

    private string SqlHistoryPath => Path.Combine(_sessionFolder, "sql_history.sql");
    private string DocAutosavePath => Path.Combine(_sessionFolder, "作答_自動備份.html");

    private void WireDatabaseBridges()
    {
        // 左側文件：自動同步內容（並寫入本場資料夾備份，當機時監考人員可救回）、繳交回應
        _hostBridge.DocChanged += html =>
        {
            _latestDocHtml = html;
            _ = Task.Run(() =>
            {
                lock (_autosaveLock)
                {
                    try { File.WriteAllText(DocAutosavePath, html); } catch { }
                }
            });
        };
        _hostBridge.DocSubmitted += html =>
        {
            _latestDocHtml = html;
            _docWaiter?.TrySetResult(html);
        };
        _hostBridge.PageLog += msg => _detector.Record(CheatingEventType.Info, "[文件] " + msg);

        // 右側 SQL 頁：剪貼簿 / 輸入法 / 點擊，與判題頁同一套處理
        // SQL 頁只有純文字，由 C# 另外寫入系統剪貼簿（Linux 兩個 CEF 間原生剪貼簿不一定同步）
        _sqlHostBridge.PageCopied += text => OnAppCopied(text, writeSystemClipboard: true);
        _sqlHostBridge.PasteBlocked += () => _detector.Record(
            CheatingEventType.BlockedExternalPaste, "SQL 執行區已封鎖外部剪貼簿貼入。", "sql-paste-blocked");
        _sqlHostBridge.CaretMoved += (x, y, h, dpr) => Dispatcher.UIThread.Post(() => UpdateImeCaret(_editorBrowser, x, y, h, dpr));
        _sqlHostBridge.Clicked += () => Dispatcher.UIThread.Post(() => GiveKeyboardFocus(_editorBrowser));

        _sqlBridge.Screenshot += (dataUrl, width) => Dispatcher.UIThread.Post(() =>
        {
            if (!dataUrl.StartsWith("data:image/png;base64,", StringComparison.Ordinal)) return;
            _judgeBrowser?.ExecuteJavaScript(
                $"window.__insertImage && window.__insertImage({JsString(dataUrl)}, {(int)Math.Clamp(width, 50, 2000)})");
            _detector.Record(CheatingEventType.Info, "SQL 結果截圖已插入文件。");
        });
        _sqlBridge.Executed += AppendSqlHistory;
        _sqlBridge.Reimported += () => _detector.Record(CheatingEventType.Info, "學生重新匯入資料庫（還原為題目原始 .db）。");
        _sqlBridge.RedownloadRequested += () => Dispatcher.UIThread.Post(StartDatabaseExamDownload);
        _sqlBridge.PageLog += msg => _detector.Record(CheatingEventType.Info, "[SQL] " + msg);
    }

    /// <summary>每段執行過的 SQL 即時附加到本場資料夾的 sql_history.sql（當機也保留）。</summary>
    private void AppendSqlHistory(string sql, bool ok, string summary)
    {
        var entry = new StringBuilder()
            .Append("-- [").Append(DateTime.Now.ToString("HH:mm:ss")).Append("] ")
            .Append(ok ? "OK" : "ERROR").Append(": ")
            .AppendLine(summary.Replace('\n', ' ').Replace('\r', ' '))
            .AppendLine(sql.TrimEnd())
            .AppendLine()
            .ToString();
        lock (_sqlHistoryLock)
        {
            try { File.AppendAllText(SqlHistoryPath, entry); } catch { }
        }
    }

    /// <summary>
    /// 背景由 Drive 下載題目 .docx 與 .db（db-id.txt 的資料夾連結）。已下載過的不重抓；
    /// SQL 頁取不到 exam.db 時會再呼叫一次（重試失敗的下載）。
    /// </summary>
    private void StartDatabaseExamDownload()
    {
        // Linux 由 run.sh 讀 db-id.txt 後設 BYOD_DB_ID；Windows 直接執行 exe，改在這裡讀
        var source = Environment.GetEnvironmentVariable("BYOD_DB_ID");
        if (string.IsNullOrWhiteSpace(source)) source = ReadSourceFile("db-id.txt");
        if (string.IsNullOrWhiteSpace(source))
        {
            Console.WriteLine("[BYOD] 未設定資料庫題目來源（請在 db-id.txt 填入 Drive 資料夾連結）。");
            _detector.Record(CheatingEventType.Info, "未設定資料庫題目來源（db-id.txt）。");
            return;
        }
        if (DriveService.FolderId(source) == null)
        {
            Console.WriteLine("[BYOD] db-id.txt 必須是 Drive「資料夾」連結（內含 .docx 與 .db）。");
            _detector.Record(CheatingEventType.Info, "db-id.txt 不是 Drive 資料夾連結。");
            return;
        }
        if (Interlocked.Exchange(ref _dbDownloading, 1) == 1) return;   // 下載中

        _ = Task.Run(async () =>
        {
            try
            {
                await DownloadIfMissingAsync(source, DriveService.Docx, "exam.docx", name => _docOriginalName = name);
                await DownloadIfMissingAsync(source, DriveService.Sqlite, "exam.db", null);
            }
            finally
            {
                Interlocked.Exchange(ref _dbDownloading, 0);
            }
        });
    }

    private async Task DownloadIfMissingAsync(string source, DriveService.FileKind kind, string servedName, Action<string?>? onName)
    {
        if (LocalAssetSchemeHandlerFactory.HasCachedFile(servedName)) return;
        try
        {
            var file = await DriveService.DownloadAsync(source, kind);
            onName?.Invoke(file.OriginalName);
            LocalAssetSchemeHandlerFactory.SetCachedFile(servedName, file.Path);
            Console.WriteLine($"[BYOD] 已下載{kind.Description}：{file.OriginalName} → {file.Path}");
            _detector.Record(CheatingEventType.Info, $"已下載題目{kind.Description}：{file.OriginalName}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[BYOD] {kind.Description}下載失敗：{ex.Message}");
            _detector.Record(CheatingEventType.Info, $"{kind.Description}下載失敗：{ex.Message}");
        }
    }

    /// <summary>
    /// 繳交：取得文件 HTML → 轉 .docx → 存本場資料夾 / log 資料夾 / 桌面，並記錄 SHA-256。
    /// SQL 紀錄（sql_history.sql）一併複製到 log 資料夾。回傳 .docx 是否成功寫入。
    /// </summary>
    private async Task<bool> SubmitDatabaseExamAsync()
    {
        var html = await CollectDocHtmlAsync();
        var fileName = OutputDocxName();

        // 原始 HTML 一定先留一份：轉檔失敗時監考人員仍可救回作答
        try
        {
            Directory.CreateDirectory(Path.Combine(_sessionFolder, "files"));
            await File.WriteAllTextAsync(Path.Combine(_sessionFolder, "files", "作答.html"), html);
        }
        catch { }

        try
        {
            Directory.CreateDirectory(_logCodeFolder);
            lock (_sqlHistoryLock)
            {
                if (File.Exists(SqlHistoryPath))
                    File.Copy(SqlHistoryPath, Path.Combine(_logCodeFolder, "sql_history.sql"), overwrite: true);
            }
            await File.WriteAllTextAsync(Path.Combine(_logCodeFolder, "作答.html"), html);
        }
        catch { }

        if (string.IsNullOrWhiteSpace(html))
        {
            // 文件從未載入（題目下載失敗）：不寫桌面，避免覆蓋同一天先前存好的作答
            _detector.Record(CheatingEventType.Info, "文件尚未載入，未產生 .docx。");
            return false;
        }

        byte[] docx;
        try
        {
            docx = await DocxExporter.ConvertAsync(html);
        }
        catch (Exception ex)
        {
            Console.WriteLine("[BYOD] 轉換 .docx 失敗：" + ex);
            _detector.Record(CheatingEventType.Info, "轉換 .docx 失敗：" + ex.Message);
            return false;
        }

        var saved = false;
        foreach (var dir in new[] { Path.Combine(_sessionFolder, "files"), _logCodeFolder, DesktopFolder() })
        {
            try
            {
                Directory.CreateDirectory(dir);
                await File.WriteAllBytesAsync(Path.Combine(dir, fileName), docx);
                saved = true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BYOD] 寫入 {dir} 失敗：{ex.Message}");
            }
        }

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(docx)).ToLowerInvariant();
        _detector.Record(CheatingEventType.Info, $"繳交檔案 {fileName}", $"sha256={hash}");
        Console.WriteLine($"[BYOD] 已繳交：{fileName}（{docx.Length} bytes）→ {DesktopFolder()}");
        return saved;
    }

    /// <summary>桌面的繳交資料夾 Desktop/資料庫_yyyy-MM-dd/（與 OOP 的規則相同）。</summary>
    private string DesktopFolder()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        if (string.IsNullOrEmpty(desktop))
            desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");
        return Path.Combine(desktop, ExamCategory + "_" + DateTime.Now.ToString("yyyy-MM-dd"));
    }

    /// <summary>輸出檔名：&lt;題目檔名&gt;_作答.docx（取不到題目檔名時用預設名稱）。</summary>
    private string OutputDocxName()
    {
        var baseName = Path.GetFileNameWithoutExtension(_docOriginalName ?? string.Empty);
        foreach (var ch in Path.GetInvalidFileNameChars())
            baseName = baseName.Replace(ch, '_');
        baseName = baseName.Trim().Trim('.');
        return (string.IsNullOrEmpty(baseName) ? DocFallbackName : baseName + "_作答") + ".docx";
    }

    /// <summary>
    /// 請文件頁經 JS 橋接回傳目前 HTML，最多等 3 秒（含截圖時字串較大）；逾時用自動同步的最新版本。
    /// </summary>
    private async Task<string> CollectDocHtmlAsync()
    {
        if (_judgeBrowser == null) return _latestDocHtml;
        var waiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _docWaiter = waiter;
        try
        {
            _judgeBrowser.ExecuteJavaScript("window.__submitDoc && window.__submitDoc()");
            var winner = await Task.WhenAny(waiter.Task, Task.Delay(3000));
            if (winner == waiter.Task) return waiter.Task.Result;
        }
        catch { }
        finally
        {
            _docWaiter = null;
        }
        Console.WriteLine("[BYOD] 文件頁未即時回傳內容，改用最近一次自動同步的版本。");
        return _latestDocHtml;
    }
}
