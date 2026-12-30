using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Graph.CadBridge;

public static class CadBridgeConstants
{
    public const int ProtocolVersion = 1;
    public const string DefaultPipeName = "nvp-cad-bridge-v1";
    public const int MaxMessageBytes = 1024 * 1024;
    public const int DefaultConnectTimeoutMs = 2000;
    public const int DefaultRequestTimeoutMs = 3000;

    public const string MethodPing = "cad/ping";
    public const string MethodGetDocument = "cad/get_document";
    public const string MethodGetLayers = "cad/get_layers";
    public const string MethodGetSelection = "cad/get_selection";
    public const string MethodPreviewShow = "cad/preview_show";
    public const string MethodPreviewClear = "cad/preview_clear";
    public const string MethodGetBindings = "cad/get_bindings";
    public const string MethodPlanChanges = "cad/plan_changes";
    public const string MethodRequestApply = "cad/request_apply";
    public const string MethodPollEvents = "cad/events";
    public const string MethodLiveSync = "cad/live_sync";
    public const string MethodLiveSyncStatus = "cad/live_sync_status";
}

public static class CadBridgeErrorCodes
{
    public const string UnsupportedProtocol = "unsupported_protocol";
    public const string InvalidRequest = "invalid_request";
    public const string UnknownMethod = "unknown_method";
    public const string ReadOnlyViolation = "read_only_violation";
    public const string NoDocument = "no_document";
    public const string DocumentMismatch = "document_mismatch";
    public const string Timeout = "timeout";
    public const string Disconnected = "disconnected";
    public const string HostBusy = "host_busy";
    public const string ManualEditConflict = "manual_edit_conflict";
    public const string DuplicateRequest = "duplicate_request";
    public const string PendingRequestExists = "pending_request_exists";
    public const string NoPendingRequest = "no_pending_request";
    public const string TransactionFailed = "transaction_failed";
    public const string CapabilityUnavailable = "capability_unavailable";
    public const string LiveSyncForbidden = "live_sync_forbidden";
    public const string LiveSyncDisabled = "live_sync_disabled";
    public const string InternalError = "internal_error";
}

public sealed class CadBridgeException : Exception
{
    public string Code { get; }

    public CadBridgeException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }
}

public sealed record CadBridgeError(string Code, string Message);

public sealed record CadBridgeRequest(
    int ProtocolVersion,
    string Id,
    string Method,
    JsonElement? Params = null);

public sealed record CadBridgeResponse(
    int ProtocolVersion,
    string Id,
    bool Ok,
    JsonElement? Result = null,
    CadBridgeError? Error = null);

public sealed record CadPoint2(double X, double Y);
public sealed record CadPoint3(double X, double Y, double Z);
public sealed record CadBimMetadata(string Category, string Mark, string Material, string Level);

public sealed record CadDocumentInfo(
    string DocumentId,
    string Name,
    bool IsNamedDrawing,
    bool ReadOnly,
    int LayerCount,
    int ModelEntityCount,
    int SelectionCount,
    string? HostVersion = null);

public sealed record CadLayerInfo(
    string Name,
    bool IsOff,
    bool IsFrozen,
    bool IsLocked,
    int ColorIndex);

public sealed record CadEntitySnapshot(
    string Handle,
    string Type,
    string Layer,
    int ColorIndex,
    double? Length,
    double? Area,
    bool? Closed,
    CadPoint2? Start = null,
    CadPoint2? End = null,
    CadPoint2? Center = null,
    double? Radius = null,
    double? StartAngleDeg = null,
    double? EndAngleDeg = null,
    IReadOnlyList<CadPoint2>? Points = null,
    CadPoint3? Start3 = null,
    CadPoint3? End3 = null,
    IReadOnlyList<CadPoint3>? Points3 = null,
    CadPoint3? BoundsMin = null,
    CadPoint3? BoundsMax = null,
    double? Volume = null,
    CadBimMetadata? Bim = null);

public sealed record CadLayerSummary(
    string Layer,
    int EntityCount,
    double TotalLength,
    double TotalArea);

public sealed record CadSelectionSnapshot(
    string DocumentId,
    string DocumentName,
    DateTimeOffset CapturedAtUtc,
    string Scope,
    IReadOnlyList<CadEntitySnapshot> Entities,
    IReadOnlyList<CadLayerSummary> LayerSummaries,
    double TotalLength);

public sealed record CadPingInfo(
    int ProtocolVersion,
    bool ReadOnly,
    string Host,
    string? BoundDocumentId,
    CadDocumentInfo? ActiveDocument);

public sealed record CadDocumentRequestParams(string? ExpectedDocumentId = null);

public sealed record CadSelectionRequestParams(
    string? ExpectedDocumentId = null,
    bool IncludeModelWhenEmpty = false);

public sealed record CadPreviewEntity(
    string Type,
    CadPoint2? Start = null,
    CadPoint2? End = null,
    CadPoint2? Center = null,
    double? Radius = null,
    double? StartAngleDeg = null,
    double? EndAngleDeg = null,
    IReadOnlyList<CadPoint2>? Points = null,
    bool Closed = false,
    CadPoint3? Start3 = null,
    CadPoint3? End3 = null,
    IReadOnlyList<CadPoint3>? Points3 = null,
    CadPoint3? Origin3 = null,
    double? Width = null,
    double? Depth = null,
    double? Height = null,
    double? Elevation = null,
    string? Text = null,
    double? TextHeight = null,
    double? RotationDeg = null,
    double? DimOffset = null,
    string? Pattern = null,
    double? PatternScale = null,
    string? BlockName = null,
    CadPoint3? BoundsMin3 = null,
    CadPoint3? BoundsMax3 = null,
    CadSyncEntity? SolidRecipe = null);

public sealed record CadPreviewShowParams(
    string? ExpectedDocumentId,
    IReadOnlyList<CadPreviewEntity> Entities,
    int ColorIndex = 4,
    int LeaseMs = 0);

public sealed record CadPreviewStatus(
    string DocumentId,
    bool Active,
    int EntityCount,
    int Generation,
    int ModelEntityCount,
    int DbMod);

public static class CadBridgeMetrics
{
    public static IReadOnlyList<CadLayerSummary> SummarizeByLayer(IEnumerable<CadEntitySnapshot> entities)
    {
        return entities
            .GroupBy(e => e.Layer, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new CadLayerSummary(
                Layer: g.First().Layer,
                EntityCount: g.Count(),
                TotalLength: g.Sum(e => e.Length ?? 0.0),
                TotalArea: g.Sum(e => e.Area ?? 0.0)))
            .ToArray();
    }

    public static double SumLength(IEnumerable<CadEntitySnapshot> entities) =>
        entities.Sum(e => e.Length ?? 0.0);
}

public interface ICadReadAdapter
{
    CadPingInfo Ping();
    CadDocumentInfo GetDocument(string? expectedDocumentId);
    IReadOnlyList<CadLayerInfo> GetLayers(string? expectedDocumentId);
    CadSelectionSnapshot GetSelection(string? expectedDocumentId, bool includeModelWhenEmpty);
}

public interface ICadPreviewAdapter
{
    CadPreviewStatus ShowPreview(string? expectedDocumentId, IReadOnlyList<CadPreviewEntity> entities, int colorIndex, int leaseMs = 0);
    CadPreviewStatus ClearPreview(string? expectedDocumentId);
    void ClearAllOnDisconnect();
}

public interface ICadSyncAdapter
{
    CadBindingStoreState GetBindings(string? expectedDocumentId);
    CadChangePlan PlanChanges(string? expectedDocumentId, string graphKey, long graphRevision, IReadOnlyList<CadSyncEntity> entities);
    CadApplyRequestStatus RequestApply(string? expectedDocumentId, string requestId, string graphKey, long graphRevision, IReadOnlyList<CadSyncEntity> entities, bool overwriteConflicts = false);
}
