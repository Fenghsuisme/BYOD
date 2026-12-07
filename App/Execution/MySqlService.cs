using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ByodKioskBrowser.Services;
using MySqlConnector;

namespace ByodKioskBrowser.Execution;

/// <summary>
/// 資料庫模式的 MySQL 8.0：考試時在背景啟動一個免安裝的 mysqld 子行程。
/// <list type="bullet">
/// <item>只聽 127.0.0.1 的隨機埠，不裝服務、不改系統設定、不需系統管理員權限</item>
/// <item>資料目錄在 TEMP（byod_mysql_*），程式結束即關閉並刪除（零殘留）</item>
/// <item>學生帳號沒有 FILE / SHUTDOWN 權限，secure-file-priv 指向暫存目錄：無法讀寫本機檔案</item>
/// <item>lower_case_table_names=1：Windows / Linux 一致，表名不分大小寫（與教室 Windows 上的 MySQL 相同）</item>
/// </list>
/// mysqld 位置：程式資料夾的 mysql/（CI 打包），或環境變數 BYOD_MYSQL_DIR（開發用）。
/// </summary>
public sealed class MySqlService : IDisposable
{
    public enum ServiceState { Stopped, Starting, Importing, Ready, Failed }

    private const int MaxRows = 1000;          // 每個結果最多回傳的列數（畫面顯示用）
    private const int CommandTimeoutSeconds = 60;
    private static readonly string[] SystemSchemas = { "mysql", "information_schema", "performance_schema", "sys" };

    /// <summary>目前執行中的實例（供 Program.HardExit 強制結束時關閉 mysqld 並刪除資料目錄）。</summary>
    public static MySqlService? Current { get; private set; }

    private readonly string _baseDir;
    private readonly string _root;
    private readonly string _adminPassword = RandomToken();
    private readonly string _studentPassword = RandomToken();
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly SqlScriptSplitter _splitter = new();
    private Process? _process;
    private int _port;
    private MySqlConnection? _session;
    private string? _defaultDatabase;
    private bool _initialized;

    public ServiceState State { get; private set; } = ServiceState.Stopped;
    public string StatusMessage { get; private set; } = string.Empty;
    public string? Database => _defaultDatabase;
    public string Delimiter => _splitter.Delimiter;

    /// <summary>狀態變更（可能在背景執行緒觸發）。</summary>
    public event Action<ServiceState, string>? StateChanged;

    private MySqlService(string baseDir)
    {
        _baseDir = baseDir;
        _root = Path.Combine(Path.GetTempPath(), "byod_mysql_" + Guid.NewGuid().ToString("N"));
    }

    /// <summary>找到可用的 mysqld 才建立實例；找不到回傳 null。</summary>
    public static MySqlService? Create()
    {
        var baseDir = FindBaseDir();
        if (baseDir == null) return null;
        var service = new MySqlService(baseDir);
        Current = service;
        return service;
    }

    public static string? FindBaseDir()
    {
        foreach (var dir in new[] { Environment.GetEnvironmentVariable("BYOD_MYSQL_DIR"), Path.Combine(AppContext.BaseDirectory, "mysql") })
        {
            if (!string.IsNullOrWhiteSpace(dir) && File.Exists(MysqldPath(dir))) return Path.GetFullPath(dir);
        }
        return null;
    }

    private static string MysqldPath(string baseDir) =>
        Path.Combine(baseDir, "bin", OperatingSystem.IsWindows() ? "mysqld.exe" : "mysqld");

    private string DataDir => Path.Combine(_root, "data");
    private string ErrorLog => Path.Combine(_root, "mysqld.log");

    // ───────────────────────────── 啟動 ─────────────────────────────

    /// <summary>初始化資料目錄（第一次）並啟動 mysqld，等到可連線為止。</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        SetState(ServiceState.Starting, "MySQL 啟動中…");
        try
        {
            Directory.CreateDirectory(Path.Combine(_root, "tmp"));
            Directory.CreateDirectory(Path.Combine(_root, "files"));

            if (!_initialized)
            {
                var sw = Stopwatch.StartNew();
                var code = await RunToExitAsync(new[]
                {
                    "--no-defaults", "--initialize-insecure",
                    "--basedir=" + _baseDir, "--datadir=" + DataDir, "--tmpdir=" + Path.Combine(_root, "tmp"),
                    "--lower-case-table-names=1", "--innodb-redo-log-capacity=33554432",
                    "--log-error=" + Path.Combine(_root, "init.log")
                }, TimeSpan.FromMinutes(3), cancellationToken);
                if (code != 0)
                    throw new InvalidOperationException($"MySQL 初始化失敗（結束代碼 {code}）：{LogTail(Path.Combine(_root, "init.log"))}");
                _initialized = true;
                Console.WriteLine($"[BYOD-mysql] 資料目錄初始化完成（{sw.Elapsed.TotalSeconds:0.0} 秒）");
            }

            await StartServerAsync(cancellationToken);
            SetState(ServiceState.Starting, "MySQL 已啟動，等待題目資料…");
        }
        catch (Exception ex)
        {
            SetState(ServiceState.Failed, "MySQL 啟動失敗：" + ex.Message);
            throw;
        }
    }

    private async Task StartServerAsync(CancellationToken cancellationToken)
    {
        _port = FreePort();
        var initFile = Path.Combine(_root, "init.sql");
        // init-file 每次啟動都以最高權限執行：建立程式用的管理帳號與學生帳號（密碼每場隨機）
        await File.WriteAllTextAsync(initFile, $"""
            CREATE USER IF NOT EXISTS 'byod_admin'@'127.0.0.1' IDENTIFIED BY '{_adminPassword}';
            GRANT ALL PRIVILEGES ON *.* TO 'byod_admin'@'127.0.0.1' WITH GRANT OPTION;
            CREATE USER IF NOT EXISTS 'student'@'127.0.0.1' IDENTIFIED BY '{_studentPassword}';
            GRANT ALL PRIVILEGES ON *.* TO 'student'@'127.0.0.1';
            REVOKE FILE, SHUTDOWN, PROCESS, CREATE USER, RELOAD, SUPER ON *.* FROM 'student'@'127.0.0.1';
            """, cancellationToken);

        var args = new List<string>
        {
            "--no-defaults",
            "--basedir=" + _baseDir, "--datadir=" + DataDir, "--tmpdir=" + Path.Combine(_root, "tmp"),
            "--port=" + _port, "--bind-address=127.0.0.1", "--skip-name-resolve", "--mysqlx=OFF",
            "--skip-log-bin", "--performance-schema=OFF", "--max-connections=20",
            "--innodb-buffer-pool-size=67108864", "--innodb-redo-log-capacity=33554432",
            "--lower-case-table-names=1", "--character-set-server=utf8mb4",
            "--local-infile=OFF", "--secure-file-priv=" + Path.Combine(_root, "files"),
            "--init-file=" + initFile,
            "--log-error=" + ErrorLog, "--pid-file=" + Path.Combine(_root, "mysqld.pid")
        };
        if (!OperatingSystem.IsWindows())
        {
            // 不用預設的 /tmp/mysql.sock，避免與機器上既有的 MySQL 衝突；Unix socket 路徑上限約 104 字元
            var socket = Path.Combine(_root, "mysql.sock");
            if (socket.Length > 100) socket = Path.Combine("/tmp", "byod_mysql_" + Path.GetFileName(_root)[^8..] + ".sock");
            args.Add("--socket=" + socket);
        }

        _process = Launch(args);
        Console.WriteLine($"[BYOD-mysql] mysqld 已啟動（pid {_process.Id}，127.0.0.1:{_port}）");

        // 等到能以管理帳號連線（最多 90 秒）；mysqld 先結束代表啟動失敗
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_process.HasExited)
                throw new InvalidOperationException($"mysqld 啟動後立即結束（代碼 {_process.ExitCode}）：{LogTail(ErrorLog)}");
            try
            {
                await using var conn = new MySqlConnection(ConnectionString("byod_admin", _adminPassword, null, connectTimeout: 2));
                await conn.OpenAsync(cancellationToken);
                return;
            }
            catch (MySqlException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(300, cancellationToken);
            }
        }
    }

    public bool IsServerRunning => _process is { HasExited: false };

    // ───────────────────────────── 匯入 ─────────────────────────────

    /// <summary>
    /// 匯入題目 .sql：先刪除所有使用者資料庫，再執行腳本。腳本沒有 CREATE DATABASE 時（phpMyAdmin 匯出常見），
    /// 依註解「-- 資料庫： `xxx`」或檔名建立資料庫。完成後開啟學生連線並預設使用該資料庫。
    /// </summary>
    public async Task ImportAsync(string sqlPath, string? fallbackName, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (!IsServerRunning)
            {
                // 學生把伺服器弄掛（或剛被關閉）→ 重新啟動
                StopProcess();
                await StartAsync(cancellationToken);
            }
            SetState(ServiceState.Importing, "正在匯入題目資料…");
            await CloseSessionAsync();

            var script = await File.ReadAllTextAsync(sqlPath, Encoding.UTF8, cancellationToken);
            await using var admin = new MySqlConnection(ConnectionString("byod_admin", _adminPassword, null));
            await admin.OpenAsync(cancellationToken);

            foreach (var db in await UserDatabasesAsync(admin))
                await ExecAsync(admin, $"DROP DATABASE `{db.Replace("`", "``")}`");

            string? created = null;
            if (!Regex.IsMatch(script, @"(?im)^\s*CREATE\s+(DATABASE|SCHEMA)\b"))
            {
                created = GuessDatabaseName(script) ?? SafeName(fallbackName) ?? "exam";
                await ExecAsync(admin, $"CREATE DATABASE `{created}` DEFAULT CHARACTER SET utf8mb4");
                await ExecAsync(admin, $"USE `{created}`");
            }

            var errors = new List<string>();
            var splitter = new SqlScriptSplitter();
            var count = 0;
            foreach (var statement in splitter.Split(script))
            {
                count++;
                try
                {
                    await ExecAsync(admin, statement);
                }
                catch (MySqlException ex)
                {
                    errors.Add($"ERROR {ex.Number} ({ex.SqlState}): {ex.Message}");
                }
            }

            var databases = await UserDatabasesAsync(admin);
            _defaultDatabase = created != null && databases.Contains(created, StringComparer.OrdinalIgnoreCase)
                ? created
                : databases.FirstOrDefault();
            var tables = _defaultDatabase == null ? 0 : Convert.ToInt32(await ScalarAsync(admin,
                "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = @db", ("@db", _defaultDatabase)));

            _splitter.Split("DELIMITER ;\n");   // 重新匯入時把學生改過的分隔符號還原
            await OpenSessionAsync(cancellationToken);

            var msg = _defaultDatabase == null
                ? "題目資料已匯入，但沒有建立任何資料庫"
                : $"資料庫 {_defaultDatabase} 已就緒（{tables} 個資料表）";
            if (errors.Count > 0)
                msg += $"；匯入時有 {errors.Count} 個錯誤：{errors[0]}";
            Console.WriteLine($"[BYOD-mysql] 匯入完成：{count} 個敘述，{errors.Count} 個錯誤。{msg}");
            SetState(ServiceState.Ready, msg);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetState(ServiceState.Failed, "匯入失敗：" + ex.Message);
            throw;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>phpMyAdmin 匯出檔的「-- 資料庫： `practice_sql`」/「-- Database: `x`」。</summary>
    private static string? GuessDatabaseName(string script)
    {
        var m = Regex.Match(script, @"(?m)^--\s*(?:資料庫|数据库|Database)\s*[:：]\s*`([^`]+)`");
        return m.Success ? SafeName(m.Groups[1].Value) : null;
    }

    private static string? SafeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var clean = Regex.Replace(name.Trim(), @"[^\w$]", "_");
        return clean.Length is > 0 and <= 64 ? clean : null;
    }

    // ───────────────────────────── 執行 ─────────────────────────────

    /// <summary>學生在執行區輸入的內容：依分隔符號切成敘述逐一執行，結果格式比照 mysql 命令列。</summary>
    public async Task<ExecuteResult> ExecuteAsync(string input)
    {
        var result = new ExecuteResult();
        await _lock.WaitAsync();
        try
        {
            if (State != ServiceState.Ready)
            {
                result.Items.Add(new ResultItem { Error = "資料庫尚未就緒：" + StatusMessage });
                return result;
            }

            foreach (var statement in _splitter.Split(input))
            {
                result.Items.Add(await RunStatementAsync(statement));
            }
        }
        finally
        {
            result.Delimiter = _splitter.Delimiter;
            result.Database = _defaultDatabase;
            _lock.Release();
        }
        return result;
    }

    /// <summary>
    /// 目前資料庫的資料表與欄位（給執行區 Tab 自動補字用）：{ 資料表: [欄位…] }。
    /// 取不到（未就緒、查詢失敗）時回傳空的清單，不影響作答。
    /// </summary>
    public async Task<Dictionary<string, List<string>>> GetSchemaAsync()
    {
        var schema = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!await _lock.WaitAsync(TimeSpan.FromSeconds(5))) return schema;
        try
        {
            if (State != ServiceState.Ready) return schema;
            if (_session == null || _session.State != System.Data.ConnectionState.Open)
                await OpenSessionAsync(CancellationToken.None);
            await using var cmd = new MySqlCommand(
                "SELECT TABLE_NAME, COLUMN_NAME FROM information_schema.COLUMNS " +
                "WHERE TABLE_SCHEMA = DATABASE() ORDER BY TABLE_NAME, ORDINAL_POSITION", _session) { CommandTimeout = 5 };
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var table = reader.GetString(0);
                if (!schema.TryGetValue(table, out var columns)) schema[table] = columns = new List<string>();
                columns.Add(reader.GetString(1));
            }
        }
        catch (Exception ex) when (ex is MySqlException or InvalidOperationException or TimeoutException)
        {
            Console.WriteLine("[BYOD-mysql] 讀取資料表清單失敗：" + ex.Message);
        }
        finally
        {
            _lock.Release();
        }
        return schema;
    }

    private static readonly Regex SourceCommand =new(@"^\s*(source|\\\.)\s", RegexOptions.IgnoreCase);
    private static readonly Regex ExitCommand = new(@"^\s*(exit|quit|\\q)\s*$", RegexOptions.IgnoreCase);
    private static readonly Regex UseCommand = new(@"^\s*use\s+`?([^`\s;]+)`?\s*$", RegexOptions.IgnoreCase);

    private async Task<ResultItem> RunStatementAsync(string sql)
    {
        if (SourceCommand.IsMatch(sql + " "))
            return new ResultItem { Error = "考試環境不支援 SOURCE：題目資料已自動匯入，可直接查詢。" };
        if (ExitCommand.IsMatch(sql))
            return new ResultItem { Info = "考試中不能離開 MySQL；作答完畢請按右上角「結束並退出」。" };

        var sw = Stopwatch.StartNew();
        var warnings = 0;
        void OnInfo(object? sender, MySqlInfoMessageEventArgs e) => warnings += e.Errors.Count;
        try
        {
            if (_session == null || _session.State != System.Data.ConnectionState.Open)
                await OpenSessionAsync(CancellationToken.None);

            _session!.InfoMessage += OnInfo;
            var tables = new List<ResultItem>();
            int affected;
            await using (var cmd = new MySqlCommand(sql, _session) { CommandTimeout = CommandTimeoutSeconds })
            await using (var reader = await cmd.ExecuteReaderAsync())
            {
                do
                {
                    if (reader.FieldCount == 0) continue;
                    var item = new ResultItem { Columns = new List<string>(), Rows = new List<List<string?>>(), Total = 0 };
                    for (var i = 0; i < reader.FieldCount; i++) item.Columns.Add(reader.GetName(i));
                    var types = Enumerable.Range(0, reader.FieldCount).Select(reader.GetDataTypeName).ToArray();
                    while (await reader.ReadAsync())
                    {
                        item.Total++;
                        if (item.Rows.Count >= MaxRows) continue;
                        var row = new List<string?>(reader.FieldCount);
                        for (var i = 0; i < reader.FieldCount; i++) row.Add(FormatValue(reader, i, types[i]));
                        item.Rows.Add(row);
                    }
                    tables.Add(item);
                } while (await reader.NextResultAsync());
                affected = reader.RecordsAffected;
            }
            var elapsed = $"({sw.Elapsed.TotalSeconds:0.00} sec)";
            var warn = warnings > 0 ? $", {warnings} warning{(warnings == 1 ? "" : "s")}" : string.Empty;

            if (UseCommand.Match(sql) is { Success: true } use)
            {
                _defaultDatabase = await CurrentDatabaseAsync() ?? use.Groups[1].Value;
                return new ResultItem { Info = "Database changed" };
            }
            if (tables.Count == 0)
            {
                var n = Math.Max(affected, 0);
                return new ResultItem { Info = $"Query OK, {n} row{(n == 1 ? "" : "s")} affected{warn} {elapsed}" };
            }
            // 預存程序可能回傳多個結果：合併成一個項目清單，第一個表格以外的表格接在後面
            foreach (var t in tables)
            {
                t.Info = t.Total == 0
                    ? $"Empty set{warn} {elapsed}"
                    : $"{t.Total} row{(t.Total == 1 ? "" : "s")} in set{warn} {elapsed}";
            }
            if (tables.Count == 1) return tables[0];
            return new ResultItem { Children = tables };
        }
        catch (MySqlException ex)
        {
            if (ex.ErrorCode == MySqlErrorCode.CommandTimeoutExpired)
                return new ResultItem { Error = $"查詢超過 {CommandTimeoutSeconds} 秒，已中止。" };
            if (_session?.State != System.Data.ConnectionState.Open)
                await CloseSessionAsync();   // 連線已斷：下次執行重新連線
            var code = ex.Number != 0 ? $"ERROR {ex.Number} ({ex.SqlState}): " : "ERROR: ";
            return new ResultItem { Error = code + ex.Message };
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or SocketException)
        {
            await CloseSessionAsync();
            return new ResultItem
            {
                Error = IsServerRunning
                    ? "與 MySQL 的連線中斷：" + ex.Message
                    : "MySQL 已停止，請按「⟳ 重新匯入」重新啟動。"
            };
        }
        finally
        {
            if (_session != null) _session.InfoMessage -= OnInfo;
        }
    }

    /// <summary>中止學生正在執行的查詢（KILL QUERY）。</summary>
    public async Task CancelAsync()
    {
        var thread = _session?.ServerThread;
        if (thread is null or 0 || !IsServerRunning) return;
        try
        {
            await using var admin = new MySqlConnection(ConnectionString("byod_admin", _adminPassword, null));
            await admin.OpenAsync();
            await ExecAsync(admin, $"KILL QUERY {thread}");
        }
        catch (Exception ex)
        {
            Console.WriteLine("[BYOD-mysql] 中止查詢失敗：" + ex.Message);
        }
    }

    // ───────────────────────────── 輸出格式 ─────────────────────────────

    /// <summary>值轉成與 mysql 命令列相同的文字；NULL 回傳 null。</summary>
    private static string? FormatValue(MySqlDataReader reader, int i, string type)
    {
        object value;
        try
        {
            if (reader.IsDBNull(i)) return null;
            value = reader.GetValue(i);
        }
        catch (Exception)
        {
            try { return reader.GetString(i); } catch { return "?"; }
        }

        var t = type.ToUpperInvariant();
        return value switch
        {
            string s => s,
            byte[] b => "0x" + Convert.ToHexString(b),
            DateTime d when t == "DATE" => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTime d => d.ToString(d.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.ffffff",
                CultureInfo.InvariantCulture),
            MySqlDateTime m when t == "DATE" => $"{m.Year:0000}-{m.Month:00}-{m.Day:00}",
            MySqlDateTime m => $"{m.Year:0000}-{m.Month:00}-{m.Day:00} {m.Hour:00}:{m.Minute:00}:{m.Second:00}",
            TimeSpan ts => (ts < TimeSpan.Zero ? "-" : "") +
                           $"{(int)Math.Abs(ts.TotalHours):00}:{Math.Abs(ts.Minutes):00}:{Math.Abs(ts.Seconds):00}",
            double dbl => dbl.ToString("R", CultureInfo.InvariantCulture),
            float f => f.ToString("R", CultureInfo.InvariantCulture),
            bool bo => bo ? "1" : "0",
            IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };
    }

    // ───────────────────────────── 連線 ─────────────────────────────

    private string ConnectionString(string user, string password, string? database, int connectTimeout = 5) =>
        new MySqlConnectionStringBuilder
        {
            Server = "127.0.0.1",
            Port = (uint)_port,
            UserID = user,
            Password = password,
            Database = database ?? string.Empty,
            SslMode = MySqlSslMode.None,
            AllowPublicKeyRetrieval = true,     // 本機、無 TLS 時 caching_sha2_password 需要
            Pooling = false,
            ConnectionTimeout = (uint)connectTimeout,
            DefaultCommandTimeout = CommandTimeoutSeconds,
            AllowUserVariables = true,
            AllowLoadLocalInfile = false,
            TreatTinyAsBoolean = false,         // TINYINT(1) 顯示 0 / 1（與 mysql 命令列相同）
            GuidFormat = MySqlGuidFormat.None,  // CHAR(36) 當一般字串
            AllowZeroDateTime = true,
            CharacterSet = "utf8mb4"
        }.ConnectionString;

    private async Task OpenSessionAsync(CancellationToken cancellationToken)
    {
        await CloseSessionAsync();
        _session = new MySqlConnection(ConnectionString("student", _studentPassword, _defaultDatabase));
        await _session.OpenAsync(cancellationToken);
    }

    private async Task CloseSessionAsync()
    {
        if (_session == null) return;
        try { await _session.DisposeAsync(); } catch { }
        _session = null;
    }

    private async Task<string?> CurrentDatabaseAsync()
    {
        try { return await ScalarAsync(_session!, "SELECT DATABASE()") as string; } catch { return null; }
    }

    private static async Task ExecAsync(MySqlConnection conn, string sql)
    {
        await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(MySqlConnection conn, string sql, params (string Name, object Value)[] parameters)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        var v = await cmd.ExecuteScalarAsync();
        return v is DBNull ? null : v;
    }

    private static async Task<List<string>> UserDatabasesAsync(MySqlConnection conn)
    {
        var list = new List<string>();
        await using var cmd = new MySqlCommand("SELECT schema_name FROM information_schema.schemata ORDER BY schema_name", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var name = reader.GetString(0);
            if (!SystemSchemas.Contains(name, StringComparer.OrdinalIgnoreCase)) list.Add(name);
        }
        return list;
    }

    // ───────────────────────────── 行程 ─────────────────────────────

    private Process Launch(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(MysqldPath(_baseDir))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _root
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // mysqld 拒絕以 root 執行（CI 容器才會發生；考試機是一般使用者）
        if (!OperatingSystem.IsWindows() && Environment.UserName == "root") psi.ArgumentList.Add("--user=root");
        ConfigureLinuxLibraries(psi);

        var p = Process.Start(psi) ?? throw new InvalidOperationException("無法啟動 mysqld");
        // 一定要讀掉輸出，否則緩衝區滿了 mysqld 會卡住
        p.OutputDataReceived += (_, _) => { };
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) Console.WriteLine("[mysqld] " + e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return p;
    }

    private async Task<int> RunToExitAsync(IEnumerable<string> args, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var p = Launch(args);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("MySQL 初始化逾時");
        }
        return p.ExitCode;
    }

    /// <summary>
    /// Linux：mysqld 需要 libaio.so.1。Ubuntu 24.04 起套件改名為 libaio1t64、檔名變成 libaio.so.1t64，
    /// 這時在本場暫存目錄放一個同名連結並以 LD_LIBRARY_PATH 指過去（不改動系統）。
    /// </summary>
    private void ConfigureLinuxLibraries(ProcessStartInfo psi)
    {
        if (!OperatingSystem.IsLinux()) return;
        var paths = new List<string>();
        string[] libDirs = { "/usr/lib/x86_64-linux-gnu", "/lib/x86_64-linux-gnu", "/usr/lib64", "/usr/lib" };
        if (!libDirs.Any(d => File.Exists(Path.Combine(d, "libaio.so.1"))))
        {
            var t64 = libDirs.Select(d => Path.Combine(d, "libaio.so.1t64")).FirstOrDefault(File.Exists);
            if (t64 != null)
            {
                var shim = Path.Combine(_root, "lib");
                Directory.CreateDirectory(shim);
                var link = Path.Combine(shim, "libaio.so.1");
                if (!File.Exists(link)) File.CreateSymbolicLink(link, t64);
                paths.Add(shim);
            }
        }
        var priv = Path.Combine(_baseDir, "lib", "private");
        if (Directory.Exists(priv)) paths.Add(priv);
        var existing = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");
        if (!string.IsNullOrEmpty(existing)) paths.Add(existing);
        if (paths.Count > 0) psi.Environment["LD_LIBRARY_PATH"] = string.Join(':', paths);
    }

    private void StopProcess()
    {
        var p = _process;
        _process = null;
        if (p == null) return;
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
            }
        }
        catch { }
        finally
        {
            p.Dispose();
        }
    }

    /// <summary>關閉 mysqld 並刪除資料目錄（結束考試 / 強制結束時呼叫）。</summary>
    public void Dispose()
    {
        try { _session?.Dispose(); } catch { }
        _session = null;
        StopProcess();
        // Windows 上剛結束的行程可能還鎖著檔案：重試幾次
        for (var i = 0; i < 10 && Directory.Exists(_root); i++)
        {
            try { Directory.Delete(_root, recursive: true); }
            catch { Thread.Sleep(200); }
        }
        if (ReferenceEquals(Current, this)) Current = null;
    }

    // ───────────────────────────── 其他 ─────────────────────────────

    private void SetState(ServiceState state, string message)
    {
        State = state;
        StatusMessage = message;
        StateChanged?.Invoke(state, message);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string RandomToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static string LogTail(string path)
    {
        try
        {
            var lines = File.ReadAllLines(path).Where(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase)).ToList();
            if (lines.Count == 0) lines = File.ReadAllLines(path).ToList();
            return string.Join(" | ", lines.TakeLast(3));
        }
        catch
        {
            return "（沒有日誌）";
        }
    }

    // ───────────────────────────── 結果 ─────────────────────────────

    public sealed class ExecuteResult
    {
        public List<ResultItem> Items { get; } = new();
        public string Delimiter { get; set; } = ";";
        public string? Database { get; set; }

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
    }

    /// <summary>一個敘述的結果：表格（Columns/Rows）、訊息（Info）、錯誤（Error），或多個表格（Children）。</summary>
    public sealed class ResultItem
    {
        public List<string>? Columns { get; set; }
        public List<List<string?>>? Rows { get; set; }
        public int? Total { get; set; }
        public string? Info { get; set; }
        public string? Error { get; set; }
        public List<ResultItem>? Children { get; set; }

        [JsonIgnore]
        public string Summary => Error ?? Info ?? string.Join("; ", Children?.Select(c => c.Info) ?? Array.Empty<string>());
    }
}
