using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace ByodKioskBrowser.Execution;

/// <summary>
/// <c>ByodKioskBrowser --mysql-selftest [題目.sql [查詢.sql]]</c>：不開視窗，啟動內附的 MySQL、匯入、執行幾個查詢後關閉並刪除資料目錄。
/// CI（Windows / Linux）與開發機用來確認 mysqld 能在該平台上跑起來。結果輸出到 stdout 與 logs/mysql-selftest.txt。
/// 有給查詢檔時，匯入題目後逐條執行並印出結果（老師可用來驗證解答在考試環境跑得出來）。
/// 結束代碼 0 = 全部通過。
/// </summary>
public static class MySqlSelfTest
{
    // phpMyAdmin 匯出格式的迷你題目（含 SET、條件註解、ENGINE、保留字表名）
    private const string SampleDump = """
        -- phpMyAdmin SQL Dump
        -- 資料庫： `selftest_db`
        SET SQL_MODE = "NO_AUTO_VALUE_ON_ZERO";
        SET time_zone = "+00:00";
        /*!40101 SET NAMES utf8mb4 */;
        CREATE TABLE `order` (
          `Order_ID` int(4) DEFAULT NULL,
          `Order_Date` varchar(10) DEFAULT NULL,
          `Price` varchar(7) DEFAULT NULL,
          `Note` varchar(20) DEFAULT NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8;
        INSERT INTO `order` VALUES (1001, '2006/10/21', '175.00 ', '中文測試'), (1002, '2006/11/5', '650.00 ', NULL);
        """;

    public static async Task<int> RunAsync(string? sqlPath, string? queriesPath = null)
    {
        var lines = new List<string>();
        void Log(string s) { Console.WriteLine(s); lines.Add(s); }
        var failed = 0;

        MySqlService? service = null;
        string? tempSql = null;
        try
        {
            service = MySqlService.Create();
            if (service == null)
            {
                Log("FAIL 找不到 mysqld（程式資料夾的 mysql/ 或 BYOD_MYSQL_DIR）");
                return 2;
            }
            Log("mysqld: " + MySqlService.FindBaseDir());
            service.StateChanged += (s, m) => Log($"  [{s}] {m}");

            var t0 = DateTime.UtcNow;
            await service.StartAsync();
            Log($"OK 啟動 {(DateTime.UtcNow - t0).TotalSeconds:0.0} 秒");

            if (sqlPath == null)
            {
                tempSql = Path.Combine(Path.GetTempPath(), "byod_exam_selftest_" + Guid.NewGuid().ToString("N") + ".sql");
                await File.WriteAllTextAsync(tempSql, SampleDump);
            }
            t0 = DateTime.UtcNow;
            await service.ImportAsync(sqlPath ?? tempSql!, "selftest");
            Log($"OK 匯入 {(DateTime.UtcNow - t0).TotalSeconds:0.0} 秒，資料庫 {service.Database}");

            var checks = sqlPath == null
                ? new (string Sql, Func<MySqlService.ResultItem, bool> Ok)[]
                {
                    ("SELECT VERSION();", r => r.Rows?[0][0]?.StartsWith("8.0") == true),
                    ("SHOW TABLES;", r => r.Total == 1),
                    ("SELECT * FROM ORDER_ ;", r => r.Error?.StartsWith("ERROR 1146") == true),           // 錯誤訊息格式
                    ("SELECT Note FROM `ORDER` WHERE Order_ID = 1001;", r => r.Rows?[0][0] == "中文測試"),   // 表名不分大小寫 + 中文
                    ("SELECT COUNT(*) FROM `order` WHERE Price < 1000;", r => r.Rows?[0][0] == "2"),        // 文字欄位與數字比較（MySQL 行為）
                    ("SELECT 5/2, YEAR(STR_TO_DATE(Order_Date, '%Y/%m/%d')) FROM `order` LIMIT 1;", r => r.Rows?[0][0] == "2.5000" && r.Rows[0][1] == "2006"),
                    ("UPDATE `order` SET Price = Price + 100;", r => r.Info?.StartsWith("Query OK, 2 rows affected") == true),
                    ("DESC `order`;", r => r.Total == 4),
                    ("SELECT LOAD_FILE('/etc/hosts') AS f;", r => r.Error != null || r.Rows?[0][0] == null),     // 不能讀本機檔案
                    ("SELECT 1 INTO OUTFILE '/tmp/byod_should_not_exist.txt';", r => r.Error != null),
                }
                : new (string, Func<MySqlService.ResultItem, bool>)[]
                {
                    ("SHOW TABLES;", r => r.Total > 0),
                };

            if (queriesPath != null)
            {
                // 每個 -- # 標題 之間是一題，依序在同一個連線執行（第二部分會修改資料）
                var script = await File.ReadAllTextAsync(queriesPath);
                foreach (var part in System.Text.RegularExpressions.Regex.Split(script, @"(?m)^--\s*#\s*"))
                {
                    if (string.IsNullOrWhiteSpace(part)) continue;
                    var nl = part.IndexOf('\n');
                    var title = nl < 0 ? part.Trim() : part[..nl].Trim();
                    var body = nl < 0 ? string.Empty : part[(nl + 1)..];
                    var res = await service.ExecuteAsync(body);
                    Log($"=== {title}");
                    foreach (var item in res.Items.SelectMany(i => i.Children ?? new List<MySqlService.ResultItem> { i }))
                    {
                        if (item.Error != null) { failed++; Log("  ✗ " + item.Error); continue; }
                        if (item.Columns != null)
                        {
                            Log("  " + string.Join(" | ", item.Columns));
                            foreach (var row in item.Rows!.Take(20)) Log("  " + string.Join(" | ", row.Select(v => v ?? "NULL")));
                        }
                        if (item.Info != null) Log("  ✓ " + item.Info);
                    }
                }
            }

            foreach (var (sql, ok) in checks)
            {
                var res = await service.ExecuteAsync(sql);
                var item = res.Items.FirstOrDefault() ?? new MySqlService.ResultItem { Error = "沒有結果" };
                var pass = ok(item);
                if (!pass) failed++;
                var detail = item.Error ?? item.Info ?? string.Empty;
                var preview = item.Rows == null ? "" : " " + string.Join(" | ", item.Rows.Take(3).Select(r => string.Join(",", r.Select(v => v ?? "NULL"))));
                Log($"{(pass ? "OK  " : "FAIL")} {sql} → {detail}{preview}");
            }

            // Tab 自動補字用的資料表與欄位
            var schema = await service.GetSchemaAsync();
            var schemaOk = schema.Count > 0 && (sqlPath != null || (schema.TryGetValue("order", out var cols) && cols.Count == 4));
            if (!schemaOk) failed++;
            Log($"{(schemaOk ? "OK  " : "FAIL")} 資料表清單：" + string.Join(", ", schema.Select(t => $"{t.Key}({t.Value.Count})")));

            // 重新匯入：資料還原
            await service.ImportAsync(sqlPath ?? tempSql!, "selftest");
            var again = await service.ExecuteAsync("SHOW TABLES;");
            var reOk = again.Items.FirstOrDefault()?.Total > 0;
            if (!reOk) failed++;
            Log($"{(reOk ? "OK  " : "FAIL")} 重新匯入");
        }
        catch (Exception ex)
        {
            failed++;
            Log("FAIL 例外：" + ex);
        }
        finally
        {
            var root = service == null ? null : MySqlService.FindBaseDir();
            service?.Dispose();
            if (tempSql != null) try { File.Delete(tempSql); } catch { }
            var leftovers = Directory.GetDirectories(Path.GetTempPath(), "byod_mysql_*").Length;
            Log($"清除後殘留的 byod_mysql_* 資料夾：{leftovers}");
            Log(failed == 0 ? "PASS" : $"FAILED（{failed} 項）");
            try
            {
                var logDir = Path.Combine(AppContext.BaseDirectory, "logs");
                Directory.CreateDirectory(logDir);
                await File.WriteAllLinesAsync(Path.Combine(logDir, "mysql-selftest.txt"), lines);
            }
            catch { }
        }
        return failed == 0 ? 0 : 1;
    }
}
