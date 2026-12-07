using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ByodKioskBrowser.Execution;

/// <summary>
/// 由 Google Drive 下載公開的題目檔（由 C# 抓取，非瀏覽器導航，因此不需將 google 加入白名單、
/// 學生也無法藉此存取自己的雲端硬碟）。
/// 支援來源：資料夾連結/ID（依副檔名找裡面的檔案）、檔案連結/ID。
/// 下載的暫存檔一律命名為 byod_exam_*，由 Program 於結束時與下次啟動時清除。
/// </summary>
public static class DriveService
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true })
    {
        Timeout = TimeSpan.FromSeconds(60)
    };

    static DriveService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (BYOD-Kiosk)");
    }

    /// <summary>一種要下載的題目檔：副檔名與內容檢查（magic bytes）。</summary>
    public sealed record FileKind(string Extension, string Description, Func<byte[], bool> IsValid);

    public static readonly FileKind Pdf = new(".pdf", "PDF", b => StartsWith(b, "%PDF"));
    // .docx 是 zip 檔
    public static readonly FileKind Docx = new(".docx", "Word 檔（.docx）", b => StartsWith(b, "PK\u0003\u0004"));
    // MySQL 匯出檔（phpMyAdmin / mysqldump）：純文字；擋掉 Drive 回傳的 HTML 錯誤頁
    public static readonly FileKind Sql = new(".sql", "MySQL 匯出檔（.sql）", LooksLikeSqlDump);

    /// <summary>下載的檔案：暫存路徑與 Drive 上的原始檔名（檔案連結模式下可能為 null）。</summary>
    public sealed record DownloadedFile(string Path, string? OriginalName);

    /// <summary>依來源（資料夾/檔案 連結或 ID）下載一個指定種類的檔案到暫存檔。</summary>
    public static async Task<DownloadedFile> DownloadAsync(string source, FileKind kind)
    {
        source = source.Trim();

        var folderId = FolderId(source);
        if (folderId != null)
        {
            var entries = await ListFolderAsync(folderId);
            var entry = entries.FirstOrDefault(e => e.Title.EndsWith(kind.Extension, StringComparison.OrdinalIgnoreCase));
            // 只找 PDF 時沿用舊行為：配對不到檔名就退回第一個項目
            if (entry == default && kind == Pdf) entry = entries.FirstOrDefault();
            if (entry == default)
                throw new InvalidDataException($"該 Drive 資料夾中找不到{kind.Description}（請確認資料夾為公開、且內含{kind.Extension} 檔）。");
            return new DownloadedFile(await DownloadFileAsync(entry.Id, kind), entry.Title);
        }

        var id = Match(source, @"/file/d/([-\w]{15,})")
                 ?? Match(source, @"[?&]id=([-\w]{15,})")
                 ?? (Regex.IsMatch(source, @"^[-\w]{15,}$") ? source : null)
                 ?? throw new InvalidDataException("無法解析 Drive 來源（請貼上資料夾或檔案的分享連結）。");
        return new DownloadedFile(await DownloadFileAsync(id, kind), null);
    }

    /// <summary>來源是否為資料夾連結。</summary>
    public static string? FolderId(string source) => Match(source.Trim(), @"/folders/([-\w]{15,})");

    /// <summary>讀取公開資料夾清單，回傳 (檔案ID, 檔名)（無需 API 金鑰）。</summary>
    private static async Task<List<(string Id, string Title)>> ListFolderAsync(string folderId)
    {
        var url = $"https://drive.google.com/embeddedfolderview?id={folderId}#list";
        var html = await Http.GetStringAsync(url);

        // embeddedfolderview 的項目含 id="entry-<ID>" 與標題
        var ids = Regex.Matches(html, @"entry-([-\w]{15,})").Select(m => m.Groups[1].Value).ToList();
        var titles = Regex.Matches(html, @"flip-entry-title[^>]*>([^<]+)<")
            .Select(m => System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim()).ToList();

        var result = new List<(string, string)>();
        for (var i = 0; i < ids.Count; i++)
        {
            result.Add((ids[i], i < titles.Count ? titles[i] : string.Empty));
        }
        return result;
    }

    /// <summary>以檔案 ID 下載公開檔案；驗證內容種類。</summary>
    private static async Task<string> DownloadFileAsync(string fileId, FileKind kind)
    {
        var url = $"https://drive.google.com/uc?export=download&id={fileId}";
        var bytes = await Http.GetByteArrayAsync(url);

        if (!kind.IsValid(bytes))
        {
            throw new InvalidDataException($"下載的內容不是{kind.Description}（請確認檔案為公開、且非過大觸發掃描頁）。");
        }

        var path = Path.Combine(Path.GetTempPath(), "byod_exam_" + Guid.NewGuid().ToString("N") + kind.Extension);
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    private static bool LooksLikeSqlDump(byte[] bytes)
    {
        var head = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 1 << 20)).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (head.StartsWith('<')) return false;
        return head.Contains("CREATE", StringComparison.OrdinalIgnoreCase) || head.Contains("INSERT", StringComparison.OrdinalIgnoreCase);
    }

    private static bool StartsWith(byte[] bytes, string prefix)
    {
        var p = Encoding.ASCII.GetBytes(prefix);
        return bytes.Length >= p.Length && bytes.AsSpan(0, p.Length).SequenceEqual(p);
    }

    private static string? Match(string input, string pattern)
    {
        var m = Regex.Match(input, pattern);
        return m.Success ? m.Groups[1].Value : null;
    }
}
