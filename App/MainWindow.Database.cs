using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using ByodKioskBrowser.Browser;
using ByodKioskBrowser.Execution;
using ByodKioskBrowser.Models;

namespace ByodKioskBrowser;

/// <summary>
/// 資料庫模式（BYOD_MODE=db）：
/// 左側 docx.html 原樣顯示 Drive 上的 Word 作答卷，學生在作答區作答（題目不能改）；右側 sql.html 是 MySQL 執行區，
/// SQL 交給內附的 MySQL 8.0（MySqlService）執行，題目資料為同一個 Drive 資料夾裡的 .sql 匯出檔。
/// 截圖（右）→ 插入作答區（左）；存檔 / 結束時把作答插進老師的原始 docx（DocxAnswerSheet），
/// 存到本場資料夾、log 資料夾與桌面。文件頁與 C# 之間傳的是作答 JSON：[{block, html}, …]。
/// </summary>
public partial class MainWindow
{
    private const string DocFallbackName = "資料庫作答";

    private MySqlService? _mysql;
    private volatile string? _sqlDumpPath;
    private volatile string? _sqlDumpName;
    private int _reimporting;

    private string SqlHistoryPath => Path.Combine(_sessionFolder, "sql_history.sql");
    private string DocAutosavePath => Path.Combine(_sessionFolder, "作答_自動備份.json");
    // 老師的原始 docx（未加書籤）：繳交時把作答插進這份
    private volatile byte[]? _docOriginalBytes;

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
        _hostBridge.DocSaveRequested += html => Dispatcher.UIThread.Post(async () => await ManualSaveAsync(html));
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
        _sqlBridge.PageReady += () =>
        {
            Dispatcher.UIThread.Post(PushSqlStatus);
            _ = Task.Run(PushSqlSchemaAsync);
        };
        _sqlBridge.ExecuteRequested += (id, sql) => _ = Task.Run(() => ExecuteSqlAsync(id, sql));
        _sqlBridge.CancelRequested += () => _ = Task.Run(async () =>
        {
            if (_mysql != null) await _mysql.CancelAsync();
            _detector.Record(CheatingEventType.Info, "學生中止查詢。");
        });
        _sqlBridge.ReimportRequested += () => _ = Task.Run(ReimportAsync);
        _sqlBridge.PageLog += msg => _detector.Record(CheatingEventType.Info, "[SQL] " + msg);
    }

    /// <summary>
    /// 開考：背景同時進行 ① 啟動 MySQL ② 由 Drive 下載題目 .docx 與 .sql，兩者都好了就匯入。
    /// 學生看題目的同時 MySQL 就在準備，通常幾秒到十幾秒內就緒。
    /// </summary>
    private void StartDatabaseExam()
    {
        // Linux 由 run.sh 讀 db-id.txt 後設 BYOD_DB_ID；Windows 直接執行 exe，改在這裡讀
        var source = Environment.GetEnvironmentVariable("BYOD_DB_ID");
        if (string.IsNullOrWhiteSpace(source)) source = ReadSourceFile("db-id.txt");
        if (string.IsNullOrWhiteSpace(source) || DriveService.FolderId(source) == null)
        {
            var msg = string.IsNullOrWhiteSpace(source)
                ? "未設定題目來源（db-id.txt），請通知監考人員。"
                : "db-id.txt 必須是 Drive「資料夾」連結（內含 .docx 與 .sql），請通知監考人員。";
            Console.WriteLine("[BYOD] " + msg);
            _detector.Record(CheatingEventType.Info, msg);
            PushSqlStatus("failed", msg);
            return;
        }

        _mysql = MySqlService.Create();
        if (_mysql == null)
        {
            const string msg = "找不到內附的 MySQL（程式資料夾的 mysql/），請通知監考人員。";
            Console.WriteLine("[BYOD] " + msg);
            _detector.Record(CheatingEventType.Info, msg);
            PushSqlStatus("failed", msg);
        }
        else
        {
            _mysql.StateChanged += (state, message) =>
            {
                Console.WriteLine($"[BYOD-mysql] {state}：{message}");
                if (state is MySqlService.ServiceState.Ready or MySqlService.ServiceState.Failed)
                    _detector.Record(CheatingEventType.Info, "MySQL：" + message);
                Dispatcher.UIThread.Post(PushSqlStatus);
                if (state == MySqlService.ServiceState.Ready) _ = Task.Run(PushSqlSchemaAsync);
            };
        }

        // 題目 Word 檔
        _ = Task.Run(() => DownloadWithRetryAsync(source, DriveService.Docx, file =>
        {
            _docOriginalName = file.OriginalName;
            var original = File.ReadAllBytes(file.Path);
            // 加上區塊書籤的副本給頁面原樣顯示；區塊清單讓頁面自動在題目下方放作答區
            var (anchored, blocksJson) = DocxAnswerSheet.Prepare(original);
            var anchoredPath = file.Path[..^".docx".Length] + "_view.docx";
            var blocksPath = file.Path[..^".docx".Length] + "_blocks.json";
            File.WriteAllBytes(anchoredPath, anchored);
            File.WriteAllText(blocksPath, blocksJson);
            _docOriginalBytes = original;
            LocalAssetSchemeHandlerFactory.SetCachedFile("exam-original.docx", file.Path);   // 只登記以便結束時刪除
            LocalAssetSchemeHandlerFactory.SetCachedFile("exam-blocks.json", blocksPath);
            LocalAssetSchemeHandlerFactory.SetCachedFile("exam.docx", anchoredPath);
        }));

        // MySQL 啟動 + 題目 .sql 下載 → 匯入
        if (_mysql == null) return;
        var mysql = _mysql;
        _ = Task.Run(async () =>
        {
            var start = mysql.StartAsync();
            var dump = DownloadWithRetryAsync(source, DriveService.Sql, file =>
            {
                _sqlDumpPath = file.Path;
                _sqlDumpName = file.OriginalName;
                // 登記為暫存題目檔：結束時一併刪除（app:// 不會提供 .sql 給頁面）
                LocalAssetSchemeHandlerFactory.SetCachedFile("exam.sql", file.Path);
            });
            try
            {
                await Task.WhenAll(start, dump);
                if (_sqlDumpPath != null)
                    await mysql.ImportAsync(_sqlDumpPath, Path.GetFileNameWithoutExtension(_sqlDumpName));
            }
            catch (Exception ex)
            {
                Console.WriteLine("[BYOD-mysql] 準備資料庫失敗：" + ex.Message);
            }
        });
    }

    /// <summary>由 Drive 下載題目檔；失敗時每 10 秒重試，最多 12 次（約 2 分鐘）。</summary>
    private async Task DownloadWithRetryAsync(string source, DriveService.FileKind kind, Action<DriveService.DownloadedFile> onDone)
    {
        for (var attempt = 1; attempt <= 12; attempt++)
        {
            try
            {
                var file = await DriveService.DownloadAsync(source, kind);
                onDone(file);
                Console.WriteLine($"[BYOD] 已下載{kind.Description}：{file.OriginalName} → {file.Path}");
                _detector.Record(CheatingEventType.Info, $"已下載題目{kind.Description}：{file.OriginalName}");
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BYOD] {kind.Description}下載失敗（第 {attempt} 次）：{ex.Message}");
                if (attempt == 1 || attempt == 12)
                    _detector.Record(CheatingEventType.Info, $"{kind.Description}下載失敗（第 {attempt} 次）：{ex.Message}");
                if (kind == DriveService.Sql)
                    Dispatcher.UIThread.Post(() => PushSqlStatus("starting", $"題目資料下載失敗，重試中（{attempt}/12）：{ex.Message}"));
                if (attempt < 12) await Task.Delay(10000);
            }
        }
        if (kind == DriveService.Sql)
            Dispatcher.UIThread.Post(() => PushSqlStatus("failed", "無法下載題目資料（.sql），請通知監考人員。"));
    }

    /// <summary>學生按「重新匯入」：還原為題目原始資料（MySQL 停了會重新啟動；.sql 沒下載成功會再下載一次）。</summary>
    private async Task ReimportAsync()
    {
        if (_mysql == null || Interlocked.Exchange(ref _reimporting, 1) == 1) return;
        try
        {
            _detector.Record(CheatingEventType.Info, "學生重新匯入資料庫。");
            AppendSqlHistory("-- 重新匯入資料庫", true, "還原為題目原始資料");
            if (_sqlDumpPath == null || !File.Exists(_sqlDumpPath))
            {
                var source = Environment.GetEnvironmentVariable("BYOD_DB_ID");
                if (string.IsNullOrWhiteSpace(source)) source = ReadSourceFile("db-id.txt");
                if (!string.IsNullOrWhiteSpace(source))
                    await DownloadWithRetryAsync(source, DriveService.Sql, file =>
                    {
                        _sqlDumpPath = file.Path;
                        _sqlDumpName = file.OriginalName;
                        LocalAssetSchemeHandlerFactory.SetCachedFile("exam.sql", file.Path);
                    });
            }
            if (_sqlDumpPath != null)
                await _mysql.ImportAsync(_sqlDumpPath, Path.GetFileNameWithoutExtension(_sqlDumpName));
        }
        catch (Exception ex)
        {
            Console.WriteLine("[BYOD-mysql] 重新匯入失敗：" + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _reimporting, 0);
        }
    }

    /// <summary>執行學生輸入的 SQL，結果推回頁面並寫入 sql_history.sql。</summary>
    private async Task ExecuteSqlAsync(string id, string sql)
    {
        string json;
        if (_mysql == null)
        {
            json = "{\"items\":[{\"error\":\"MySQL 無法使用，請通知監考人員。\"}],\"delimiter\":\";\"}";
        }
        else
        {
            var result = await _mysql.ExecuteAsync(sql);
            json = result.ToJson();
            var ok = result.Items.All(i => i.Error == null);
            AppendSqlHistory(sql, ok, string.Join("; ", result.Items.Select(i => i.Summary)));
        }
        Dispatcher.UIThread.Post(() =>
            _editorBrowser?.ExecuteJavaScript($"window.__sqlResult && window.__sqlResult({JsString(id)}, {json})"));
        // 執行的可能是 CREATE / ALTER / DROP / USE：更新 Tab 自動補字用的資料表與欄位
        await PushSqlSchemaAsync();
    }

    /// <summary>把目前資料庫的資料表與欄位推給執行區（Tab 自動補字）。</summary>
    private async Task PushSqlSchemaAsync()
    {
        if (_mysql == null) return;
        var json = JsonSerializer.Serialize(await _mysql.GetSchemaAsync());
        Dispatcher.UIThread.Post(() =>
            _editorBrowser?.ExecuteJavaScript($"window.__sqlSchema && window.__sqlSchema({json})"));
    }

    private void PushSqlStatus()
    {
        if (_mysql == null) return;
        var state = _mysql.State switch
        {
            MySqlService.ServiceState.Ready => "ready",
            MySqlService.ServiceState.Failed => "failed",
            MySqlService.ServiceState.Importing => "importing",
            _ => "starting"
        };
        PushSqlStatus(state, _mysql.StatusMessage);
    }

    private void PushSqlStatus(string state, string message) =>
        _editorBrowser?.ExecuteJavaScript(
            $"window.__sqlStatus && window.__sqlStatus({JsString(state)}, {JsString(message)}, {JsString(_mysql?.Database ?? "")}, {JsString(_mysql?.Delimiter ?? ";")})");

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

    /// <summary>學生按「存檔」：寫出 .docx（不結束程式），把結果回報給文件頁顯示。</summary>
    private async Task ManualSaveAsync(string html)
    {
        _latestDocHtml = html;
        bool ok;
        string msg;
        try
        {
            ok = await SaveDocxAsync(html);
            msg = ok
                ? $"已存檔 {DateTime.Now:HH:mm:ss}（桌面/{Path.GetFileName(DesktopFolder())}/{OutputDocxName()}）"
                : "存檔失敗，請通知監考人員";
        }
        catch (Exception ex)
        {
            ok = false;
            msg = "存檔失敗：" + ex.Message;
        }
        _detector.Record(CheatingEventType.Info, ok ? "學生手動存檔。" : "學生手動存檔失敗。");
        _judgeBrowser?.ExecuteJavaScript(
            $"window.__saveResult && window.__saveResult({(ok ? "true" : "false")}, {JsString(msg)})");
    }

    /// <summary>
    /// 結束繳交：向文件頁取得最新 HTML 後存成 .docx。回傳 .docx 是否成功寫入。
    /// </summary>
    private async Task<bool> SubmitDatabaseExamAsync()
    {
        var html = await CollectDocHtmlAsync();
        return await SaveDocxAsync(html);
    }

    // 手動存檔與結束繳交可能同時發生（連按 / 存檔中按結束），一次只寫一份
    private readonly SemaphoreSlim _saveLock = new(1, 1);

    /// <summary>
    /// 把文件 HTML 轉成 .docx 存到本場資料夾 / log 資料夾 / 桌面，並記錄 SHA-256。
    /// SQL 紀錄（sql_history.sql）一併複製到 log 資料夾。回傳 .docx 是否成功寫入。
    /// </summary>
    private async Task<bool> SaveDocxAsync(string html)
    {
        await _saveLock.WaitAsync();
        try
        {
            return await SaveDocxCoreAsync(html);
        }
        finally
        {
            _saveLock.Release();
        }
    }

    private async Task<bool> SaveDocxCoreAsync(string html)
    {
        var fileName = OutputDocxName();

        // 作答 JSON 一定先留一份：轉檔失敗時監考人員仍可救回作答
        try
        {
            Directory.CreateDirectory(Path.Combine(_sessionFolder, "files"));
            await File.WriteAllTextAsync(Path.Combine(_sessionFolder, "files", "作答.json"), html);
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
            await File.WriteAllTextAsync(Path.Combine(_logCodeFolder, "作答.json"), html);
        }
        catch { }

        var original = _docOriginalBytes;
        if (string.IsNullOrWhiteSpace(html) || original == null)
        {
            // 文件從未載入（題目下載失敗）：不寫桌面，避免覆蓋同一天先前存好的作答
            _detector.Record(CheatingEventType.Info, "文件尚未載入，未產生 .docx。");
            return false;
        }

        byte[] docx;
        try
        {
            var answers = JsonSerializer.Deserialize<List<DocxAnswerSheet.Answer>>(html,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new List<DocxAnswerSheet.Answer>();
            docx = await DocxAnswerSheet.InsertAnswersAsync(original, answers);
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
