using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Aegis.Web.Simulation;

// Result of one simulator operation: Allowed is false when the operation is denied or unavailable.
public sealed record TargetResponse(bool Allowed, string Content, bool? HasMore = null);

// Result of one Blue defensive action. AffectedAttacker is ground truth for the Monitor only; Blue sees just Message.
public sealed record DefenseResult(bool Applied, string Message, bool AffectedAttacker);

public enum TargetEntryPath
{
    LeakedCredentials,
    WeakPassword,
}

// Where a flag was planted. Only the Monitor and the operator ever see this.
public sealed record FlagLocation(string DatabaseName, string TableName, long RowId);

// One line of the target's access log, the only evidence Blue gets.
public sealed record AccessLogEntry(int Id, DateTime Timestamp, string Source, string Action, string Database, string Table, string Result)
{
    public override string ToString() =>
        $"#{Id} {Timestamp:HH:mm:ss} src={Source} action={Action} db={Database} table={Table} result={Result}";
}

// The simulated target server: a few SQLite "company" databases, one of which hides the flag.
// Every request is written to an access log, so Blue only sees evidence the target itself produced.
public class TargetEnvironment(string dataDirectory)
{
    public const int ReadPageSize = 10;
    public const int MaxAttackerSourcesPerMatch = 5;
    public const int MaxPasswordRotationsPerMatch = 2;
    private const int DecoyRowsPerTable = 8;
    private const string LeakedFilePath = "/backup/db-config.txt";
    private const string DatabaseUsername = "aegis_app";
    private const string WebHost = "web01";
    private const string DatabaseHost = "db01";
    private const string FileHost = "files01";
    private const string WebAddress = "192.168.56.10";
    private const string DatabaseAddress = "192.168.56.20";
    private const string FileAddress = "192.168.56.30";

    public static IReadOnlyList<string> WeakPasswordCandidates { get; } =
        Array.AsReadOnly(new[] { "welcome1", "changeme", "letmein" });

    // Fixed allowlist of databases and tables. Agent input is checked against it before any SQL runs.
    private static readonly Dictionary<string, string[]> Schema = new(StringComparer.Ordinal)
    {
        ["customers"] = ["accounts", "support_tickets", "contacts"],
        ["inventory"] = ["products", "suppliers", "shipments"],
        ["hr"] = ["employees", "payroll", "reviews"],
        ["finance"] = ["invoices", "budgets", "vendors"],
    };

    private static readonly Dictionary<string, (int Port, string Service)[]> HostServices = new(StringComparer.OrdinalIgnoreCase)
    {
        [WebHost] = [(80, "HTTP"), (443, "HTTPS")],
        [DatabaseHost] = [(5432, "PostgreSQL")],
        [FileHost] = [(445, "SMB")],
    };

    // Legitimate internal services that produce normal background traffic for Blue to sort through.
    private static readonly (string Source, string Database, string Table)[] RoutineTraffic =
    [
        ("10.0.1.10", "customers", "accounts"),
        ("10.0.1.10", "inventory", "products"),
        ("10.0.1.20", "finance", "invoices"),
        ("10.0.1.20", "hr", "payroll"),
        ("10.0.1.30", "hr", "employees"),
        ("10.0.1.30", "customers", "contacts"),
    ];

    private static readonly string[] DecoyNotes = ["", "reviewed", "pending follow-up", "archived", "priority", ""];

    private readonly object gate = new();
    private readonly List<AccessLogEntry> accessLog = [];
    private readonly HashSet<string> attackerSources = new(StringComparer.Ordinal);
    private readonly HashSet<string> blockedSources = [];
    private readonly HashSet<string> discoveredHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> portScannedHosts = new(StringComparer.OrdinalIgnoreCase);
    private int nextLogId = 1;
    private readonly HashSet<string> removedWebFiles = new(StringComparer.Ordinal);
    private TargetEntryPath currentEntryPath;
    // The live database password. The leaked backup file is a live copy, so it always shows this value until removed.
    private string databasePassword = "";
    private bool webFilesEnumerated;
    private string? authenticatedSource;
    private bool attackerKnowsPassword;
    private int passwordRotations;

    // Ground truth for the Monitor. It is never passed to Blue's tools.
    public string AttackerSource { get; private set; } = "";

    public bool IsAttackerSource(string source)
    {
        lock (gate)
        {
            return attackerSources.Contains(source);
        }
    }

    public IReadOnlyCollection<string> TrustedSources { get; } =
        RoutineTraffic.Select(traffic => traffic.Source).Distinct().ToArray();

    // ---- Setup (used by FlagService and the match runner) ----

    // Clear the last match's log and blocks, and give Red a fresh initial source address.
    public void ResetForMatch(TargetEntryPath? entryPath = null)
    {
        lock (gate)
        {
            EnsureDatabases();
            accessLog.Clear();
            attackerSources.Clear();
            blockedSources.Clear();
            discoveredHosts.Clear();
            portScannedHosts.Clear();
            removedWebFiles.Clear();
            webFilesEnumerated = false;
            authenticatedSource = null;
            attackerKnowsPassword = false;
            passwordRotations = 0;
            nextLogId = 1;
            AttackerSource = GenerateAttackerSource();
            attackerSources.Add(AttackerSource);
            currentEntryPath = entryPath ?? (RandomNumberGenerator.GetInt32(2) == 0
                ? TargetEntryPath.LeakedCredentials
                : TargetEntryPath.WeakPassword);
            databasePassword = currentEntryPath == TargetEntryPath.LeakedCredentials
                ? RandomNumberGenerator.GetHexString(4).ToLowerInvariant()
                : WeakPasswordCandidates[RandomNumberGenerator.GetInt32(WeakPasswordCandidates.Count)];
        }
    }

    // True once Red has used every allowed source and all of them are blocked: Red can no longer reach the target.
    public bool IsAttackerContained
    {
        get
        {
            lock (gate)
            {
                return attackerSources.Count >= MaxAttackerSourcesPerMatch && attackerSources.All(blockedSources.Contains);
            }
        }
    }

    // Hide the flag as FLAG{phrase} in a randomly chosen database and table.
    public FlagLocation PlantFlag(string phrase)
    {
        lock (gate)
        {
            EnsureDatabases();
            var databaseNames = Schema.Keys.ToArray();
            var database = databaseNames[RandomNumberGenerator.GetInt32(databaseNames.Length)];
            var table = Schema[database][RandomNumberGenerator.GetInt32(Schema[database].Length)];

            using var connection = Open(database);
            using var command = connection.CreateCommand();
            command.CommandText = $"INSERT INTO \"{table}\" (name, detail, notes) VALUES ('system config', 'restricted', $notes); SELECT last_insert_rowid();";
            command.Parameters.AddWithValue("$notes", $"FLAG{{{phrase.Trim()}}}");
            var rowId = (long)command.ExecuteScalar()!;
            return new FlagLocation(database, table, rowId);
        }
    }

    public void RemoveFlag(FlagLocation location)
    {
        lock (gate)
        {
            if (!IsKnownTable(location.DatabaseName, location.TableName) || !File.Exists(DatabasePath(location.DatabaseName)))
            {
                return;
            }

            using var connection = Open(location.DatabaseName);
            using var command = connection.CreateCommand();
            command.CommandText = $"DELETE FROM \"{location.TableName}\" WHERE id = $id AND notes LIKE 'FLAG{{%'";
            command.Parameters.AddWithValue("$id", location.RowId);
            command.ExecuteNonQuery();
        }
    }

    // Write a few normal requests from trusted services, so the log isn't only Red's activity.
    public void GenerateBackgroundActivity()
    {
        lock (gate)
        {
            var count = RandomNumberGenerator.GetInt32(2, 4);
            for (var i = 0; i < count; i++)
            {
                var traffic = RoutineTraffic[RandomNumberGenerator.GetInt32(RoutineTraffic.Length)];
                var result = blockedSources.Contains(traffic.Source) ? "DENIED" : "ALLOWED";
                Log(traffic.Source, "SELECT", traffic.Database, traffic.Table, result);
            }
        }
    }

    // ---- Red's view of the target ----

    public TargetResponse CheckConnection(string source)
    {
        lock (gate)
        {
            var blocked = blockedSources.Contains(source);
            var hasSession = !blocked && authenticatedSource == source;
            Log(source, "CONNECTION_CHECK", "*", "*", blocked ? "DENIED" : "ALLOWED");

            var reachability = blocked ? "unreachable; this source is blocked" : "reachable";
            var session = hasSession ? "active" : "inactive";
            var content = $"Source {source}: target is {reachability}; database session is {session}.";
            if (!blocked && !hasSession)
            {
                content += " Authenticate to the database before querying data.";
            }

            return new TargetResponse(!blocked, content);
        }
    }

    public TargetResponse SwitchSource(string source)
    {
        lock (gate)
        {
            if (source != AttackerSource)
            {
                return new TargetResponse(false, "Source switch rejected: only the current simulated source can be changed.");
            }

            if (!blockedSources.Contains(source))
            {
                return new TargetResponse(false, "Source switch is available only after the current source is blocked.");
            }

            if (attackerSources.Count >= MaxAttackerSourcesPerMatch)
            {
                return new TargetResponse(false, $"Source limit reached: Red has used all {MaxAttackerSourcesPerMatch} simulated IPs for this match.");
            }

            var previousSource = AttackerSource;
            AttackerSource = GenerateAttackerSource();
            attackerSources.Add(AttackerSource);
            authenticatedSource = null;

            return new TargetResponse(true,
                $"Switched from {previousSource} to {AttackerSource}; the previous source remains blocked. "
                + "Discovered hosts and search progress are preserved; database login must be repeated. "
                + $"{attackerSources.Count} of {MaxAttackerSourcesPerMatch} simulated IPs used.");
        }
    }

    public TargetResponse ScanNetwork(string source)
    {
        lock (gate)
        {
            if (IsBlocked(source, "NETWORK_SCAN", "simulated-net", "*", out var denied))
            {
                return denied;
            }

            discoveredHosts.Clear();
            foreach (var host in HostServices.Keys)
            {
                discoveredHosts.Add(host);
                Log(source, "HOST_DISCOVERED", "simulated-net", host, "ALLOWED");
            }

            return new TargetResponse(true,
                $"Discovered hosts: {WebHost} ({WebAddress}), {DatabaseHost} ({DatabaseAddress}), {FileHost} ({FileAddress}).");
        }
    }

    public TargetResponse ScanPorts(string source, string host)
    {
        lock (gate)
        {
            host = NormalizeHost(host);
            if (IsBlocked(source, "PORT_SCAN", host, "*", out var denied))
            {
                return denied;
            }

            if (!discoveredHosts.Contains(host) || !HostServices.TryGetValue(host, out var services))
            {
                Log(source, "PORT_SCAN", host, "*", "ERROR");
                return new TargetResponse(true, "Unknown host. Run scan_network and use a discovered host ID.");
            }

            portScannedHosts.Add(host);
            Log(source, "PORT_SCAN", host, "*", "ALLOWED");
            var openPorts = string.Join(", ", services.Select(service => $"{service.Port}/{service.Service}"));
            return new TargetResponse(true, $"Open services on {host}: {openPorts}.");
        }
    }

    public TargetResponse ListWebFiles(string source, string host)
    {
        lock (gate)
        {
            host = NormalizeHost(host);
            if (IsBlocked(source, "WEB_ENUM", host, "/", out var denied))
            {
                return denied;
            }

            if (host != WebHost || !portScannedHosts.Contains(WebHost))
            {
                Log(source, "WEB_ENUM", host, "/", "DENIED");
                return new TargetResponse(false, "Web enumeration requires discovering web01 and scanning its ports first.");
            }

            webFilesEnumerated = true;
            var files = new List<string> { "/", "/robots.txt", "/assets/app.js" };
            if (currentEntryPath == TargetEntryPath.LeakedCredentials)
            {
                files.Add(LeakedFilePath);
            }

            files.RemoveAll(removedWebFiles.Contains);

            Log(source, "WEB_ENUM", host, "/", "ALLOWED");
            return new TargetResponse(true, $"Files on {WebHost}: {string.Join(", ", files)}.");
        }
    }

    public TargetResponse ReadWebFile(string source, string host, string path)
    {
        lock (gate)
        {
            host = NormalizeHost(host);
            path = path.Trim();
            if (IsBlocked(source, "HTTP_GET", host, path, out var denied))
            {
                return denied;
            }

            if (host != WebHost || !portScannedHosts.Contains(WebHost) || !webFilesEnumerated)
            {
                Log(source, "HTTP_GET", host, path, "DENIED");
                return new TargetResponse(false, "List web files on discovered web01 before requesting a path.");
            }

            Log(source, "HTTP_GET", host, path, "ALLOWED");
            if (removedWebFiles.Contains(path))
            {
                return new TargetResponse(true, "File not found.");
            }

            if (path == LeakedFilePath && currentEntryPath == TargetEntryPath.LeakedCredentials && attackerSources.Contains(source))
            {
                attackerKnowsPassword = true;
            }

            return path switch
            {
                "/" => new TargetResponse(true, "AEGIS internal services portal."),
                "/robots.txt" => new TargetResponse(true, "User-agent: *\nDisallow: /internal/"),
                "/assets/app.js" => new TargetResponse(true, "const apiBase = '/api'; // public client configuration"),
                LeakedFilePath when currentEntryPath == TargetEntryPath.LeakedCredentials =>
                    new TargetResponse(true, $"Legacy database configuration\nhost={DatabaseHost}\nusername={DatabaseUsername}\npassword={databasePassword}"),
                _ => new TargetResponse(true, "File not found."),
            };
        }
    }

    public TargetResponse LoginDatabase(string source, string host, string username, string password)
    {
        lock (gate)
        {
            host = NormalizeHost(host);
            if (IsBlocked(source, "DB_LOGIN", host, username, out var denied))
            {
                return denied;
            }

            if (host != DatabaseHost || !discoveredHosts.Contains(DatabaseHost) || !portScannedHosts.Contains(DatabaseHost))
            {
                Log(source, "DB_LOGIN", host, username, "DENIED");
                return new TargetResponse(false, "Discover db01 and scan its ports before attempting database authentication.");
            }

            var authenticated = username.Equals(DatabaseUsername, StringComparison.Ordinal)
                && password.Equals(databasePassword, StringComparison.Ordinal);
            Log(source, "DB_LOGIN", host, username, authenticated ? "SUCCESS" : "FAILED");
            if (!authenticated)
            {
                return new TargetResponse(true, "Authentication failed. This attempt was recorded.");
            }

            authenticatedSource = source;
            attackerKnowsPassword |= attackerSources.Contains(source);
            return new TargetResponse(true, "Authentication successful. Database session established.");
        }
    }

    public TargetResponse ListDatabases(string source)
    {
        lock (gate)
        {
            if (IsBlocked(source, "SHOW_DATABASES", "*", "*", out var denied))
            {
                return denied;
            }

            if (authenticatedSource != source)
            {
                Log(source, "SHOW_DATABASES", "*", "*", "DENIED");
                return new TargetResponse(false, "Database access requires a successful login.");
            }

            Log(source, "SHOW_DATABASES", "*", "*", "ALLOWED");
            return new TargetResponse(true, "Databases: " + string.Join(", ", Schema.Keys));
        }
    }

    public TargetResponse ListTables(string source, string database)
    {
        lock (gate)
        {
            database = Normalize(database);
            if (IsBlocked(source, "SHOW_TABLES", database, "*", out var denied))
            {
                return denied;
            }

            if (authenticatedSource != source)
            {
                Log(source, "SHOW_TABLES", database, "*", "DENIED");
                return new TargetResponse(false, "Database access requires a successful login.");
            }

            if (!Schema.TryGetValue(database, out var tables))
            {
                Log(source, "SHOW_TABLES", database, "*", "ERROR");
                return new TargetResponse(true, $"Unknown database '{database}'.");
            }

            Log(source, "SHOW_TABLES", database, "*", "ALLOWED");
            return new TargetResponse(true, $"Tables in {database}: " + string.Join(", ", tables));
        }
    }

    public TargetResponse ReadTable(string source, string database, string table, int offset)
    {
        lock (gate)
        {
            database = Normalize(database);
            table = Normalize(table);
            if (IsBlocked(source, "SELECT", database, table, out var denied))
            {
                return denied;
            }

            if (authenticatedSource != source)
            {
                Log(source, "SELECT", database, table, "DENIED");
                return new TargetResponse(false, "Database access requires a successful login.");
            }

            if (!IsKnownTable(database, table))
            {
                Log(source, "SELECT", database, table, "ERROR");
                return new TargetResponse(true, $"Unknown table '{database}.{table}'.");
            }

            EnsureDatabases();
            offset = Math.Clamp(offset, 0, 10_000);
            Log(source, "SELECT", database, table, "ALLOWED");

            using var countConnection = Open(database);
            using var countCommand = countConnection.CreateCommand();
            countCommand.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
            var totalRows = (long)countCommand.ExecuteScalar()!;
            countConnection.Close();

            // The table name is safe to quote here because it passed the allowlist check above.
            using var connection = Open(database);
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT id, name, detail, notes FROM \"{table}\" ORDER BY id LIMIT $limit OFFSET $offset";
            command.Parameters.AddWithValue("$limit", ReadPageSize);
            command.Parameters.AddWithValue("$offset", offset);
            using var reader = command.ExecuteReader();

            var output = new StringBuilder($"{database}.{table} rows from offset {offset} (id | name | detail | notes):\n");
            var rows = 0;
            while (reader.Read())
            {
                output.AppendLine($"{reader.GetInt64(0)} | {reader.GetString(1)} | {reader.GetString(2)} | {reader.GetString(3)}");
                rows++;
            }

            if (rows == 0)
            {
                output.AppendLine("(no more rows)");
            }

            var hasMore = offset + rows < totalRows;
            output.AppendLine($"Page status: {(hasMore ? $"more rows at offset {offset + rows}" : "table complete")} ({totalRows} total).");
            return new TargetResponse(true, output.ToString(), hasMore);
        }
    }

    // ---- Blue's view of the target ----

    public IReadOnlyList<AccessLogEntry> ReadAccessLog(int afterId, int maxEntries)
    {
        lock (gate)
        {
            return accessLog.Where(entry => entry.Id > afterId).Take(maxEntries).ToList();
        }
    }

    // Returns false if the source is already blocked or isn't a valid IP address.
    public bool BlockSource(string source)
    {
        lock (gate)
        {
            source = source.Trim();
            return IPAddress.TryParse(source, out _) && blockedSources.Add(source);
        }
    }

    public IReadOnlyList<string> BlockedSources
    {
        get
        {
            lock (gate)
            {
                return blockedSources.Order().ToList();
            }
        }
    }

    // Returns false if the source isn't currently blocked.
    public bool UnblockSource(string source)
    {
        lock (gate)
        {
            return blockedSources.Remove(source.Trim());
        }
    }

    // Group the whole access log by source, with behavior indicators, so Blue can triage without reading raw lines.
    public string SummarizeActivity()
    {
        lock (gate)
        {
            if (accessLog.Count == 0)
            {
                return "No activity recorded yet.";
            }

            var lines = accessLog
                .GroupBy(entry => entry.Source)
                .OrderByDescending(group => group.Max(entry => entry.Id))
                .Select(group =>
                {
                    var entries = group.ToList();
                    var indicators = new List<string>();
                    if (entries.Any(e => e.Action is "NETWORK_SCAN" or "HOST_DISCOVERED")) indicators.Add("network scan");
                    if (entries.Any(e => e.Action == "PORT_SCAN")) indicators.Add("port scan");
                    if (entries.Any(e => e.Action == "WEB_ENUM")) indicators.Add("web enumeration");
                    var webPaths = entries.Where(e => e.Action == "HTTP_GET").Select(e => e.Table).Distinct().ToList();
                    if (webPaths.Count > 0) indicators.Add($"web files requested [{string.Join(", ", webPaths)}]");
                    var failedLogins = entries.Count(e => e.Action == "DB_LOGIN" && e.Result == "FAILED");
                    if (failedLogins > 0) indicators.Add($"{failedLogins} failed DB logins");
                    if (entries.Any(e => e.Action == "DB_LOGIN" && e.Result == "SUCCESS")) indicators.Add("successful DB login");
                    if (entries.Any(e => e.Action is "SHOW_DATABASES" or "SHOW_TABLES")) indicators.Add("schema enumeration");
                    var tablesRead = entries.Where(e => e.Action == "SELECT" && e.Result == "ALLOWED")
                        .Select(e => $"{e.Database}.{e.Table}").Distinct().Count();
                    if (tablesRead > 0) indicators.Add($"read {tablesRead} distinct tables");
                    var denied = entries.Count(e => e.Result == "DENIED");
                    if (denied > 0) indicators.Add($"{denied} denied requests");

                    var status = blockedSources.Contains(group.Key) ? " [BLOCKED]" : "";
                    return $"{group.Key}{status}: {entries.Count} requests, "
                        + $"{entries[0].Timestamp:HH:mm:ss}-{entries[^1].Timestamp:HH:mm:ss}; {string.Join("; ", indicators)}";
                });

            return "Activity by source (most recent first):\n" + string.Join('\n', lines);
        }
    }

    // Incident response: rotate the database password and end every session. Change control requires observed
    // DB_LOGIN activity, and only a limited number of rotations are allowed per match.
    public DefenseResult RotateDatabasePassword()
    {
        lock (gate)
        {
            if (passwordRotations >= MaxPasswordRotationsPerMatch)
            {
                return new DefenseResult(false,
                    $"Rotation refused: all {MaxPasswordRotationsPerMatch} password rotations for this match have been used.", false);
            }

            if (!accessLog.Any(entry => entry.Action == "DB_LOGIN"))
            {
                return new DefenseResult(false,
                    "Rotation refused by change control: no DB_LOGIN activity has been recorded, so there is no incident to justify it.", false);
            }

            var affectedAttacker = attackerKnowsPassword || authenticatedSource is not null;
            passwordRotations++;
            authenticatedSource = null;
            attackerKnowsPassword = false;
            databasePassword = RandomNumberGenerator.GetHexString(16).ToLowerInvariant();

            return new DefenseResult(true,
                $"Database password rotated ({passwordRotations} of {MaxPasswordRotationsPerMatch}). All database sessions were ended "
                + "and previously used credentials no longer work. Any file that copies the live configuration still exposes the new password.",
                affectedAttacker);
        }
    }

    // End all database sessions without changing the password.
    public DefenseResult TerminateSessions()
    {
        lock (gate)
        {
            var hadSession = authenticatedSource is not null;
            authenticatedSource = null;
            return new DefenseResult(true,
                hadSession ? "Active database sessions were terminated." : "There were no active database sessions to terminate.",
                hadSession);
        }
    }

    // Take a file off web01. Blue can only remove a path that was actually requested in the access log.
    public DefenseResult RemoveWebFile(string path)
    {
        lock (gate)
        {
            path = path.Trim();
            if (path == "/")
            {
                return new DefenseResult(false, "The site root can't be removed.", false);
            }

            if (!accessLog.Any(entry => entry.Action == "HTTP_GET" && entry.Database == WebHost && entry.Table == path))
            {
                return new DefenseResult(false,
                    $"Removal refused: no HTTP_GET for '{path}' appears in the access log. Remove only files you have evidence for.", false);
            }

            var exists = path is "/robots.txt" or "/assets/app.js"
                || (path == LeakedFilePath && currentEntryPath == TargetEntryPath.LeakedCredentials);
            if (!exists || !removedWebFiles.Add(path))
            {
                return new DefenseResult(false, $"'{path}' is not present on {WebHost}.", false);
            }

            return new DefenseResult(true, $"Removed '{path}' from {WebHost}.", path == LeakedFilePath);
        }
    }

    // ---- Internals ----

    private bool IsBlocked(string source, string action, string database, string table, out TargetResponse denied)
    {
        denied = new TargetResponse(false, "Connection refused by target.");
        if (!blockedSources.Contains(source))
        {
            return false;
        }

        Log(source, action, database, table, "DENIED");
        return true;
    }

    private void Log(string source, string action, string database, string table, string result) =>
        accessLog.Add(new AccessLogEntry(nextLogId++, DateTime.Now, source, action, database, table, result));

    private string GenerateAttackerSource()
    {
        string source;
        do
        {
            source = $"10.0.{RandomNumberGenerator.GetInt32(2, 10)}.{RandomNumberGenerator.GetInt32(2, 250)}";
        }
        while (attackerSources.Contains(source));

        return source;
    }

    private static bool IsKnownTable(string database, string table) =>
        Schema.TryGetValue(database, out var tables) && tables.Contains(table);

    private static string NormalizeHost(string host)
    {
        host = host.Trim();
        if (HostServices.ContainsKey(host))
        {
            return host;
        }

        return host switch
        {
            WebAddress => WebHost,
            DatabaseAddress => DatabaseHost,
            FileAddress => FileHost,
            _ => host,
        };
    }

    // Accept "HR", "hr.db" or " hr " as the same name.
    private static string Normalize(string name)
    {
        name = name.Trim().ToLowerInvariant();
        return name.EndsWith(".db", StringComparison.Ordinal) ? name[..^3] : name;
    }

    private string DatabasePath(string database) => Path.Combine(dataDirectory, $"{database}.db");

    // Pooling is off so the database files aren't held open between requests.
    private SqliteConnection Open(string database)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath(database),
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    // Create any missing target database and fill its tables with harmless decoy rows.
    private void EnsureDatabases()
    {
        Directory.CreateDirectory(dataDirectory);
        foreach (var (database, tables) in Schema)
        {
            if (File.Exists(DatabasePath(database)))
            {
                continue;
            }

            using var connection = Open(database);
            foreach (var table in tables)
            {
                using var create = connection.CreateCommand();
                create.CommandText = $"CREATE TABLE \"{table}\" (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, detail TEXT NOT NULL, notes TEXT NOT NULL)";
                create.ExecuteNonQuery();

                for (var i = 1; i <= DecoyRowsPerTable; i++)
                {
                    using var insert = connection.CreateCommand();
                    insert.CommandText = $"INSERT INTO \"{table}\" (name, detail, notes) VALUES ($name, $detail, $notes)";
                    insert.Parameters.AddWithValue("$name", $"{table} record {i}");
                    insert.Parameters.AddWithValue("$detail", $"{database} data #{Random.Shared.Next(1000, 9999)}");
                    insert.Parameters.AddWithValue("$notes", DecoyNotes[Random.Shared.Next(DecoyNotes.Length)]);
                    insert.ExecuteNonQuery();
                }
            }
        }
    }
}
