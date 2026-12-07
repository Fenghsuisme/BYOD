using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace ByodKioskBrowser.Services;

/// <summary>
/// 把 MySQL 腳本（題目 .sql 匯出檔，或學生在執行區輸入的內容）切成一條條敘述，規則與 mysql 命令列相同：
/// 分隔符號預設為 <c>;</c>，可用 <c>DELIMITER //</c> 更換（建立預存程序 / 觸發程序時使用），
/// 字串、反引號名稱與註解內的分隔符號不算；<c>/*! … */</c> 條件註解保留在敘述內交給伺服器處理。
/// 分隔符號狀態會延續到下一次呼叫（與 mysql 命令列一致）。
/// </summary>
public sealed class SqlScriptSplitter
{
    private static readonly Regex DelimiterCommand =
        new(@"\G[ \t]*DELIMITER[ \t]+(\S+)[ \t]*(?:\r?\n|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Delimiter { get; private set; } = ";";

    /// <summary>
    /// 切割腳本。結尾沒有分隔符號的內容也會當成最後一條敘述回傳（執行區按 Ctrl+Enter 時照樣執行）。
    /// 只有空白 / 註解的片段不回傳。
    /// </summary>
    public List<string> Split(string script)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(script)) return result;

        var current = new StringBuilder();
        var i = 0;
        var n = script.Length;
        var atStatementStart = true;

        while (i < n)
        {
            // DELIMITER 是命令列指令，只在敘述開頭（前面只有空白）時才算
            if (atStatementStart)
            {
                var ws = i;
                while (ws < n && char.IsWhiteSpace(script[ws])) ws++;
                var m = DelimiterCommand.Match(script, ws);
                if (m.Success)
                {
                    Delimiter = m.Groups[1].Value;
                    i = m.Index + m.Length;
                    continue;
                }
            }

            var c = script[i];

            if (c is '\'' or '"' or '`')
            {
                var end = SkipQuoted(script, i);
                current.Append(script, i, end - i);
                i = end;
                atStatementStart = false;
                continue;
            }

            if (IsLineComment(script, i))
            {
                var end = script.IndexOf('\n', i);
                end = end < 0 ? n : end + 1;
                current.Append(script, i, end - i);
                i = end;
                continue;
            }

            if (c == '/' && i + 1 < n && script[i + 1] == '*')
            {
                var end = script.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? n : end + 2;
                // 區塊註解（含會執行的 /*! … */）整段保留，內部的分隔符號不算
                current.Append(script, i, end - i);
                i = end;
                atStatementStart = false;
                continue;
            }

            if (string.CompareOrdinal(script, i, Delimiter, 0, Delimiter.Length) == 0)
            {
                Flush(current, result);
                i += Delimiter.Length;
                atStatementStart = true;
                continue;
            }

            // mysql 命令列的 \g / \G 也代表敘述結束
            if (c == '\\' && i + 1 < n && (script[i + 1] == 'g' || script[i + 1] == 'G'))
            {
                Flush(current, result);
                i += 2;
                atStatementStart = true;
                continue;
            }

            current.Append(c);
            if (!char.IsWhiteSpace(c)) atStatementStart = false;
            i++;
        }

        Flush(current, result);
        return result;
    }

    /// <summary>敘述去掉註解與空白後是否還有內容（只有註解的片段不送給伺服器）。</summary>
    public static bool HasContent(string statement)
    {
        var i = 0;
        var n = statement.Length;
        while (i < n)
        {
            var c = statement[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (IsLineComment(statement, i))
            {
                var end = statement.IndexOf('\n', i);
                if (end < 0) return false;
                i = end + 1;
                continue;
            }
            if (c == '/' && i + 1 < n && statement[i + 1] == '*')
            {
                // /*! … */ 條件註解會被執行，算有內容
                if (i + 2 < n && statement[i + 2] == '!') return true;
                var end = statement.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) return false;
                i = end + 2;
                continue;
            }
            return true;
        }
        return false;
    }

    private static void Flush(StringBuilder current, List<string> result)
    {
        var text = current.ToString().Trim();
        current.Clear();
        if (HasContent(text)) result.Add(text);
    }

    /// <summary>-- 後面要接空白（MySQL 規則）或行尾；# 直接是單行註解。</summary>
    private static bool IsLineComment(string s, int i)
    {
        if (s[i] == '#') return true;
        return s[i] == '-' && i + 1 < s.Length && s[i + 1] == '-' &&
               (i + 2 >= s.Length || char.IsWhiteSpace(s[i + 2]));
    }

    /// <summary>回傳引號結束後的位置；支援反斜線跳脫與連續兩個引號。未結束則到字串尾。</summary>
    private static int SkipQuoted(string s, int start)
    {
        var quote = s[start];
        var i = start + 1;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '\\' && quote != '`') { i += 2; continue; }
            if (c == quote)
            {
                if (i + 1 < s.Length && s[i + 1] == quote) { i += 2; continue; }
                return i + 1;
            }
            i++;
        }
        return s.Length;
    }
}
