using System;

namespace ByodKioskBrowser.Browser;

/// <summary>
/// 註冊到判題網站頁面的 JS 物件（window.hostBridge）。
/// 用於把「在判題頁複製的文字」回報給 C#，再由 C# 推入編輯器的內部剪貼簿，
/// 讓學生能把題目 / 範例輸入複製進編輯器，同時仍封鎖來自 App 以外的系統剪貼簿貼入。
/// 判題頁的貼上同樣只接受 App 內複製的文字（編輯器 / 判題頁），外部內容會被擋下並回報。
/// </summary>
public sealed class HostBridge
{
    /// <summary>使用者在判題頁執行複製時觸發，帶入被複製的文字。</summary>
    public event Action<string>? PageCopied;

    /// <summary>判題頁擋下一次外部剪貼簿貼入時觸發。</summary>
    public event Action? PasteBlocked;

    public void copyFromPage(string text) => PageCopied?.Invoke(text ?? string.Empty);

    public void pasteBlocked() => PasteBlocked?.Invoke();

    /// <summary>使用者在頁面按下滑鼠（用來把鍵盤焦點交給這個瀏覽器）。</summary>
    public event Action? Clicked;

    public void clicked() => Clicked?.Invoke();

    /// <summary>焦點欄位游標位置（CSS 像素, 裝置像素比），供輸入法選字窗定位。</summary>
    public event Action<double, double, double, double>? CaretMoved;

    public void caret(double x, double y, double height, double dpr) => CaretMoved?.Invoke(x, y, height, dpr);

    // ── 資料庫模式：左側 Word 編輯頁（docx.html）也掛這個物件 ──

    /// <summary>文件內容變更（去抖後），帶入目前 HTML；供繳交逾時時使用。</summary>
    public event Action<string>? DocChanged;

    /// <summary>回應 C# 的 __submitDoc() 請求，帶入目前 HTML。</summary>
    public event Action<string>? DocSubmitted;

    /// <summary>頁面回報一則訊息（載入完成 / 失敗等），寫入事件紀錄。</summary>
    public event Action<string>? PageLog;

    /// <summary>學生按下「存檔」/ Ctrl+S，帶入目前 HTML。</summary>
    public event Action<string>? DocSaveRequested;

    public void saveDoc(string html) => DocSaveRequested?.Invoke(html ?? string.Empty);

    public void docChanged(string html) => DocChanged?.Invoke(html ?? string.Empty);

    public void submitDoc(string html) => DocSubmitted?.Invoke(html ?? string.Empty);

    public void log(string message) => PageLog?.Invoke(message ?? string.Empty);
}
