using System.Text.Json;

namespace AgentHQ.Models;

/// <summary>Classification of a `derived_projection` envelope before hub comparison (§E.5
/// step 3). Version 1 readers must not guess at another contract version's shape.</summary>
public enum ProjectionEnvelopeKind
{
    Missing,
    ContractMismatch,
    Malformed,
    Valid
}

/// <summary>The hub-read parse result. <see cref="RawProjection"/> is a held clone for the
/// wire (snake_case engine keys and explicit nulls intact); <see cref="Projection"/> is the
/// typed block used by the pure comparison.</summary>
public sealed record ParsedProjectionEnvelope(
    ProjectionEnvelopeKind Kind,
    EnginePlanProjection? Projection,
    JsonElement? RawProjection,
    string Error);

/// <summary>Strict v1 per-plan projection shape validation at the hub boundary (§A.3/§E.6).
/// Mirrors the spoke runner's validation (the transport slice validates before caching, so
/// this is defense in depth for corrupt rows / future dialects); unknown additive keys are
/// tolerated and explicit nulls remain in the raw block.</summary>
public static class ProjectionV1Validator
{
    private static readonly HashSet<string> StageValues = new(StringComparer.Ordinal)
    {
        "none", "started", "reviewed", "implemented", "verified", "landed", "deployed",
        "archived", "archived-incomplete", "abandoned", "ledger-invalid", "error"
    };

    private static readonly HashSet<string> DisplayValues = new(StringComparer.Ordinal)
    {
        "fixing", "blocked", "deferred", "verifying (repair)", "verifying", "implementing"
    };

    private static readonly HashSet<string> FreshnessValues = new(StringComparer.Ordinal)
    {
        "fresh", "stale", "unknown"
    };

    private static readonly HashSet<string> WaitKinds = new(StringComparer.Ordinal) { "blocked", "deferred" };

    private static readonly HashSet<string> WaitStates = new(StringComparer.Ordinal)
    {
        "waiting", "open", "closed", "terminal", "overdue", "missing", "repair", "hold",
        "proceed", "deferred"
    };

    private static readonly HashSet<string> WaitLinkTypes = new(StringComparer.Ordinal)
    {
        "decision", "outstanding", "dependsOn", "external", ""
    };

    private static readonly HashSet<string> DeployFactKinds = new(StringComparer.Ordinal)
    {
        "deploy-run", "deploy-no-run"
    };

    private static readonly HashSet<string> DeployFactStates = new(StringComparer.Ordinal)
    {
        "green", "undeployable-by-design", "partial", "red", "no-run"
    };

    private static readonly HashSet<string> DeploySources = new(StringComparer.Ordinal)
    {
        "deploy-workflow", "land"
    };

    private static readonly HashSet<string> DeployClassifications = new(StringComparer.Ordinal)
    {
        "deployable", "undeployable-by-design", "docs-only", ""
    };

    private static readonly HashSet<string> PlanIdSources = new(StringComparer.Ordinal)
    {
        "header", "stem", ""
    };

    /// <summary>Parse and validate one Agent HQ envelope (`contractVersion` + engine block).
    /// Missing/empty means no derived row; a non-v1 integer contract version is
    /// contract-mismatch; every other structural failure is malformed.</summary>
    public static ParsedProjectionEnvelope Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new ParsedProjectionEnvelope(ProjectionEnvelopeKind.Missing, null, null,
                "derived projection is empty");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return new ParsedProjectionEnvelope(ProjectionEnvelopeKind.Malformed, null, null,
                "projection-envelope-not-json: " + ex.Message);
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new ParsedProjectionEnvelope(ProjectionEnvelopeKind.Malformed, null, null,
                    "projection-envelope-root-not-object");
            if (!root.TryGetProperty("contractVersion", out var versionElement)
                || versionElement.ValueKind != JsonValueKind.Number
                || !versionElement.TryGetInt32(out var contractVersion))
                return new ParsedProjectionEnvelope(ProjectionEnvelopeKind.Malformed, null, null,
                    "projection-envelope-contractVersion-missing-or-not-integer");
            if (contractVersion != 1)
                return new ParsedProjectionEnvelope(ProjectionEnvelopeKind.ContractMismatch, null, null,
                    $"projection-envelope-contractVersion-{contractVersion}-unsupported");
            if (!root.TryGetProperty("projection", out var projectionElement)
                || projectionElement.ValueKind != JsonValueKind.Object)
                return new ParsedProjectionEnvelope(ProjectionEnvelopeKind.Malformed, null, null,
                    "projection-envelope-projection-missing-or-not-object");

            var error = ValidatePlanProjection(projectionElement);
            if (error.Length > 0)
                return new ParsedProjectionEnvelope(ProjectionEnvelopeKind.Malformed, null, null,
                    "invalid-engine-schema: " + error);

            try
            {
                var typed = JsonSerializer.Deserialize<EnginePlanProjection>(
                    projectionElement.GetRawText(), ProjectionJson.Options);
                if (typed is null)
                    return new ParsedProjectionEnvelope(ProjectionEnvelopeKind.Malformed, null, null,
                        "projection-envelope-projection-unreadable");
                return new ParsedProjectionEnvelope(ProjectionEnvelopeKind.Valid, typed,
                    projectionElement.Clone(), "");
            }
            catch (JsonException ex)
            {
                return new ParsedProjectionEnvelope(ProjectionEnvelopeKind.Malformed, null, null,
                    "projection-envelope-projection-unreadable: " + ex.Message);
            }
        }
    }

    private static string ValidatePlanProjection(JsonElement projection)
    {
        var shape = new Shape();
        var stage = shape.String(projection, "stage", "projection");
        var display = shape.NullableString(projection, "display", "projection");
        shape.Bool(projection, "fixing", "projection");
        ValidateNullableWait(shape, projection, "waiting", "projection");
        ValidateWaitArray(shape, projection, "waits", "projection");
        ValidateWaitArray(shape, projection, "stale_waits", "projection");
        ValidateOverlays(shape, shape.Object(projection, "overlays", "projection"), "projection.overlays");
        shape.Bool(projection, "terminal", "projection");
        shape.Bool(projection, "done", "projection");
        shape.Bool(projection, "abandoned", "projection");
        shape.Bool(projection, "legacy_terminal", "projection");
        var deployFact = shape.NullableObject(projection, "deploy_fact", "projection");
        if (deployFact is not null) ValidateDeployFact(shape, deployFact.Value, "projection.deploy_fact");
        shape.Bool(projection, "archived", "projection");
        shape.String(projection, "plan_id", "projection");
        shape.String(projection, "plan_file", "projection");
        var planIdSource = shape.String(projection, "plan_id_source", "projection");
        ValidateLedgerErrors(shape, projection, "projection.ledger_errors");
        ValidateStringArray(shape, projection, "missing_metadata", "projection.missing_metadata");
        var freshness = shape.String(projection, "freshness", "projection");
        shape.String(projection, "at", "projection");
        var main = shape.String(projection, "main", "projection");
        shape.String(projection, "error", "projection");
        if (!shape.Ok) return shape.Error;
        if (!StageValues.Contains(stage))
            return $"projection.stage '{stage}' is not a v1 stage";
        if (display is not null && !DisplayValues.Contains(display))
            return $"projection.display '{display}' is not a v1 display";
        if (!FreshnessValues.Contains(freshness))
            return $"projection.freshness '{freshness}' is not v1";
        if (!PlanIdSources.Contains(planIdSource))
            return $"projection.plan_id_source '{planIdSource}' is not v1";
        if (!IsFullSha(main))
            return "projection.main is not a 40-hex sha";
        return "";
    }

    private static void ValidateNullableWait(Shape shape, JsonElement parent, string name, string context)
    {
        var wait = shape.NullableObject(parent, name, context);
        if (wait is not null) ValidateWait(shape, wait.Value, $"{context}.{name}");
    }

    private static void ValidateWaitArray(Shape shape, JsonElement parent, string name, string context)
    {
        var array = shape.Array(parent, name, context);
        if (!shape.Ok) return;
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            index++;
            ValidateWait(shape, item, $"{context}.{name}[{index}]");
            if (!shape.Ok) return;
        }
    }

    private static void ValidateWait(Shape shape, JsonElement wait, string context)
    {
        if (!shape.EnsureObject(wait, context)) return;
        var kind = shape.String(wait, "kind", context);
        var state = shape.String(wait, "state", context);
        var linkType = shape.String(wait, "link_type", context);
        shape.String(wait, "link", context);
        shape.String(wait, "reason", context);
        shape.String(wait, "owner", context);
        shape.String(wait, "deadline", context);
        shape.String(wait, "recheck", context);
        shape.Bool(wait, "overdue", context);
        shape.Bool(wait, "resolved", context);
        shape.Bool(wait, "repair_allowed", context);
        shape.String(wait, "detail", context);
        shape.String(wait, "resolver", context);
        if (!shape.Ok) return;
        if (!WaitKinds.Contains(kind))
            shape.Fail($"{context}.kind '{kind}' is not blocked/deferred");
        else if (!WaitStates.Contains(state))
            shape.Fail($"{context}.state '{state}' is not a v1 wait state");
        else if (!WaitLinkTypes.Contains(linkType))
            shape.Fail($"{context}.link_type '{linkType}' is not a v1 link type");
    }

    private static void ValidateOverlays(Shape shape, JsonElement overlays, string context)
    {
        if (!shape.Ok) return;
        if (!shape.EnsureObject(overlays, context)) return;
        shape.Bool(overlays, "implementing", context);
        shape.Bool(overlays, "verifying", context);
        shape.Bool(overlays, "repair", context);
        shape.Bool(overlays, "fixing", context);
        ValidateNullableWait(shape, overlays, "wait", context);
        var markers = shape.Object(overlays, "markers", context);
        shape.NullableString(markers, "implementation-started", context + ".markers");
        shape.NullableString(markers, "verification-started", context + ".markers");
    }

    private static void ValidateDeployFact(Shape shape, JsonElement fact, string context)
    {
        var kind = shape.String(fact, "kind", context);
        var state = shape.String(fact, "state", context);
        shape.String(fact, "head", context);
        shape.String(fact, "run", context);
        shape.String(fact, "base", context);
        var source = shape.String(fact, "source", context);
        shape.String(fact, "at", context);
        var classification = shape.String(fact, "classification", context);
        shape.String(fact, "verdict", context);
        if (!shape.Ok) return;
        if (!DeployFactKinds.Contains(kind))
            shape.Fail($"{context}.kind '{kind}' is not v1");
        else if (!DeployFactStates.Contains(state))
            shape.Fail($"{context}.state '{state}' is not v1");
        else if (!DeploySources.Contains(source))
            shape.Fail($"{context}.source '{source}' is not v1");
        else if (!DeployClassifications.Contains(classification))
            shape.Fail($"{context}.classification '{classification}' is not v1");
    }

    private static void ValidateLedgerErrors(Shape shape, JsonElement parent, string context)
    {
        var array = shape.Array(parent, "ledger_errors", context);
        if (!shape.Ok) return;
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            index++;
            var itemContext = $"{context}[{index}]";
            if (!shape.EnsureObject(item, itemContext)) return;
            shape.Int(item, "line", itemContext);
            shape.String(item, "message", itemContext);
            if (!shape.Ok) return;
        }
    }

    private static void ValidateStringArray(Shape shape, JsonElement parent, string name, string context)
    {
        var array = shape.Array(parent, name, context);
        if (!shape.Ok) return;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                shape.Fail($"{context} entries must be strings");
                return;
            }
        }
    }

    private static bool IsFullSha(string value)
    {
        if (value.Length != 40) return false;
        foreach (var c in value)
            if (!Uri.IsHexDigit(c)) return false;
        return true;
    }

    /// <summary>Small first-error JSON shape checker; methods no-op after an error.</summary>
    private sealed class Shape
    {
        public string Error { get; private set; } = "";
        public bool Ok => Error.Length == 0;

        public void Fail(string message)
        {
            if (Error.Length == 0) Error = message;
        }

        public string String(JsonElement obj, string name, string context)
        {
            if (!Ok) return "";
            if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            {
                Fail($"{context}.{name}: missing or not a string");
                return "";
            }
            return value.GetString() ?? "";
        }

        public string? NullableString(JsonElement obj, string name, string context)
        {
            if (!Ok) return null;
            if (!obj.TryGetProperty(name, out var value))
            {
                Fail($"{context}.{name}: missing");
                return null;
            }
            if (value.ValueKind == JsonValueKind.Null) return null;
            if (value.ValueKind != JsonValueKind.String)
            {
                Fail($"{context}.{name}: not a string or null");
                return null;
            }
            return value.GetString() ?? "";
        }

        public bool Bool(JsonElement obj, string name, string context)
        {
            if (!Ok) return false;
            if (!obj.TryGetProperty(name, out var value)
                || (value.ValueKind != JsonValueKind.True && value.ValueKind != JsonValueKind.False))
            {
                Fail($"{context}.{name}: missing or not a boolean");
                return false;
            }
            return value.GetBoolean();
        }

        public long Int(JsonElement obj, string name, string context)
        {
            if (!Ok) return 0;
            if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number
                || !value.TryGetInt64(out var number))
            {
                Fail($"{context}.{name}: missing or not an integer");
                return 0;
            }
            return number;
        }

        public JsonElement Object(JsonElement obj, string name, string context)
        {
            if (!Ok) return default;
            if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object)
            {
                Fail($"{context}.{name}: missing or not an object");
                return default;
            }
            return value;
        }

        public JsonElement? NullableObject(JsonElement obj, string name, string context)
        {
            if (!Ok) return null;
            if (!obj.TryGetProperty(name, out var value))
            {
                Fail($"{context}.{name}: missing");
                return null;
            }
            if (value.ValueKind == JsonValueKind.Null) return null;
            if (value.ValueKind != JsonValueKind.Object)
            {
                Fail($"{context}.{name}: not an object or null");
                return null;
            }
            return value;
        }

        public JsonElement Array(JsonElement obj, string name, string context)
        {
            if (!Ok) return default;
            if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            {
                Fail($"{context}.{name}: missing or not an array");
                return default;
            }
            return value;
        }

        public bool EnsureObject(JsonElement value, string context)
        {
            if (!Ok) return false;
            if (value.ValueKind != JsonValueKind.Object)
            {
                Fail($"{context}: not an object");
                return false;
            }
            return true;
        }
    }
}
