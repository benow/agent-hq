using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using Dapper;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// dashboard-reliability steps 1–4: the build monitor is read-only when read, emits each
/// problem once, closes ghost lease-release starts from snapshot evidence, and prunes the
/// build.problem event log to 48 h / 50 rows per fingerprint.
/// </summary>
public sealed class BuildReliabilityApp : AgentHQApp
{
    // These tests drive build ingest/status and reads directly; the ZCode/plan watchers add
    // nothing and cost inotify instances the full parallel suite is short of (lessons 2026-11-16).
    public BuildReliabilityApp() { StartWatchers = false; }
}

public class BuildReliabilityTests(BuildReliabilityApp app) : IClassFixture<BuildReliabilityApp>
{
    private static string Sfx() => Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public async Task Status_Read_Is_Side_Effect_Free_For_Open_Slow_Start()
    {
        var step = "poll-readonly-" + Sfx();
        var session = "poll-" + Sfx();
        for (var i = 0; i < 3; i++)
            await PostEvent(step, "end", "norm", durationMs: 1000);
        var oldTs = DateTimeOffset.UtcNow.AddSeconds(-300).ToUnixTimeMilliseconds();
        await PostEvent(step, "start", session, ts: oldTs);

        var store = app.Get<IBuildStore>();
        var fp = $"build/{step}/slow";
        var opened = (await store.ListProblemsAsync(openOnly: true)).Single(p => p.Fingerprint == fp);
        var seenAfterOpen = opened.Seen;
        var seq = await app.LastSeqAsync();

        // 10 status reads: the old StatusAsync path evaluated open slow steps and called
        // OpenProblemAsync on every poll (event append + seen increment + last_seen bump).
        for (var i = 0; i < 10; i++)
        {
            var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
            // The slow start is still current work; reading it must not touch the log.
            var current = status.GetProperty("currentStep");
            Assert.Equal(JsonValueKind.Object, current.ValueKind);
            Assert.Equal(step, current.GetProperty("step").GetString());
        }

        Assert.Equal(seq, await app.LastSeqAsync());
        var after = (await store.ListProblemsAsync(openOnly: true)).Single(p => p.Fingerprint == fp);
        Assert.Equal(seenAfterOpen, after.Seen);
        Assert.Equal(opened.LastSeen, after.LastSeen);

        await PostEvent(step, "end", session, durationMs: 1000);
    }

    [Fact]
    public async Task Repeated_Failure_Evaluations_Emit_One_Event_And_Still_Bump_Seen()
    {
        var step = "dedupe-fail-" + Sfx();
        var session = "dedupe-" + Sfx();
        var fp = $"build/{step}/failed";
        var seq = await app.LastSeqAsync();

        await PostEvent(step, "fail", session, durationMs: 10);
        await PostEvent(step, "fail", session, durationMs: 11);
        await PostEvent(step, "fail", session, durationMs: 12);

        var events = (await app.EventsSinceAsync(seq))
            .Where(e => e.Type == "build.problem"
                        && e.Payload.GetProperty("fingerprint").GetString() == fp)
            .ToList();
        Assert.Single(events);

        var row = (await app.Get<IBuildStore>().ListProblemsAsync(openOnly: true))
            .Single(p => p.Fingerprint == fp);
        Assert.Equal(3, row.Seen);
    }

    [Fact]
    public async Task Slow_Problem_Resolves_On_Close_And_Reopens_With_One_New_Event()
    {
        var step = "dedupe-slow-" + Sfx();
        var session = "slow-a-" + Sfx();
        var session2 = "slow-b-" + Sfx();
        var fp = $"build/{step}/slow";
        for (var i = 0; i < 3; i++)
            await PostEvent(step, "end", "norm", durationMs: 1000);
        var seq = await app.LastSeqAsync();

        var oldTs = DateTimeOffset.UtcNow.AddSeconds(-300).ToUnixTimeMilliseconds();
        await PostEvent(step, "start", session, ts: oldTs);
        Assert.Equal(1, await CountProblemEvents(seq, fp));
        var store = app.Get<IBuildStore>();

        // Another evaluation of the same open slow problem: seen increments, no new event.
        // (A trigger ingest on an unrelated step runs EvaluateOpenStepsAsync over all starts.)
        await PostEvent("trigger-" + Sfx(), "end", "norm", durationMs: 5);
        var seenDuring = (await store.ListProblemsAsync(openOnly: true)).Single(p => p.Fingerprint == fp).Seen;
        Assert.True(seenDuring >= 2, $"seen should increment on each evaluation, was {seenDuring}");
        Assert.Equal(1, await CountProblemEvents(seq, fp));

        // Closing the start resolves the in-progress slow problem.
        await PostEvent(step, "end", session, durationMs: 1000);
        Assert.DoesNotContain(await store.ListProblemsAsync(openOnly: true), p => p.Fingerprint == fp);

        // A fresh slow start (new session -> no earlier end keyed to it) re-opens it: exactly
        // one new build.problem event, so the pair is now 2.
        await PostEvent(step, "start", session2, ts: oldTs);
        Assert.Contains(await store.ListProblemsAsync(openOnly: true), p => p.Fingerprint == fp);
        Assert.Equal(2, await CountProblemEvents(seq, fp));

        await PostEvent(step, "end", session2, durationMs: 1000);
    }

    [Fact]
    public async Task Lease_Release_Closes_When_Snapshot_Shows_Resource_Empty_Or_Other_Holder()
    {
        var resource = "testdb-budget";
        var sessionA = "rel-a-" + Sfx();
        var sessionB = "rel-b-" + Sfx();

        // Release started while the snapshot still names this session as holder -> in flight.
        await PostSnapshotAsync((sessionA, resource));
        await PostEvent("lease-release", "start", sessionA, resource);
        var inFlight = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        Assert.Equal("lease-release", inFlight.GetProperty("currentStep").GetProperty("step").GetString());

        // Held by another session: the release is done for session A, so nothing is in
        // flight and currentStep reads idle.
        await PostSnapshotAsync((sessionB, resource));
        var heldByOther = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        Assert.Equal("idle", heldByOther.GetProperty("currentStep").GetString());

        // A release start for session B (the snapshot still names B as holder) is in flight,
        // then the empty snapshot closes it and currentStep reads idle again.
        await PostEvent("lease-release", "start", sessionB, resource);
        var bInFlight = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        Assert.Equal("lease-release", bInFlight.GetProperty("currentStep").GetProperty("step").GetString());
        await PostSnapshotAsync();
        var idle = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        Assert.Equal("idle", idle.GetProperty("currentStep").GetString());
    }

    [Fact]
    public async Task Prune_Bounds_Build_Problem_Events_To_48h_And_50_Per_Fingerprint()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var storm = $"build/retention-storm-{Sfx()}/slow";
        var fresh = $"build/retention-fresh-{Sfx()}/slow";
        var db = app.Get<AgentHqDb>();
        await using (var conn = db.Open())
        {
            for (var i = 0; i < 60; i++)
                await InsertEventAsync(conn, "build.problem", storm, now - i * 1000);
            for (var i = 0; i < 5; i++)
                await InsertEventAsync(conn, "build.problem", storm,
                    now - (long)TimeSpan.FromHours(49).TotalMilliseconds - i * 1000);
            for (var i = 0; i < 3; i++)
                await InsertEventAsync(conn, "build.problem", fresh, now - i * 1000);
            // A non-build event older than the cutoff must never be touched by this prune.
            await conn.ExecuteAsync(
                "INSERT INTO events (type, payload, at) VALUES ('plan.updated', @payload, @at)",
                new { payload = "{}", at = now - (long)TimeSpan.FromHours(100).TotalMilliseconds });
        }

        await PostSnapshotAsync(); // IngestSnapshotAsync runs PruneAsync

        await using (var conn = db.Open())
        {
            var stormRows = await conn.QueryAsync<long>(
                "SELECT at FROM events WHERE type = 'build.problem' AND json_extract(payload, '$.fingerprint') = @fp",
                new { fp = storm });
            Assert.Equal(50, stormRows.Count());
            var cutoff = now - 48L * 3600 * 1000;
            Assert.All(stormRows, at => Assert.True(at >= cutoff, $"storm row at {at} older than 48h"));

            var freshRows = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM events WHERE type = 'build.problem' AND json_extract(payload, '$.fingerprint') = @fp",
                new { fp = fresh });
            Assert.Equal(3, freshRows);

            var oldPlanEvent = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM events WHERE type = 'plan.updated' AND at = @at",
                new { at = now - (long)TimeSpan.FromHours(100).TotalMilliseconds });
            Assert.Equal(1, oldPlanEvent);
        }
    }

    [Fact]
    public async Task CurrentStep_Reads_Idle_With_Empty_Leases_For_Young_Lease_Release()
    {
        // V1: even far below the 90-minute cap, an open lease-release whose session no longer
        // holds the resource is not current work.
        var session = "rel-idle-" + Sfx();
        var resource = "tv";
        await PostSnapshotAsync((session, resource));
        await PostEvent("lease-release", "start", session, resource);
        await PostSnapshotAsync();
        var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        Assert.Equal("idle", status.GetProperty("currentStep").GetString());
    }

    private static async Task InsertEventAsync(System.Data.Common.DbConnection conn, string type,
        string fingerprint, long at)
    {
        var payload = JsonSerializer.Serialize(new { fingerprint, title = "t", detail = "d" });
        await conn.ExecuteAsync("INSERT INTO events (type, payload, at) VALUES (@type, @payload, @at)",
            new { type, payload, at });
    }

    private async Task<long> CountProblemEvents(long sinceSeq, string fingerprint) =>
        (await app.EventsSinceAsync(sinceSeq)).Count(e => e.Type == "build.problem"
            && e.Payload.GetProperty("fingerprint").GetString() == fingerprint);

    private async Task PostSnapshotAsync(params (string Session, string Resource)[] holders)
    {
        var leases = new Dictionary<string, object>();
        foreach (var id in BuildService.ResourceIds)
            leases[id] = new { holders = Array.Empty<object>() };
        foreach (var h in holders)
            leases[h.Resource] = new
            {
                holders = new[]
                {
                    new { session = h.Session, host = "test", pid = 1, pidAlive = true, acquiredAt = 1, units = 1 }
                }
            };
        var resp = await app.Client.PostAsJsonAsync("/build/snapshot",
            new { leases, stack = new { up = true, healthy = true, buildSha = "test" } });
        resp.EnsureSuccessStatusCode();
    }

    private async Task PostEvent(string step, string phase, string session, string? resource = null,
        long? ts = null, long? durationMs = null, bool skipped = false)
    {
        var payload = new Dictionary<string, object?>
        {
            ["step"] = step,
            ["phase"] = phase,
            ["session"] = session,
            ["host"] = "test",
            ["skipped"] = skipped
        };
        if (durationMs is not null) payload["durationMs"] = durationMs;
        if (!string.IsNullOrEmpty(resource)) payload["resource"] = resource;
        if (ts is not null) payload["ts"] = ts;
        var resp = await app.Client.PostAsJsonAsync("/build/events", payload);
        resp.EnsureSuccessStatusCode();
    }
}
