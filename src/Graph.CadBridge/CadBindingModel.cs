using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Graph.CadBridge;

public sealed record CadSyncEntity(
    string OutputId,
    string Type,
    string Layer,
    CadPoint2? Start = null,
    CadPoint2? End = null,
    CadPoint2? Center = null,
    double? Radius = null,
    double? StartAngleDeg = null,
    double? EndAngleDeg = null,
    IReadOnlyList<CadPoint2>? Points = null,
    bool Closed = false);

public sealed record CadObjectBinding(
    string GraphKey,
    string OutputId,
    string Handle,
    string EntityType,
    string GeometryHash,
    DateTimeOffset UpdatedAtUtc);

public sealed record CadApplyLogEntry(
    string RequestId,
    string GraphKey,
    DateTimeOffset AppliedAtUtc,
    int Created,
    int Updated,
    int Deleted,
    int Unchanged);

public sealed record CadBindingStoreState(
    int Version,
    List<CadObjectBinding> Bindings,
    List<string> AppliedRequestIds,
    List<CadApplyLogEntry> AuditLog)
{
    public const int CurrentVersion = 1;
    public const int MaxAuditEntries = 64;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static CadBindingStoreState Empty() =>
        new(CurrentVersion, new List<CadObjectBinding>(), new List<string>(), new List<CadApplyLogEntry>());

    public IReadOnlyList<string> ToChunks(int maxChunkLength = 200)
    {
        if (maxChunkLength < 32) maxChunkLength = 32;
        string json = JsonSerializer.Serialize(this, JsonOptions);
        var chunks = new List<string>((json.Length + maxChunkLength - 1) / maxChunkLength);
        for (int i = 0; i < json.Length; i += maxChunkLength)
            chunks.Add(json.Substring(i, Math.Min(maxChunkLength, json.Length - i)));
        return chunks;
    }

    public static CadBindingStoreState FromChunks(IEnumerable<string> chunks)
    {
        string json = string.Concat(chunks);
        if (string.IsNullOrWhiteSpace(json)) return Empty();
        var state = JsonSerializer.Deserialize<CadBindingStoreState>(json, JsonOptions);
        if (state == null || state.Version != CurrentVersion) return Empty();
        return new CadBindingStoreState(
            state.Version,
            state.Bindings ?? new List<CadObjectBinding>(),
            state.AppliedRequestIds ?? new List<string>(),
            state.AuditLog ?? new List<CadApplyLogEntry>());
    }
}

public sealed record CadPlannedChange(
    string OutputId,
    string Action,
    string? Handle,
    string EntityType,
    string? Reason = null,
    CadSyncEntity? Target = null);

public sealed record CadChangePlan(
    Guid PlanId,
    string DocumentId,
    string GraphKey,
    long GraphRevision,
    int CreateCount,
    int UpdateCount,
    int DeleteCount,
    int UnchangedCount,
    int ConflictCount,
    IReadOnlyList<CadPlannedChange> Changes,
    DateTimeOffset CreatedAtUtc);

public sealed record CadApplyRequestStatus(
    string RequestId,
    Guid PlanId,
    string DocumentId,
    string GraphKey,
    long GraphRevision,
    string Status,
    CadChangePlan? Plan,
    DateTimeOffset RequestedAtUtc,
    string? Message = null);

public sealed record CadApplyResult(
    string RequestId,
    string DocumentId,
    string GraphKey,
    string Status,
    int Created,
    int Updated,
    int Deleted,
    int Unchanged,
    int ConflictCount,
    int ModelEntityCount,
    IReadOnlyList<CadObjectBinding> Bindings,
    string? Message = null);

public sealed record CadPlanRequestParams(
    string? ExpectedDocumentId,
    string GraphKey,
    long GraphRevision,
    IReadOnlyList<CadSyncEntity> Entities);

public sealed record CadRequestApplyParams(
    string? ExpectedDocumentId,
    string RequestId,
    string GraphKey,
    long GraphRevision,
    IReadOnlyList<CadSyncEntity> Entities,
    bool OverwriteConflicts = false);

public static class CadGeometryFingerprint
{
    public static string Compute(CadSyncEntity e) => HashCanonical(
        e.Type,
        e.Layer,
        e.Start,
        e.End,
        e.Center,
        e.Radius,
        e.StartAngleDeg,
        e.EndAngleDeg,
        e.Points,
        e.Closed);

    public static string Compute(CadEntitySnapshot s) => HashCanonical(
        s.Type,
        s.Layer,
        s.Start,
        s.End,
        s.Center,
        s.Radius,
        s.StartAngleDeg,
        s.EndAngleDeg,
        s.Points,
        s.Closed ?? false);

    private static string HashCanonical(
        string type,
        string layer,
        CadPoint2? start,
        CadPoint2? end,
        CadPoint2? center,
        double? radius,
        double? startAngleDeg,
        double? endAngleDeg,
        IReadOnlyList<CadPoint2>? points,
        bool closed)
    {
        var sb = new StringBuilder(160);
        sb.Append(type).Append('|').Append(layer ?? "0");
        switch (type)
        {
            case "Line":
                AppendPt(sb, start);
                AppendPt(sb, end);
                break;
            case "Circle":
                AppendPt(sb, center);
                AppendNum(sb, radius);
                break;
            case "Arc":
                AppendPt(sb, center);
                AppendNum(sb, radius);
                AppendAngle(sb, startAngleDeg);
                AppendAngle(sb, endAngleDeg);
                break;
            case "Polyline":
                sb.Append('|').Append(closed ? '1' : '0');
                if (points != null)
                {
                    sb.Append('|').Append(points.Count);
                    foreach (var p in points) AppendPt(sb, p);
                }
                break;
        }
        using var sha = SHA256.Create();
        byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(digest).Substring(0, 16).ToLowerInvariant();
    }

    private static void AppendPt(StringBuilder sb, CadPoint2? p)
    {
        sb.Append('|');
        if (p == null) { sb.Append('-'); return; }
        sb.Append(Fmt(p.X)).Append(',').Append(Fmt(p.Y));
    }

    private static void AppendNum(StringBuilder sb, double? v)
    {
        sb.Append('|').Append(v.HasValue ? Fmt(v.Value) : "-");
    }

    private static void AppendAngle(StringBuilder sb, double? deg)
    {
        if (!deg.HasValue) { sb.Append("|-"); return; }
        double norm = deg.Value % 360.0;
        if (norm < 0) norm += 360.0;
        if (Math.Abs(norm - 360.0) < 1e-6) norm = 0.0;
        sb.Append('|').Append(Fmt(norm));
    }

    private static string Fmt(double v)
    {
        double rounded = Math.Round(v, 5, MidpointRounding.AwayFromZero);
        if (rounded == 0) rounded = 0; // normalize -0
        return rounded.ToString("0.#####", CultureInfo.InvariantCulture);
    }
}

public static class CadPlanEngine
{
    public static CadChangePlan BuildPlan(
        string documentId,
        string graphKey,
        long graphRevision,
        IReadOnlyList<CadSyncEntity> targets,
        IReadOnlyList<CadObjectBinding> existingBindings,
        IReadOnlyDictionary<string, CadEntitySnapshot> liveEntitiesByHandle)
    {
        var graphBindings = existingBindings
            .Where(b => string.Equals(b.GraphKey, graphKey, StringComparison.Ordinal))
            .ToDictionary(b => b.OutputId, StringComparer.Ordinal);
        var targetIds = new HashSet<string>(StringComparer.Ordinal);
        var changes = new List<CadPlannedChange>();

        int created = 0, updated = 0, deleted = 0, unchanged = 0, conflicts = 0;

        foreach (var target in targets)
        {
            targetIds.Add(target.OutputId);
            string targetHash = CadGeometryFingerprint.Compute(target);
            if (!graphBindings.TryGetValue(target.OutputId, out var binding))
            {
                changes.Add(new CadPlannedChange(target.OutputId, "create", null, target.Type, null, target));
                created++;
                continue;
            }

            if (!liveEntitiesByHandle.TryGetValue(binding.Handle, out var live))
            {
                // Object was manually deleted in CAD.
                changes.Add(new CadPlannedChange(target.OutputId, "conflict", binding.Handle, target.Type,
                    $"Связанный объект Handle={binding.Handle} был удалён вручную.", target));
                conflicts++;
                continue;
            }

            string liveHash = CadGeometryFingerprint.Compute(live);
            bool manuallyEdited = !string.Equals(liveHash, binding.GeometryHash, StringComparison.OrdinalIgnoreCase);
            bool matchesTarget = string.Equals(liveHash, targetHash, StringComparison.OrdinalIgnoreCase);

            if (matchesTarget)
            {
                changes.Add(new CadPlannedChange(target.OutputId, "unchanged", binding.Handle, target.Type, null, target));
                unchanged++;
            }
            else if (manuallyEdited)
            {
                changes.Add(new CadPlannedChange(target.OutputId, "conflict", binding.Handle, target.Type,
                    $"Связанный объект Handle={binding.Handle} был изменён вручную.", target));
                conflicts++;
            }
            else
            {
                changes.Add(new CadPlannedChange(target.OutputId, "update", binding.Handle, target.Type, null, target));
                updated++;
            }
        }

        foreach (var stale in graphBindings.Values)
        {
            if (targetIds.Contains(stale.OutputId)) continue;
            if (!liveEntitiesByHandle.TryGetValue(stale.Handle, out var live))
            {
                // Already deleted manually — clean up stale binding without failing.
                changes.Add(new CadPlannedChange(stale.OutputId, "delete", stale.Handle, stale.EntityType,
                    "Связанный объект уже отсутствует (очистка привязки).", null));
                deleted++;
                continue;
            }
            string liveHash = CadGeometryFingerprint.Compute(live);
            if (!string.Equals(liveHash, stale.GeometryHash, StringComparison.OrdinalIgnoreCase))
            {
                changes.Add(new CadPlannedChange(stale.OutputId, "conflict", stale.Handle, stale.EntityType,
                    $"Удаляемый объект Handle={stale.Handle} был изменён вручную.", null));
                conflicts++;
            }
            else
            {
                changes.Add(new CadPlannedChange(stale.OutputId, "delete", stale.Handle, stale.EntityType, null, null));
                deleted++;
            }
        }

        return new CadChangePlan(
            Guid.NewGuid(),
            documentId,
            graphKey,
            graphRevision,
            created,
            updated,
            deleted,
            unchanged,
            conflicts,
            changes,
            DateTimeOffset.UtcNow);
    }
}
