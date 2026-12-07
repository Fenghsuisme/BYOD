using System;

namespace ByodKioskBrowser.Browser;

/// <summary>
/// 資料庫模式右側 SQL 執行頁（sql.html）的 JS 物件（window.sqlBridge）。
/// SQL 本身在頁面內以 sql.js（WebAssembly）執行，資料庫只存在記憶體；
/// 這裡只負責把截圖送到左側文件、記錄執行過的 SQL、以及重新下載題目檔。
/// 方法可能在 CEF 執行緒被呼叫，事件訂閱者需自行切回 UI 執行緒。
/// </summary>
public sealed class SqlBridge
{
    /// <summary>截圖完成：PNG data URL 與顯示寬度（CSS 像素），插入左側文件游標處。</summary>
    public event Action<string, double>? Screenshot;

    /// <summary>執行了一段 SQL：(SQL 原文, 是否成功, 結果摘要)。</summary>
    public event Action<string, bool, string>? Executed;

    /// <summary>學生重新匯入資料庫（還原為題目原始 .db）。</summary>
    public event Action? Reimported;

    /// <summary>頁面取不到 exam.db（下載失敗）→ 請 C# 重新從 Drive 下載。</summary>
    public event Action? RedownloadRequested;

    /// <summary>頁面回報一則訊息，寫入事件紀錄。</summary>
    public event Action<string>? PageLog;

    public void screenshot(string dataUrl, double width) => Screenshot?.Invoke(dataUrl ?? string.Empty, width);

    public void executed(string sql, bool ok, string summary) =>
        Executed?.Invoke(sql ?? string.Empty, ok, summary ?? string.Empty);

    public void reimported() => Reimported?.Invoke();

    public void redownload() => RedownloadRequested?.Invoke();

    public void log(string message) => PageLog?.Invoke(message ?? string.Empty);
}
