using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Backup;

/// A database server this PC backs up, and which of its databases. The password is DPAPI-protected; an empty User on SQL
/// Server means Windows sign-in. ServerFolder and PcFolder are only for SQL Server on another computer: it writes its
/// .bak into ServerFolder, a folder this PC reaches as PcFolder (the same share, usually).
public sealed class DbLink
{
    public string Kind { get; set; } = Databases.MySql;
    public string Server { get; set; } = "";
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public List<string> Names { get; set; } = new();
    public string ServerFolder { get; set; } = "";
    public string PcFolder { get; set; } = "";

    [JsonIgnore] public string Folder => Databases.FolderFor(Kind, Server);
}

/// Databases are backed up as files, the way Net Labs is: before each run every chosen database is dumped into a folder of
/// Backup Labs' own, which is the job's source, so schedules, formats, keeping and restoring all stay the engine's.
///   MySQL and MariaDB: mysqldump, one .sql a database (CREATE DATABASE included), through the tools MySQL, MariaDB or
///   MySQL Workbench install. SQL Server: BACKUP DATABASE … WITH COPY_ONLY, one .bak a database, so the server's own chain
///   of backups is left as it is. PostgreSQL: pg_dump, one .sql a database (CREATE DATABASE included), through the tools
///   PostgreSQL or pgAdmin install.
/// A job that writes an archive skips the folder for MySQL and PostgreSQL: their dumps go into the archive as they are read
/// (Streamed), so a database larger than this PC's free space can still be backed up. There a dump is name.sql.zst,
/// compressed with zstd (Engine.Dump); a restore writes it back as the .sql.
/// A restore to the original places writes the files back, and then, after asking, puts the databases back on the server.
static class Databases
{
    public const string MySql = "mysql", SqlServer = "mssql", Postgres = "pgsql";
    public const string Marker = "backuplabs-database.json"; // in each folder: which server, which databases (no password)
    public static readonly string Root = Path.Combine(Store.DataDir, "Databases");
    static readonly string[] MySqlSystem = { "information_schema", "performance_schema", "mysql", "sys" };

    public static string Name(string kind) => kind switch { SqlServer => "SQL Server", Postgres => "PostgreSQL", _ => "MySQL" };

    public static string FolderFor(string kind, string server) =>
        Path.Combine(Root, kind + "_" + string.Concat(server.Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c)));

    /// The file a database is dumped to: its name, with what Windows refuses in a file name replaced.
    public static string FileFor(string kind, string name) =>
        string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + (kind == SqlServer ? ".bak" : ".sql");

    /// A source that is one of these folders: written before the run, not watched for changes.
    public static bool Is(string source) => Inside(source, Root);

    /// "MySQL at db.local (shop, blog)" for a source list row; Net Labs' folders and other paths as NetLabs.Label gives them.
    public static string Label(string source)
    {
        if (Homeport.Is(source)) return Homeport.Label(source);
        if (!Is(source)) return NetLabs.Label(source);
        var m = ReadMarker(source);
        return m == null ? source : $"{Name(m.Kind)} at {m.Server} ({string.Join(", ", m.Names)})";
    }

    public static DbLink? ReadMarker(string folder)
    {
        try { return JsonSerializer.Deserialize<DbLink>(File.ReadAllText(Path.Combine(folder, Marker))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// The folder and the file saying what it holds: written when the server is added, so the job has its source at once.
    public static void WriteMarker(DbLink link)
    {
        Directory.CreateDirectory(link.Folder);
        var text = JsonSerializer.Serialize(new DbLink { Kind = link.Kind, Server = link.Server, User = link.User, Names = link.Names,
            ServerFolder = link.ServerFolder, PcFolder = link.PcFolder }, new JsonSerializerOptions { WriteIndented = true });
        var file = Path.Combine(link.Folder, Marker);
        if (!File.Exists(file) || File.ReadAllText(file) != text) File.WriteAllText(file, text);
    }

    /// The server whose folder a source is, if it is one.
    public static DbLink? Link(IEnumerable<DbLink> links, string source) => links.FirstOrDefault(l => Same(l.Folder, source));

    /// A job that writes an archive gets MySQL's and PostgreSQL's dumps straight into it, compressed as the server sends them
    /// (Engine.Dump): nothing of them is written to this PC's drive. SQL Server writes its .bak itself, so it can't; and a job
    /// of folders keeps a file here to tell an unchanged database by.
    public static bool Streamed(DbLink link, bool archive) => archive && link.Kind != SqlServer;

    /// Dumps every database source of the job; throws with a sentence for the job's status when one can't be had.
    /// `kept`: the sources of the jobs of folders, whose dumps an archive job leaves where they are.
    public static async Task Refresh(IEnumerable<string> sources, List<DbLink> links, bool archive, IEnumerable<string> kept, Action<double, string> progress, CancellationToken ct)
    {
        foreach (var src in sources.Where(Is))
        {
            var link = Link(links, src)
                       ?? throw new InvalidOperationException($"{Label(src)} isn't connected on this PC: remove it from the job and add it again.");
            if (!Streamed(link, archive)) { await Export(link, progress, ct); continue; }
            WriteMarker(link);
            // A dump left here by an earlier run, or by a restore, only takes room now. Unless a job of folders backs up the
            // same server: it tells an unchanged database by that file, and would copy it whole again without it.
            if (kept.Any(k => Same(k, src))) continue;
            foreach (var f in Directory.EnumerateFiles(link.Folder, "*.sql*")) File.Delete(f);
        }
    }

    public static async Task Export(DbLink link, Action<double, string> progress, CancellationToken ct)
    {
        WriteMarker(link);
        // a database no longer chosen leaves the folder, so it leaves the next backups too
        var wanted = link.Names.Select(n => FileFor(link.Kind, n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(link.Folder, link.Kind == SqlServer ? "*.bak" : "*.sql"))
            if (!wanted.Contains(Path.GetFileName(f))) File.Delete(f);
        for (int i = 0; i < link.Names.Count; i++)
        {
            var name = link.Names[i];
            progress(0, $"Backing up the database {name} ({i + 1} of {link.Names.Count})");
            var file = Path.Combine(link.Folder, FileFor(link.Kind, name));
            if (link.Kind == SqlServer) await BackupSql(link, name, file, ct);
            else await Dump(link, name, file, ct);
        }
    }

    public static async Task<List<string>> List(DbLink link, CancellationToken ct = default)
    {
        if (link.Kind == Postgres)
            return (await Run(link, "psql.exe", new[] { "-d", "postgres", "-A", "-t", "-c",
                    "SELECT datname FROM pg_database WHERE NOT datistemplate AND datallowconn ORDER BY 1" }, ct))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (link.Kind == MySql)
            return (await Run(link, "mysql.exe", new[] { "--batch", "--skip-column-names", "-e", "SHOW DATABASES" }, ct))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(n => !MySqlSystem.Contains(n, StringComparer.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        return await Sql(link, async c =>
        {
            var names = new List<string>();
            using var cmd = new SqlCommand("SELECT name FROM sys.databases WHERE database_id > 4 ORDER BY name", c);
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) names.Add(r.GetString(0));
            return names;
        });
    }

    /// True when SQL Server runs on this PC, so it can write its .bak straight into Backup Labs' folder.
    public static Task<bool> IsLocal(DbLink link) => Sql(link, async c =>
    {
        using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('MachineName') AS nvarchar(256))", c);
        return string.Equals(await cmd.ExecuteScalarAsync() as string, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    });

    /// One database back on the server, replacing it there: the .sql run through mysql or psql, or RESTORE DATABASE … WITH REPLACE.
    public static async Task Restore(DbLink link, string folder, string name, CancellationToken ct)
    {
        var file = Path.Combine(folder, FileFor(link.Kind, name));
        if (link.Kind == SqlServer) { await RestoreSql(link, file, name, ct); return; }
        if (link.Kind == MySql) { await Run(link, "mysql.exe", Array.Empty<string>(), ct, file); return; }
        // the dump drops the database and makes it again, which PostgreSQL refuses while anyone is connected to it: they are let
        // go first. From template1 when it is postgres itself, which can't be dropped from inside.
        var from = name == "postgres" ? "template1" : "postgres";
        await Run(link, "psql.exe", new[] { "-d", from, "-v", "ON_ERROR_STOP=1", "-c",
            $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{name.Replace("'", "''")}' AND pid <> pg_backend_pid()" }, ct);
        await Run(link, "psql.exe", new[] { "-d", from, "-v", "ON_ERROR_STOP=1", "-f", file }, ct);
    }

    // ---- MySQL, MariaDB and PostgreSQL, through their own tools ----

    static string DumpTool(DbLink link) => link.Kind == Postgres ? "pg_dump.exe" : "mysqldump.exe";

    static List<string> DumpArgs(DbLink link, string name, string to)
    {
        if (link.Kind == Postgres) return new() { "--create", "--clean", "--if-exists", "--encoding=UTF8", $"--file={to}", "-d", name };
        var args = new List<string> { "--single-transaction", "--routines", "--events", "--triggers", "--hex-blob", "--skip-dump-date", $"--result-file={to}" };
        // MySQL 8's mysqldump asks a MariaDB or 5.7 server for column statistics it doesn't have; MariaDB's doesn't know the option
        if (!Tool("mysqldump.exe").Contains("MariaDB", StringComparison.OrdinalIgnoreCase)) args.Add("--column-statistics=0");
        args.AddRange(new[] { "--databases", name });
        return args;
    }

    static async Task Dump(DbLink link, string name, string file, CancellationToken ct)
    {
        var tmp = file + ".tmp";
        try { await Run(link, DumpTool(link), DumpArgs(link, name, tmp), ct); }
        catch { File.Delete(tmp); throw; }
        // only when it differs: an unchanged database stays an unchanged file, hard-linked from one backup to the next
        if (File.Exists(file) && SameDump(file, tmp)) File.Delete(tmp);
        else File.Move(tmp, file, true);
    }

    /// One database dumped straight into `to`. The tool is given a pipe where it would be given a file, so what it writes
    /// is the same, byte for byte (its standard output would have Windows' line ends put in), and none of it is on a drive.
    /// `wrote`: the bytes so far.
    public static async Task DumpTo(DbLink link, string name, Stream to, Action<long> wrote, CancellationToken ct)
    {
        var pipe = $"backuplabs-{Guid.NewGuid():N}";
        await using var from = new NamedPipeServerStream(pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 1 << 20, 0);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long total = 0;
        try
        {
            var opened = from.WaitForConnectionAsync(stop.Token);
            var tool = Run(link, DumpTool(link), DumpArgs(link, name, @"\\.\pipe\" + pipe), stop.Token);
            // a tool that can't sign in ends before it opens the pipe: what it said is the answer then
            if (await Task.WhenAny(opened, tool) == opened)
            {
                await opened;
                var buffer = new byte[1 << 20];
                for (int n; (n = await from.ReadAsync(buffer, stop.Token)) > 0; wrote(total += n)) to.Write(buffer, 0, n);
            }
            await tool;
        }
        finally { stop.Cancel(); } // after a failure here, the tool is stopped; so is the wait for a pipe it never opened
        if (total == 0) throw new InvalidOperationException($"{Name(link.Kind)} at {link.Server}: {name} came back empty.");
    }

    /// Runs one of the server's tools and returns what it wrote. The sign-in goes through a file in this user's temp folder
    /// (MySQL's option file, PostgreSQL's password file), deleted after, never on the command line where other programs could
    /// read it. `input`, a file: sent to it as what is typed.
    static async Task<string> Run(DbLink link, string exe, IEnumerable<string> args, CancellationToken ct, string? input = null)
    {
        var pg = link.Kind == Postgres;
        var (host, port) = HostPort(link.Server, pg ? 5432 : 3306);
        var password = link.Password == "" ? "" : Crypto.Unprotect(link.Password);
        var secret = Path.Combine(Path.GetTempPath(), $"backuplabs-{Guid.NewGuid():N}.{(pg ? "pgpass" : "cnf")}");
        File.WriteAllText(secret, pg ? PasswordFile(link.User, password) : OptionFile(host, port, link.User, password));
        try
        {
            var start = new ProcessStartInfo(Tool(exe))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                RedirectStandardInput = input != null,
            };
            if (pg)
            {
                start.Environment["PGPASSFILE"] = secret;
                start.Environment["PGCONNECT_TIMEOUT"] = "15";
                start.Environment["PGCLIENTENCODING"] = "UTF8";
                foreach (var a in new[] { "-h", host, "-p", port.ToString(), "-U", link.User, "-w" }) start.ArgumentList.Add(a); // -w: never ask
            }
            else
            {
                start.ArgumentList.Add($"--defaults-extra-file={secret}"); // must come first
                start.ArgumentList.Add("--default-character-set=utf8mb4");
            }
            foreach (var a in args) start.ArgumentList.Add(a);
            using var p = Process.Start(start)!;
            using var kill = ct.Register(() => { try { p.Kill(true); } catch (InvalidOperationException) { } });
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            if (input != null)
            {
                using (var from = File.OpenRead(input)) await from.CopyToAsync(p.StandardInput.BaseStream, ct);
                p.StandardInput.Close();
            }
            await p.WaitForExitAsync(ct);
            if (p.ExitCode != 0)
            {   // the error, without the warnings and notices printed around it: MySQL's tools end with it, PostgreSQL's start with it
                var lines = (await stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(l => !l.Contains("[Warning]") && !l.Contains("NOTICE:") && !l.Contains("WARNING:")).ToList();
                var said = (pg ? lines.FirstOrDefault(l => l.Contains("error:") || l.Contains("ERROR:") || l.Contains("FATAL:")) : null) ?? lines.LastOrDefault();
                said = said == null ? $"{exe} stopped with code {p.ExitCode}" : pg ? said.Replace($"{Path.GetFileNameWithoutExtension(exe)}: error: ", "") : said;
                throw new InvalidOperationException($"{Name(link.Kind)} at {link.Server}: {said}");
            }
            return await stdout;
        }
        finally { File.Delete(secret); }
    }

    /// PostgreSQL's password file, one line for any host, port and database: : and \ escaped as libpq reads them.
    public static string PasswordFile(string user, string password)
    {
        static string E(string v) => v.Replace("\\", "\\\\").Replace(":", "\\:");
        return $"*:*:*:{E(user)}:{E(password)}\n";
    }

    /// The [client] option file: values quoted, with \ and " escaped as MySQL reads them.
    public static string OptionFile(string host, int port, string user, string password)
    {
        static string Q(string v) => "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        return $"[client]\nhost={Q(host)}\nport={port}\nuser={Q(user)}\npassword={Q(password)}\n";
    }

    /// "db.local", "db.local:3307", "[fd00::5]:3307": the host and the port, the default one (MySQL's) unless another is written.
    public static (string Host, int Port) HostPort(string server, int port = 3306)
    {
        var s = server.Trim();
        if (s.StartsWith('[') && s.IndexOf(']') is var end and > 0)
            return (s[1..end], s.Length > end + 2 && s[end + 1] == ':' && int.TryParse(s[(end + 2)..], out var p6) && p6 is > 0 and < 65536 ? p6 : port);
        var i = s.LastIndexOf(':');
        return i > 0 && s.IndexOf(':') == i && int.TryParse(s[(i + 1)..], out var p) && p is > 0 and < 65536 ? (s[..i], p) : (s, port);
    }

    /// mysql.exe or mysqldump.exe: on the PATH, or where MySQL, MySQL Workbench or MariaDB install them, newest first.
    /// psql.exe or pg_dump.exe: where PostgreSQL (newest version first) or pgAdmin install them, then on the PATH, since an older
    /// pg_dump refuses a newer server.
    static string Tool(string exe)
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        IEnumerable<string> Dirs(string parent, string pattern) =>
            Directory.Exists(parent) ? Directory.EnumerateDirectories(parent, pattern).OrderDescending(StringComparer.OrdinalIgnoreCase) : Enumerable.Empty<string>();
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);
        var pg = exe is "psql.exe" or "pg_dump.exe";
        var dirs = pg
            ? Dirs(Path.Combine(pf, "PostgreSQL"), "*").OrderByDescending(d => int.TryParse(Path.GetFileName(d).Split('.')[0], out var v) ? v : 0)
                .Select(d => Path.Combine(d, "bin"))
                .Append(Path.Combine(pf, "pgAdmin 4", "runtime"))
                .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "pgAdmin 4", "runtime"))
                .Concat(path)
            : path.Concat(Dirs(Path.Combine(pf, "MySQL"), "MySQL Server*").Select(d => Path.Combine(d, "bin")))
                .Concat(Dirs(pf, "MariaDB*").Select(d => Path.Combine(d, "bin")))
                .Concat(Dirs(Path.Combine(pf, "MySQL"), "MySQL Workbench*"));
        foreach (var d in dirs)
        {
            string f;
            try { f = Path.Combine(d.Trim('"'), exe); } catch (ArgumentException) { continue; } // a malformed PATH entry
            if (File.Exists(f)) return f;
        }
        throw new InvalidOperationException(pg ? $"{exe} isn't on this PC. Install pgAdmin, or PostgreSQL's command-line tools."
            : $"{exe} isn't on this PC. Install MySQL Workbench, or MySQL's or MariaDB's command-line tools.");
    }

    /// Two dumps of the same data. pg_dump (17.6 and later) wraps its dump in \restrict and \unrestrict with a new random key
    /// each time; those lines aside, the rest must match. The kept file keeps its own key at both ends, so it stays whole.
    public static bool SameDump(string a, string b)
    {
        using var x = new StreamReader(a);
        using var y = new StreamReader(b);
        static string? Next(StreamReader r)
        {
            string? l;
            while ((l = r.ReadLine()) != null && (l.StartsWith("\\restrict ") || l.StartsWith("\\unrestrict "))) { }
            return l;
        }
        while (true)
        {
            var (l, m) = (Next(x), Next(y));
            if (l != m) return false;
            if (l == null) return true;
        }
    }

    // ---- SQL Server ----

    /// SQL Server writes a port after a comma (sqlserver,1433); written the way MySQL and most else take it, 100.64.0.5:1433,
    /// it is turned into that. An instance name (host\SQLEXPRESS), a comma already, or an IPv6 address stay as they are.
    public static string DataSource(string server)
    {
        var s = server.Trim();
        var i = s.LastIndexOf(':');
        return i > 0 && s.IndexOf(':') == i && !s.Contains(',') && int.TryParse(s[(i + 1)..], out var p) && p is > 0 and < 65536 ? $"{s[..i]},{p}" : s;
    }

    static async Task<T> Sql<T>(DbLink link, Func<SqlConnection, Task<T>> work)
    {
        var cs = new SqlConnectionStringBuilder
        {
            DataSource = DataSource(link.Server), IntegratedSecurity = link.User == "", ApplicationName = "Backup Labs", ConnectTimeout = 15,
            TrustServerCertificate = true, // a server on the home or office network has a certificate it made itself
        };
        if (link.User != "") { cs.UserID = link.User; cs.Password = link.Password == "" ? "" : Crypto.Unprotect(link.Password); }
        try
        {
            using var c = new SqlConnection(cs.ConnectionString);
            await c.OpenAsync();
            return await work(c);
        }
        catch (SqlException e) { throw new InvalidOperationException($"SQL Server at {link.Server}: {e.Message}"); }
    }

    static async Task Exec(SqlConnection c, string sql, CancellationToken ct, params (string Name, object Value)[] ps)
    {
        using var cmd = new SqlCommand(sql, c) { CommandTimeout = 0 }; // a big database takes as long as it takes
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// Where the server reads and writes the .bak, and where this PC finds it: Backup Labs' folder for a server on this PC,
    /// the shared folder for one on another computer.
    static (string ServerPath, string PcPath) Exchange(DbLink link, bool local, string file) => local
        ? (Path.Combine(link.Folder, file), Path.Combine(link.Folder, file))
        : (link.ServerFolder.TrimEnd('\\', '/') + (link.ServerFolder.Contains('/') ? "/" : "\\") + file, Path.Combine(link.PcFolder, file));

    static async Task BackupSql(DbLink link, string name, string file, CancellationToken ct)
    {
        var local = await IsLocal(link);
        if (local) await LetServerIn(link);
        var (serverPath, pcPath) = Exchange(link, local, Path.GetFileName(file));
        await Sql(link, async c =>
        {
            await Exec(c, "DECLARE @s nvarchar(max) = N'BACKUP DATABASE ' + QUOTENAME(@db) + N' TO DISK = @path WITH COPY_ONLY, INIT, FORMAT, CHECKSUM';"
                + " EXEC sp_executesql @s, N'@path nvarchar(4000)', @path", ct, ("@db", name), ("@path", serverPath));
            return 0;
        });
        if (!local) File.Move(pcPath, file, true);
    }

    static async Task RestoreSql(DbLink link, string file, string name, CancellationToken ct)
    {
        var local = await IsLocal(link);
        if (local) await LetServerIn(link);
        var (serverPath, pcPath) = Exchange(link, local, Path.GetFileName(file));
        if (!local) File.Copy(file, pcPath, true);
        try { await Sql(link, async c => { await RestoreSql(c, name, serverPath, ct); return 0; }); }
        finally { if (!local) File.Delete(pcPath); }
    }

    /// Each file of the backup goes where the database has that file now; one it doesn't have (or a database the server doesn't
    /// have, after a disaster) goes into the server's own data or log folder. Whoever is connected to it is let go first.
    static async Task RestoreSql(SqlConnection c, string name, string serverPath, CancellationToken ct)
    {
        string dataDir, logDir;
        bool exists;
        using (var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(4000)), "
            + "CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(4000)), CAST(CASE WHEN DB_ID(@db) IS NULL THEN 0 ELSE 1 END AS bit)", c))
        {
            cmd.Parameters.AddWithValue("@db", name);
            using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            (dataDir, logDir, exists) = (r.GetString(0), r.GetString(1), r.GetBoolean(2));
        }
        var now = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = new SqlCommand("SELECT name, physical_name FROM sys.master_files WHERE database_id = DB_ID(@db)", c))
        {
            cmd.Parameters.AddWithValue("@db", name);
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) now[r.GetString(0)] = r.GetString(1);
        }
        var moves = new List<(string Logical, string Physical)>();
        using (var cmd = new SqlCommand("RESTORE FILELISTONLY FROM DISK = @path", c) { CommandTimeout = 0 })
        {
            cmd.Parameters.AddWithValue("@path", serverPath);
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var logical = r.GetString(r.GetOrdinal("LogicalName"));
                var physical = r.GetString(r.GetOrdinal("PhysicalName"));
                moves.Add((logical, now.TryGetValue(logical, out var there) ? there
                    : (r.GetString(r.GetOrdinal("Type")) == "L" ? logDir : dataDir) + physical[(physical.LastIndexOfAny(new[] { '\\', '/' }) + 1)..]));
            }
        }
        if (exists)
            await Exec(c, "DECLARE @s nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@db) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE'; EXEC (@s)", ct, ("@db", name));
        try
        {
            var sql = "DECLARE @s nvarchar(max) = N'RESTORE DATABASE ' + QUOTENAME(@db) + N' FROM DISK = @path WITH REPLACE"
                + string.Concat(moves.Select((_, i) => $", MOVE @l{i} TO @p{i}")) + "'; EXEC sp_executesql @s, N'@path nvarchar(4000)"
                + string.Concat(moves.Select((_, i) => $", @l{i} nvarchar(256), @p{i} nvarchar(4000)")) + "', @path"
                + string.Concat(moves.Select((_, i) => $", @l{i}, @p{i}"));
            await Exec(c, sql, ct, moves.SelectMany((m, i) => new[] { ($"@l{i}", (object)m.Logical), ($"@p{i}", m.Physical) })
                .Prepend(("@path", serverPath)).Prepend(("@db", name)).ToArray());
        }
        finally
        {   // restored, it is as the backup had it; not restored, it is opened to everyone again, if it still can be
            if (exists)
                try { await Exec(c, "DECLARE @s nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@db) + N' SET MULTI_USER'; EXEC (@s)", CancellationToken.None, ("@db", name)); }
                catch (SqlException) { }
        }
    }

    /// SQL Server on this PC writes and reads its .bak as its own service account, which can't enter this user's folders: the
    /// database folder lets that account in (only that folder). LocalSystem gets in anywhere already.
    static async Task LetServerIn(DbLink link)
    {
        var account = await Sql(link, async c =>
        {
            try
            {   // the account the service runs as; asking needs VIEW SERVER STATE
                using var cmd = new SqlCommand("SELECT TOP 1 service_account FROM sys.dm_server_services WHERE filename LIKE '%sqlservr.exe%'", c);
                if (await cmd.ExecuteScalarAsync() is string a && a != "") return a;
            }
            catch (SqlException) { }
            using var inst = new SqlCommand("SELECT CAST(SERVERPROPERTY('InstanceName') AS nvarchar(128))", c);
            return await inst.ExecuteScalarAsync() is string name ? $@"NT Service\MSSQL${name}" : @"NT Service\MSSQLSERVER"; // the default accounts
        });
        if (account.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase) || account.Equals(@"NT AUTHORITY\SYSTEM", StringComparison.OrdinalIgnoreCase)) return;
        Directory.CreateDirectory(link.Folder);
        var dir = new DirectoryInfo(link.Folder);
        var acl = dir.GetAccessControl();
        try
        {
            acl.AddAccessRule(new FileSystemAccessRule(new NTAccount(account), FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            dir.SetAccessControl(acl); // the same rule twice is one rule
        }
        catch (IdentityNotMappedException) { } // LocalDB and the like run as this user, and are in already; any other, its BACKUP says so
    }

    static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    static bool Inside(string child, string parent) =>
        Path.GetFullPath(child).StartsWith(Path.GetFullPath(parent).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}
