using System;
using System.IO;
using System.IO.Compression;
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
/// 資料庫模式：把左側編輯器的 HTML 轉成原生 .docx（段落 / 表格 / 圖片皆為 Word 原生元素，
/// Word、LibreOffice、Google 文件都能正常開啟）。
/// </summary>
public static class DocxExporter
{
    public static async Task<byte[]> ConvertAsync(string html, CancellationToken cancellationToken = default)
    {
        using var stream = new MemoryStream();
        using (var package = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var mainPart = package.AddMainDocumentPart();
            mainPart.Document = new Document(new Body());
            AddDefaultStyles(mainPart);

            var converter = new HtmlConverter(mainPart, new DataUriOnlyWebRequest());
            await converter.ParseBody(html ?? string.Empty, cancellationToken);

            // A4 版面、約 2 公分邊界（截圖寬度以 600px ≈ 15.9 公分為上限，放得下）
            mainPart.Document.Body!.AppendChild(new SectionProperties(
                new PageSize { Width = 11906U, Height = 16838U },
                new PageMargin { Top = 1134, Bottom = 1134, Left = 1134U, Right = 1134U, Header = 567U, Footer = 567U, Gutter = 0U }));
            mainPart.Document.Save();
        }
        return MakeRelationshipTargetsRelative(stream.ToArray());
    }

    /// <summary>
    /// OpenXML SDK 寫出的關聯目標是絕對路徑（Target="/word/document.xml"）。Word / LibreOffice 能讀，
    /// 但 macOS（Pages、預覽、textutil）等較嚴格的讀取器會判定格式錯誤 → 改寫成相對路徑。
    /// </summary>
    private static byte[] MakeRelationshipTargetsRelative(byte[] package)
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

    /// <summary>預設字型：英數 Calibri、中文 微軟正黑體（Linux / Mac 開啟時會自動以相近字型替代）。</summary>
    private static void AddDefaultStyles(MainDocumentPart mainPart)
    {
        var stylesPart = mainPart.AddNewPart<StyleDefinitionsPart>();
        stylesPart.Styles = new Styles(
            new DocDefaults(
                new RunPropertiesDefault(new RunPropertiesBaseStyle(
                    new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", EastAsia = "Microsoft JhengHei", ComplexScript = "Calibri" },
                    new FontSize { Val = "24" },
                    new FontSizeComplexScript { Val = "24" },
                    new Languages { Val = "en-US", EastAsia = "zh-TW" })),
                new ParagraphPropertiesDefault(new ParagraphPropertiesBaseStyle(
                    new SpacingBetweenLines { After = "120", Line = "276", LineRule = LineSpacingRuleValues.Auto }))));
        stylesPart.Styles.Save();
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
