using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using HtmlToOpenXml;
using HtmlToOpenXml.IO;

namespace ByodKioskBrowser.Execution;

/// <summary>
/// 資料庫模式的 Word 作答卷：「原檔不動，只插入答案」。
/// <list type="number">
/// <item><see cref="Prepare"/>：在原始 docx 每個頂層區塊（段落 / 表格）開頭加上書籤 byod_b{i}，給頁面原樣顯示
/// （docx-preview 會把書籤畫成 id 相同的元素），並產生區塊清單（哪些是題號段落）供頁面自動放作答區。</item>
/// <item><see cref="InsertAnswersAsync"/>：繳交時打開老師的<b>原始</b> docx，把各作答區的內容插到對應區塊之後。
/// 題目本身完全沒有經過轉換，字型、題號、表格、頁首頁尾都保持原樣。</item>
/// </list>
/// 兩邊用同一個 <see cref="Blocks"/> 列舉頂層區塊，編號一定一致。
/// </summary>
public static class DocxAnswerSheet
{
    public const string AnchorPrefix = "byod_b";
    private const int AnchorIdBase = 900000;   // 書籤 id，避開文件原有的書籤

    /// <summary>頂層區塊的資訊（給頁面判斷要在哪裡自動放作答區）。</summary>
    public sealed record BlockInfo(int Index, string Kind, bool Numbered, string Text);

    /// <summary>在原始 docx 加上區塊書籤，回傳 (加了書籤的 docx, 區塊清單 JSON)。</summary>
    public static (byte[] Docx, string BlocksJson) Prepare(byte[] original)
    {
        using var stream = new MemoryStream();
        stream.Write(original);
        var infos = new List<BlockInfo>();
        using (var doc = WordprocessingDocument.Open(stream, true))
        {
            var main = doc.MainDocumentPart ?? throw new InvalidDataException("不是 Word 文件（找不到主文件）");
            var blocks = Blocks(main);
            for (var i = 0; i < blocks.Count; i++)
            {
                var block = blocks[i];
                var para = block as Paragraph ?? block.Descendants<Paragraph>().FirstOrDefault();
                if (para != null)
                {
                    var id = (AnchorIdBase + i).ToString();
                    var start = new BookmarkStart { Id = id, Name = AnchorPrefix + i };
                    var end = new BookmarkEnd { Id = id };
                    if (para.ParagraphProperties != null)
                    {
                        para.ParagraphProperties.InsertAfterSelf(start);
                    }
                    else
                    {
                        para.PrependChild(start);
                    }
                    start.InsertAfterSelf(end);
                }
                infos.Add(new BlockInfo(
                    i,
                    block is Table ? "table" : "p",
                    block is Paragraph p && IsNumbered(main, p),
                    Truncate(block.InnerText.Trim(), 200)));
            }
            main.Document.Save();
        }
        var json = JsonSerializer.Serialize(infos, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        return (stream.ToArray(), json);
    }

    /// <summary>一則作答：插在第 Block 個頂層區塊之後的 HTML。</summary>
    public sealed record Answer(int Block, string Html);

    /// <summary>把作答插入原始 docx（同一區塊的多則作答依順序排列），回傳新的 docx。</summary>
    public static async Task<byte[]> InsertAnswersAsync(byte[] original, IReadOnlyList<Answer> answers, CancellationToken cancellationToken = default)
    {
        using var stream = new MemoryStream();
        stream.Write(original);
        using (var doc = WordprocessingDocument.Open(stream, true))
        {
            var main = doc.MainDocumentPart ?? throw new InvalidDataException("不是 Word 文件（找不到主文件）");
            var blocks = Blocks(main);
            var converter = new HtmlConverter(main, new DataUriOnlyWebRequest());
            var body = main.Document.Body!;

            // 每個區塊記住「最後插入的位置」，同一題多個作答區依序往下接
            var insertAfter = new Dictionary<int, OpenXmlElement>();
            foreach (var answer in answers)
            {
                if (string.IsNullOrWhiteSpace(answer.Html)) continue;
                var elements = (await converter.ParseAsync(answer.Html, cancellationToken)).ToList();
                if (elements.Count == 0) continue;

                OpenXmlElement anchor;
                if (insertAfter.TryGetValue(answer.Block, out var last))
                {
                    anchor = last;
                }
                else if (answer.Block >= 0 && answer.Block < blocks.Count)
                {
                    anchor = blocks[answer.Block];
                }
                else
                {
                    // 對不到區塊（不應發生）：接在文件最後、節屬性之前
                    anchor = body.Elements().LastOrDefault(e => e is not SectionProperties) ?? body.AppendChild(new Paragraph());
                }

                foreach (var el in elements)
                {
                    anchor = anchor.InsertAfterSelf(el);
                }
                insertAfter[answer.Block] = anchor;
            }
            main.Document.Save();
        }
        return MakeRelationshipTargetsRelative(stream.ToArray());
    }

    /// <summary>頂層區塊：body 的直接子元素，不含節屬性與書籤等非內容元素。</summary>
    private static List<OpenXmlElement> Blocks(MainDocumentPart main) =>
        main.Document.Body?.Elements()
            .Where(e => e is Paragraph or Table or SdtBlock or CustomXmlBlock)
            .ToList() ?? new List<OpenXmlElement>();

    /// <summary>段落是否帶自動編號（直接設定，或段落樣式帶編號）。</summary>
    private static bool IsNumbered(MainDocumentPart main, Paragraph p)
    {
        var numPr = p.ParagraphProperties?.NumberingProperties;
        if (numPr != null) return numPr.NumberingId?.Val?.Value != 0;
        var styleId = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        if (styleId == null) return false;
        var styles = main.StyleDefinitionsPart?.Styles;
        for (var depth = 0; styleId != null && styles != null && depth < 10; depth++)
        {
            var style = styles.Elements<Style>().FirstOrDefault(s => s.StyleId?.Value == styleId);
            if (style == null) return false;
            var sNum = style.StyleParagraphProperties?.NumberingProperties;
            if (sNum != null) return sNum.NumberingId?.Val?.Value != 0;
            styleId = style.BasedOn?.Val?.Value;
        }
        return false;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>
    /// OpenXML SDK 新增部件（作答截圖）時寫的關聯目標是絕對路徑（Target="/media/x.png"）。Word / LibreOffice 能讀，
    /// 但 macOS（Pages、預覽）等較嚴格的讀取器會判定格式錯誤 → 改寫成相對路徑。
    /// </summary>
    internal static byte[] MakeRelationshipTargetsRelative(byte[] package)
    {
        using var stream = new MemoryStream();
        stream.Write(package);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            foreach (var entry in zip.Entries.Where(e => e.FullName.EndsWith(".rels", StringComparison.Ordinal)).ToList())
            {
                string xml;
                using (var reader = new StreamReader(entry.Open()))
                    xml = reader.ReadToEnd();

                // "word/_rels/document.xml.rels" 描述的是 "word/document.xml" → 相對於 "word/"
                var relsDir = Path.GetDirectoryName(entry.FullName)?.Replace('\\', '/') ?? string.Empty;
                var sourceDir = relsDir.EndsWith("_rels", StringComparison.Ordinal) ? relsDir[..^"_rels".Length] : relsDir;
                var baseUri = new Uri("http://package/" + sourceDir);

                var fixedXml = Regex.Replace(xml, "Target=\"(/[^\"]*)\"", m =>
                {
                    var target = new Uri("http://package" + m.Groups[1].Value);
                    var relative = Uri.UnescapeDataString(baseUri.MakeRelativeUri(target).ToString());
                    return $"Target=\"{relative}\"";
                });
                if (fixedXml == xml) continue;

                entry.Delete();
                using var writer = new StreamWriter(zip.CreateEntry(entry.FullName).Open());
                writer.Write(fixedXml);
            }
        }
        return stream.ToArray();
    }

    /// <summary>
    /// 只允許內嵌的 data: 圖片。預設實作會依 &lt;img src&gt; 連網下載或讀取本機檔案，
    /// 考試環境不允許（也避免 HTML 被塞入 file:/// 路徑而把本機檔案打包進答案）。
    /// </summary>
    private sealed class DataUriOnlyWebRequest : IWebRequest
    {
        private readonly DefaultWebRequest _inner = new();

        public bool SupportsProtocol(string protocol) =>
            string.Equals(protocol, "data", StringComparison.OrdinalIgnoreCase);

        public Task<Resource?> FetchAsync(Uri requestUri, CancellationToken cancellationToken) =>
            SupportsProtocol(requestUri.Scheme)
                ? _inner.FetchAsync(requestUri, cancellationToken)
                : Task.FromResult<Resource?>(null);
    }
}
