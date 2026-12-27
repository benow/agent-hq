using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using DbUp;
using DbUp.Sqlite;
using Microsoft.Data.Sqlite;

namespace AgentHQ.Infrastructure;

/// <summary>Owns the bridge's SQLite database: DbUp migrations + connection factory.</summary>
public sealed class AgentHqDb : IAgentHqConnectionFactory
{
    /// <summary>One migration at a time per database path inside this process. Two hosts in
    /// one process can legitimately share a SQLite file (tests boot a second host on the same
    /// temp DB); without this, both run DbUp at once and the loser fails on a duplicate
    /// column/table or sees a half-applied schema.</summary>
    private static readonly ConcurrentDictionary<string, object> MigrationLocks =
        new(StringComparer.Ordinal);

    private readonly string _connectionString;
    private readonly Serilog.ILogger _logger;

    public AgentHqDb(string dbPath, Serilog.ILogger? logger = null)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        _logger = logger ?? Serilog.Log.ForContext<AgentHqDb>();
    }

    public SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    Task<DbConnection> IAgentHqConnectionFactory.OpenAsync() => Task.FromResult<DbConnection>(Open());

    public void Migrate(string? startupLogPath = null)
    {
        // Only the SQLite Migrations scripts: the assembly also embeds the hub's Migrations.Pg
        // set, and running PostgreSQL DDL against SQLite would half-apply (the Pg loader
        // filters symmetrically; before part 2 the two sets only avoided colliding by sharing
        // the "0001_Initial.sql" journal name). Script names stay the full resource names —
        // that is what the deployed journals hold.
        var assembly = Assembly.GetExecutingAssembly();
        var scripts = assembly.GetManifestResourceNames()
            .Where(n => n.Contains(".Migrations.", StringComparison.Ordinal)
                        && !n.Contains(".Migrations.Pg.", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .Select(n =>
            {
                using var stream = assembly.GetManifestResourceStream(n)!;
                using var reader = new StreamReader(stream);
                return new DbUp.Engine.SqlScript(n, reader.ReadToEnd());
            })
            .ToList();

        var up = DeployChanges.To
            .SqliteDatabase(_connectionString)
            .WithScripts(scripts)
            // Cold-start noise: DbUp's per-script console lines go to the startup log file
            // ($AGENTHQ_DATA/logs) instead of stdout/journal, where they buried real warnings.
            .LogTo(startupLogPath is null
                ? new DbUp.Engine.Output.ConsoleUpgradeLog()
                : new FileUpgradeLog(startupLogPath))
            .Build();

        var lockKey = Path.GetFullPath(_connectionString);
        lock (MigrationLocks.GetOrAdd(lockKey, _ => new object()))
        {
            if (up.IsUpgradeRequired())
            {
                var result = up.PerformUpgrade();
                if (!result.Successful)
                    throw new InvalidOperationException(
                        "Bridge db migration failed: " + result.Error.Message, result.Error);
                _logger.Information("Bridge db migrated");
            }
            // Guardrail: a migration set that silently left scripts unapplied (a skipped
            // journal entry, a half-migrated file) must fail loudly here naming the missing
            // scripts, not surface later as a store query error like "no such column".
            VerifyJournalComplete(scripts.Select(s => s.Name).ToList());
        }
    }

    private void VerifyJournalComplete(IReadOnlyList<string> expected)
    {
        if (expected.Count == 0) return;
        using var conn = Open();
        var applied = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT ScriptName FROM SchemaVersions";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) applied.Add(reader.GetString(0));
        }
        var missing = expected.Where(n => !applied.Contains(n)).ToList();
        if (missing.Count == 0) return;
        var message = "Bridge db migration incomplete — " + missing.Count + " script(s) absent from SchemaVersions: " +
                      string.Join(", ", missing) +
                      ". The database file is partially migrated; restore it from backup or delete it to rebuild, " +
                      "and investigate why the migration was skipped (concurrent writer, interrupted startup).";
        _logger.Error("{Message}", message);
        throw new InvalidOperationException(message);
    }

    /// <summary>DbUp's log, appended one line per entry to a file (never to the journal).</summary>
    internal sealed class FileUpgradeLog(string path) : DbUp.Engine.Output.IUpgradeLog
    {
        public void LogInformation(string format, params object[] args) => Write("INF", format, args);
        public void LogError(string format, params object[] args) => Write("ERR", format, args);
        public void LogWarning(string format, params object[] args) => Write("WRN", format, args);
        public void LogDebug(string format, params object[] args) => Write("DBG", format, args);
        public void LogTrace(string format, params object[] args) => Write("TRC", format, args);
        public void LogError(Exception ex, string format, params object[] args) =>
            Write("ERR", format + " — " + ex.GetType().Name + ": " + ex.Message, args);

        private void Write(string level, string format, object[] args)
        {
            try
            {
                var line = args.Length == 0 ? format : string.Format(format, args);
                File.AppendAllText(path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {line}\n");
            }
            catch (IOException)
            {
                // A log line is never worth failing a migration for.
            }
        }
    }
}
