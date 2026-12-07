using System;

namespace ByodKioskBrowser.Browser;

/// <summary>
/// 資料庫模式右側 SQL 執行頁（sql.html）的 JS 物件（window.sqlBridge）。
/// SQL 交給 C# 端內附的 MySQL 執行（MySqlService），結果以 window.__sqlResult(json) 推回頁面；
/// MySQL 狀態（啟動中 / 匯入中 / 就緒 / 失敗）以 window.__sqlStatus(json) 推回。
/// 方法可能在 CEF 執行緒被呼叫，事件訂閱者需自行切回 UI 執行緒或背景執行。
/// </summary>
public sealed class SqlBridge
{
    /// <summary>頁面載入完成，請 C# 推送目前的 MySQL 狀態。</summary>
    public event Action? PageReady;

    /// <summary>執行 SQL：(請求編號, 輸入內容)。</summary>
    public event Action<string, string>? ExecuteRequested;

    /// <summary>中止正在執行的查詢。</summary>
    public event Action? CancelRequested;

    /// <summary>重新匯入題目資料（還原資料庫）。</summary>
    public event Action? ReimportRequested;

    /// <summary>截圖完成：PNG data URL 與顯示寬度（CSS 像素），插入左側文件游標處。</summary>
    public event Action<string, double>? Screenshot;

    /// <summary>頁面回報一則訊息，寫入事件紀錄。</summary>
    public event Action<string>? PageLog;

    public void ready() => PageReady?.Invoke();

    public void execute(string id, string sql) => ExecuteRequested?.Invoke(id ?? string.Empty, sql ?? string.Empty);

    public void cancel() => CancelRequested?.Invoke();

    public void reimport() => ReimportRequested?.Invoke();

    public void screenshot(string dataUrl, double width) => Screenshot?.Invoke(dataUrl ?? string.Empty, width);

    public void log(string message) => PageLog?.Invoke(message ?? string.Empty);
}
