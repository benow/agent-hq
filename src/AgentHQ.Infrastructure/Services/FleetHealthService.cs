using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;

namespace AgentHQ.Infrastructure.Services;

/// <summary>
/// Reads the latest half-hour host-check report as fleet health: self-hosted runner state,
/// deploy-queue age and stuck runs, scheduler-ticket vs UAT-lease alignment, and the report's
/// freshness. The report contract is <c>fleet-health-report/v1</c>; the read contract is
/// <c>fleet-health/v1</c>. The service never invents a healthy state: no report or an
/// unreadable/unreported check surfaces as <c>unknown</c>, and a report older than the stale
/// window surfaces as <c>stale</c>.
/// </summary>
public sealed class FleetHealthService
{
    public const string ReportSchema = "fleet-health-report/v1";
    public const string ReadSchema = "fleet-health/v1";
    public const string DefaultSource = "nastv-build-health";

    /// <summary>The half-hour check runs every 30 min; 90 min is three missed fires.</summary>
    public static readonly TimeSpan DefaultStaleAfter = TimeSpan.FromMinutes(90);

    private const int MaxProblems = 100;
    private const int MaxOffline = 100;
    private const int MaxStuckRuns = 100;
    private const int MaxMismatches = 100;
    private const long FutureSkewMs = 5 * 60 * 1000;

    private static readonly Regex SourcePattern =
        new("^[A-Za-z0-9._-]{1,64}$", RegexOptions.Compiled);

    private readonly IFleetHealthStore _store;
    private readonly TimeSpan _staleAfter;
    private readonly Serilog.ILogger _log;

    public FleetHealthService(IFleetHealthStore store, TimeSpan staleAfter, Serilog.ILogger? logger = null)
    {
        _store = store;
        _staleAfter = staleAfter;
        _log = (logger ?? Serilog.Log.ForContext<FleetHealthService>()).ForContext("Subsystem", "fleet-health");
    }

    /// <summary>Validate and store one half-hour report. Throws <see cref="ArgumentException"/>
    /// with a specific field message on a malformed payload (the endpoint maps it to 400).</summary>
    public async Task<object> IngestAsync(JsonElement body)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var parsed = ParseReport(body, now);
        var row = new FleetHealthReportRow
        {
            Source = parsed.Source,
            ReportedAt = parsed.ReportedAt,
            ReceivedAt = now,
            Payload = parsed.RawPayload
        };
        await _store.UpsertAsync(row);
        _log.Information(
            "FLEET_HEALTH: ingest source={Source} reportedAt={ReportedAt} receivedAt={ReceivedAt} ageSec={AgeSec} problems={Problems}",
            row.Source, row.ReportedAt, row.ReceivedAt,
            Math.Max(0, (now - row.ReportedAt) / 1000), parsed.Problems.Count);
        return new
        {
            ok = true,
            source = row.Source,
            reportedAt = Iso(row.ReportedAt),
            receivedAt = Iso(row.ReceivedAt)
        };
    }

    /// <summary>The current fleet-health picture. <paramref name="nowMs"/> is a test seam;
    /// production passes null. Never throws for a missing or corrupt report.</summary>
    public async Task<object> GetHealthAsync(long? nowMs = null)
    {
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var row = await _store.GetLatestAsync();
        if (row is null)
        {
            _log.Information("FLEET_HEALTH: read state=unknown reason=no-report");
            return BuildUnknown(now, row: null);
        }

        // A row written by this hub always carries valid JSON; a corrupt row surfaces as
        // unknown (never as healthy) and names the remedy in the log.
        ParsedReport parsed;
        try
        {
            parsed = ParseStored(row, now);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            _log.Warning(ex,
                "FLEET_HEALTH: read state=unknown reason=unreadable-report source={Source} — fix by re-posting a valid fleet-health-report/v1 payload",
                row.Source);
            return BuildUnknown(now, row);
        }

        var ageMs = Math.Max(0, now - row.ReportedAt);
        var stale = ageMs > (long)_staleAfter.TotalMilliseconds;
        var (state, output) = Evaluate(parsed, row, ageMs, stale);
        _log.Information(
            "FLEET_HEALTH: read state={State} source={Source} ageSec={AgeSec} stale={Stale} problems={Problems}",
            state, row.Source, ageMs / 1000, stale, parsed.Problems.Count);
        return output;
    }

    private (string State, object Output) Evaluate(ParsedReport report, FleetHealthReportRow row,
        long ageMs, bool stale)
    {
        var runnerProblem = report.Problems.Any(p =>
            p.Kind.StartsWith("runner-", StringComparison.Ordinal));
        var deployProblem = report.Problems.Any(p =>
            p.Kind.StartsWith("deploy-", StringComparison.Ordinal));
        var ticketProblem = report.Problems.Any(p =>
            p.Kind.StartsWith("ticket-lease-", StringComparison.Ordinal));

        var runnerStatus = report.Runner?.Online == false || runnerProblem
            ? "problem"
            : report.Runner?.Online == true ? "ok" : "unknown";
        var deployStatus = report.DeployQueue?.Stuck == true || deployProblem
            ? "stuck"
            : report.DeployQueue?.Stuck == false ? "ok" : "unknown";
        var ticketStatus = report.TicketLease?.Ok == false || ticketProblem
            ? "mismatch"
            : report.TicketLease?.Ok == true ? "ok" : "unknown";

        var unknownChecks = new List<string>();
        if (runnerStatus == "unknown") unknownChecks.Add("runner");
        if (deployStatus == "unknown") unknownChecks.Add("deployQueue");
        if (ticketStatus == "unknown") unknownChecks.Add("ticketLease");

        string state;
        if (stale)
            state = "stale";
        else if (report.Problems.Count > 0 || runnerStatus == "problem"
                 || deployStatus == "stuck" || ticketStatus == "mismatch")
            state = "degraded";
        else if (runnerStatus == "ok" && deployStatus == "ok" && ticketStatus == "ok")
            state = "healthy";
        else
            state = "unknown";

        var offline = (IReadOnlyList<string>)(report.Runner?.Offline ?? Array.Empty<string>());
        var stuckRuns = (report.DeployQueue?.StuckRuns ?? Array.Empty<StuckRun>())
            .Select(s => new { id = s.Id, sha = s.Sha, ageSeconds = s.AgeSeconds, status = s.Status })
            .ToList();
        var mismatches = (report.TicketLease?.Mismatches ?? Array.Empty<CheckProblem>())
            .Select(p => new { kind = p.Kind, detail = p.Detail })
            .ToList();
        var problems = report.Problems
            .Select(p => new { kind = p.Kind, detail = p.Detail })
            .ToList();

        var output = new
        {
            schema = ReadSchema,
            state,
            stale,
            source = row.Source,
            reportedAt = Iso(row.ReportedAt),
            receivedAt = Iso(row.ReceivedAt),
            ageSeconds = ageMs / 1000,
            staleAfterSeconds = (long)_staleAfter.TotalSeconds,
            unknownChecks = unknownChecks.ToArray(),
            runner = new
            {
                status = runnerStatus,
                online = report.Runner?.Online,
                selfHostedCount = report.Runner?.SelfHostedCount,
                onlineCount = report.Runner?.OnlineCount,
                offline,
                detail = report.Runner?.Detail
            },
            deployQueue = new
            {
                status = deployStatus,
                activeRuns = report.DeployQueue?.ActiveRuns,
                oldestQueuedAgeSeconds = report.DeployQueue?.OldestQueuedAgeSeconds,
                stuck = report.DeployQueue?.Stuck,
                stuckRuns
            },
            ticketLease = new
            {
                status = ticketStatus,
                ok = report.TicketLease?.Ok,
                mismatches
            },
            problems,
            problemCount = report.Problems.Count
        };
        return (state, output);
    }

    private object BuildUnknown(long now, FleetHealthReportRow? row)
    {
        var stale = row is not null
                    && now - row.ReportedAt > (long)_staleAfter.TotalMilliseconds;
        return new
        {
            schema = ReadSchema,
            state = "unknown",
            stale,
            source = row?.Source,
            reportedAt = row is null ? null : Iso(row.ReportedAt),
            receivedAt = row is null ? null : Iso(row.ReceivedAt),
            ageSeconds = row is null ? (long?)null : Math.Max(0, now - row.ReportedAt) / 1000,
            staleAfterSeconds = (long)_staleAfter.TotalSeconds,
            unknownChecks = new[] { "runner", "deployQueue", "ticketLease" },
            runner = new
            {
                status = "unknown",
                online = (bool?)null,
                selfHostedCount = (int?)null,
                onlineCount = (int?)null,
                offline = Array.Empty<string>(),
                detail = (string?)null
            },
            deployQueue = new
            {
                status = "unknown",
                activeRuns = (int?)null,
                oldestQueuedAgeSeconds = (int?)null,
                stuck = (bool?)null,
                stuckRuns = Array.Empty<object>()
            },
            ticketLease = new
            {
                status = "unknown",
                ok = (bool?)null,
                mismatches = Array.Empty<object>()
            },
            problems = Array.Empty<object>(),
            problemCount = 0
        };
    }

    // ---- report parsing / validation ----

    private static ParsedReport ParseStored(FleetHealthReportRow row, long now)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(row.Payload) ? "{}" : row.Payload);
        var parsed = ParseReport(doc.RootElement, now, row.Source, row.ReportedAt, validateFuture: false);
        return parsed with { Source = row.Source, ReportedAt = row.ReportedAt };
    }

    private static ParsedReport ParseReport(JsonElement body, long now,
        string? defaultSource = null, long? defaultReportedAt = null, bool validateFuture = true)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("body must be a JSON object");
        if (!body.TryGetProperty("schema", out var schemaEl)
            || schemaEl.ValueKind != JsonValueKind.String
            || schemaEl.GetString() != ReportSchema)
            throw new ArgumentException($"schema must be '{ReportSchema}'");

        var source = OptionalString(body, "source") ?? defaultSource ?? DefaultSource;
        if (!SourcePattern.IsMatch(source))
            throw new ArgumentException(
                "source must match ^[A-Za-z0-9._-]{1,64}$");

        var reportedAt = defaultReportedAt ?? now;
        if (body.TryGetProperty("reportedAt", out var reportedEl)
            && reportedEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (reportedEl.ValueKind == JsonValueKind.Number && reportedEl.TryGetInt64(out var ms))
                reportedAt = ms;
            else if (reportedEl.ValueKind == JsonValueKind.String
                     && DateTimeOffset.TryParse(reportedEl.GetString(), CultureInfo.InvariantCulture,
                         DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
                reportedAt = dto.ToUnixTimeMilliseconds();
            else
                throw new ArgumentException(
                    "reportedAt must be epoch milliseconds or an ISO-8601 timestamp");
            if (reportedAt <= 0)
                throw new ArgumentException("reportedAt must be positive");
            if (validateFuture && reportedAt > now + FutureSkewMs)
                throw new ArgumentException("reportedAt is more than 5 minutes in the future");
        }

        var hasRunner = TryObject(body, "runner", out var runnerEl);
        var hasDeploy = TryObject(body, "deployQueue", out var deployEl);
        var hasTicket = TryObject(body, "ticketLease", out var ticketEl);
        var hasProblems = TryArray(body, "problems", out var problemsEl);
        if (!hasRunner && !hasDeploy && !hasTicket && !hasProblems)
            throw new ArgumentException(
                "at least one of runner, deployQueue, ticketLease or problems is required");

        var runner = hasRunner ? ParseRunner(runnerEl) : null;
        var deploy = hasDeploy ? ParseDeployQueue(deployEl) : null;
        var ticket = hasTicket ? ParseTicketLease(ticketEl) : null;
        var problems = hasProblems
            ? ParseProblemList(problemsEl, "problems", MaxProblems)
            : new List<CheckProblem>();

        return new ParsedReport(source, reportedAt, runner, deploy, ticket, problems, body.GetRawText());
    }

    private static RunnerReport ParseRunner(JsonElement obj)
    {
        var offline = Array.Empty<string>();
        if (obj.TryGetProperty("offline", out var offEl)
            && offEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            offline = ParseStringArray(offEl, "runner.offline", MaxOffline);
        return new RunnerReport(
            OptionalBool(obj, "online"),
            OptionalNonNegativeInt(obj, "selfHostedCount"),
            OptionalNonNegativeInt(obj, "onlineCount"),
            offline,
            OptionalString(obj, "detail"));
    }

    private static DeployQueueReport ParseDeployQueue(JsonElement obj)
    {
        IReadOnlyList<StuckRun> stuckRuns = Array.Empty<StuckRun>();
        if (obj.TryGetProperty("stuckRuns", out var runsEl)
            && runsEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (runsEl.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("deployQueue.stuckRuns must be an array");
            if (runsEl.GetArrayLength() > MaxStuckRuns)
                throw new ArgumentException($"deployQueue.stuckRuns may contain at most {MaxStuckRuns} entries");
            var list = new List<StuckRun>();
            foreach (var item in runsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("deployQueue.stuckRuns entries must be objects");
                var id = RequiredId(item, "deployQueue.stuckRuns[].id");
                list.Add(new StuckRun(
                    id,
                    OptionalString(item, "sha") ?? "",
                    OptionalNonNegativeInt(item, "ageSeconds"),
                    OptionalString(item, "status") ?? ""));
            }
            stuckRuns = list;
        }
        return new DeployQueueReport(
            OptionalNonNegativeInt(obj, "activeRuns"),
            OptionalNonNegativeInt(obj, "oldestQueuedAgeSeconds"),
            OptionalBool(obj, "stuck"),
            stuckRuns);
    }

    private static TicketLeaseReport ParseTicketLease(JsonElement obj)
    {
        IReadOnlyList<CheckProblem> mismatches = Array.Empty<CheckProblem>();
        if (obj.TryGetProperty("mismatches", out var mmEl)
            && mmEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            mismatches = ParseProblemList(mmEl, "ticketLease.mismatches", MaxMismatches);
        return new TicketLeaseReport(OptionalBool(obj, "ok"), mismatches);
    }

    private static List<CheckProblem> ParseProblemList(JsonElement el, string name, int max)
    {
        if (el.ValueKind != JsonValueKind.Array)
            throw new ArgumentException($"{name} must be an array");
        if (el.GetArrayLength() > max)
            throw new ArgumentException($"{name} may contain at most {max} entries");
        var list = new List<CheckProblem>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"{name} entries must be objects");
            var kind = OptionalString(item, "kind");
            if (string.IsNullOrWhiteSpace(kind))
                throw new ArgumentException($"{name}[].kind must be a non-empty string");
            list.Add(new CheckProblem(kind, OptionalString(item, "detail") ?? ""));
        }
        return list;
    }

    private static string[] ParseStringArray(JsonElement el, string name, int max)
    {
        if (el.ValueKind != JsonValueKind.Array)
            throw new ArgumentException($"{name} must be an array");
        if (el.GetArrayLength() > max)
            throw new ArgumentException($"{name} may contain at most {max} entries");
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"{name} entries must be strings");
            list.Add(item.GetString() ?? "");
        }
        return list.ToArray();
    }

    private static bool TryObject(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        if (!obj.TryGetProperty(name, out var el)
            || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return false;
        if (el.ValueKind != JsonValueKind.Object)
            throw new ArgumentException($"{name} must be an object");
        value = el;
        return true;
    }

    private static bool TryArray(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        if (!obj.TryGetProperty(name, out var el)
            || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return false;
        if (el.ValueKind != JsonValueKind.Array)
            throw new ArgumentException($"{name} must be an array");
        value = el;
        return true;
    }

    private static string? OptionalString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)
            || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (el.ValueKind != JsonValueKind.String)
            throw new ArgumentException($"{name} must be a string");
        return el.GetString();
    }

    private static bool? OptionalBool(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)
            || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (el.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException($"{name} must be a boolean");
        return el.ValueKind == JsonValueKind.True;
    }

    private static int? OptionalNonNegativeInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)
            || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var value) || value < 0)
            throw new ArgumentException($"{name} must be a non-negative integer");
        return value;
    }

    private static string RequiredId(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty("id", out var el)
            || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw new ArgumentException($"{name} is required");
        if (el.ValueKind == JsonValueKind.String)
        {
            var text = el.GetString();
            if (string.IsNullOrWhiteSpace(text))
                throw new ArgumentException($"{name} must be non-empty");
            return text;
        }
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var number))
            return number.ToString(CultureInfo.InvariantCulture);
        throw new ArgumentException($"{name} must be a string or integer");
    }

    private static string Iso(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
            .ToString("O", CultureInfo.InvariantCulture);

    private sealed record CheckProblem(string Kind, string Detail);
    private sealed record StuckRun(string Id, string Sha, int? AgeSeconds, string Status);
    private sealed record RunnerReport(bool? Online, int? SelfHostedCount, int? OnlineCount,
        IReadOnlyList<string> Offline, string? Detail);
    private sealed record DeployQueueReport(int? ActiveRuns, int? OldestQueuedAgeSeconds,
        bool? Stuck, IReadOnlyList<StuckRun> StuckRuns);
    private sealed record TicketLeaseReport(bool? Ok, IReadOnlyList<CheckProblem> Mismatches);
    private sealed record ParsedReport(string Source, long ReportedAt, RunnerReport? Runner,
        DeployQueueReport? DeployQueue, TicketLeaseReport? TicketLease,
        IReadOnlyList<CheckProblem> Problems, string RawPayload);
}
