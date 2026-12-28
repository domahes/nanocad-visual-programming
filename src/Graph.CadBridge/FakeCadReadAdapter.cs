using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Graph.CadBridge;

/// <summary>Headless read-only CAD adapter for testing Named Pipes contracts without nanoCAD.</summary>
public sealed class FakeCadReadAdapter : ICadReadAdapter, ICadPreviewAdapter
{
    private sealed class FakeDoc
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public bool IsNamedDrawing { get; init; }
        public List<CadLayerInfo> Layers { get; init; } = new();
        public List<CadEntitySnapshot> ModelEntities { get; init; } = new();
        public HashSet<string> SelectionHandles { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, FakeDoc> _docs = new(StringComparer.Ordinal);
    private string? _activeDocId;
    private string? _boundDocId;
    private int _delayMs;
    private string? _previewDocId;
    private List<CadPreviewEntity> _previewEntities = new();
    private int _previewGeneration;
    private Timer? _previewTimer;
    public int DbMod { get; private set; }
    public bool HasActivePreview { get { lock (_sync) return _previewEntities.Count > 0; } }

    public string HostName { get; set; } = "FakeCadHost/0.5A";

    public int SimulatedDelayMs
    {
        get { lock (_sync) return _delayMs; }
        set { lock (_sync) _delayMs = value; }
    }

    public string? BoundDocumentId
    {
        get { lock (_sync) return _boundDocId; }
        set { lock (_sync) _boundDocId = value; }
    }

    public void AddDocument(
        string documentId,
        string name,
        IEnumerable<CadLayerInfo> layers,
        IEnumerable<CadEntitySnapshot> modelEntities,
        IEnumerable<string>? selectionHandles = null,
        bool isNamedDrawing = true,
        bool makeActive = false,
        bool bind = false)
    {
        lock (_sync)
        {
            var doc = new FakeDoc
            {
                Id = documentId,
                Name = name,
                IsNamedDrawing = isNamedDrawing,
                Layers = layers.ToList(),
                ModelEntities = modelEntities.ToList(),
                SelectionHandles = new HashSet<string>(selectionHandles ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase)
            };
            _docs[documentId] = doc;
            if (makeActive || _activeDocId == null) _activeDocId = documentId;
            if (bind) _boundDocId = documentId;
        }
    }

    public void SwitchDocument(string? nextDocumentId)
    {
        lock (_sync)
        {
            if (nextDocumentId != null && !_docs.ContainsKey(nextDocumentId))
                throw new ArgumentException($"Unknown fake document '{nextDocumentId}'.", nameof(nextDocumentId));
            if (!string.Equals(_activeDocId, nextDocumentId, StringComparison.Ordinal))
                ClearPreviewInternal();
            _activeDocId = nextDocumentId;
        }
    }

    public void SetSelection(string documentId, IEnumerable<string> handles)
    {
        lock (_sync)
        {
            if (!_docs.TryGetValue(documentId, out var doc))
                throw new ArgumentException($"Unknown fake document '{documentId}'.", nameof(documentId));
            doc.SelectionHandles.Clear();
            foreach (var h in handles) doc.SelectionHandles.Add(h);
        }
    }

    public CadPingInfo Ping()
    {
        ApplyDelay();
        lock (_sync)
        {
            CadDocumentInfo? active = _activeDocId != null && _docs.TryGetValue(_activeDocId, out var doc)
                ? ToDocInfo(doc)
                : null;
            return new CadPingInfo(CadBridgeConstants.ProtocolVersion, true, HostName, _boundDocId, active);
        }
    }

    public CadDocumentInfo GetDocument(string? expectedDocumentId)
    {
        ApplyDelay();
        lock (_sync) return ToDocInfo(ResolveDocument(expectedDocumentId));
    }

    public IReadOnlyList<CadLayerInfo> GetLayers(string? expectedDocumentId)
    {
        ApplyDelay();
        lock (_sync) return ResolveDocument(expectedDocumentId).Layers.ToArray();
    }

    public CadSelectionSnapshot GetSelection(string? expectedDocumentId, bool includeModelWhenEmpty)
    {
        ApplyDelay();
        lock (_sync)
        {
            var doc = ResolveDocument(expectedDocumentId);
            IReadOnlyList<CadEntitySnapshot> entities;
            string scope;
            if (doc.SelectionHandles.Count > 0)
            {
                entities = doc.ModelEntities.Where(e => doc.SelectionHandles.Contains(e.Handle)).ToArray();
                scope = "selection";
            }
            else if (includeModelWhenEmpty)
            {
                entities = doc.ModelEntities.ToArray();
                scope = "model";
            }
            else
            {
                entities = Array.Empty<CadEntitySnapshot>();
                scope = "selection";
            }

            return new CadSelectionSnapshot(
                doc.Id,
                doc.Name,
                DateTimeOffset.UtcNow,
                scope,
                entities,
                CadBridgeMetrics.SummarizeByLayer(entities),
                CadBridgeMetrics.SumLength(entities));
        }
    }

    public CadPreviewStatus ShowPreview(string? expectedDocumentId, IReadOnlyList<CadPreviewEntity> entities, int colorIndex, int leaseMs = 0)
    {
        ApplyDelay();
        lock (_sync)
        {
            var doc = ResolveDocument(expectedDocumentId);
            ClearPreviewInternal();
            _previewDocId = doc.Id;
            _previewEntities = entities.ToList();
            _previewGeneration++;
            if (leaseMs > 0)
            {
                _previewTimer = new Timer(_ =>
                {
                    lock (_sync) ClearPreviewInternal();
                }, null, leaseMs, Timeout.Infinite);
            }
            return new CadPreviewStatus(doc.Id, _previewEntities.Count > 0, _previewEntities.Count, _previewGeneration, doc.ModelEntities.Count, DbMod);
        }
    }

    public CadPreviewStatus ClearPreview(string? expectedDocumentId)
    {
        ApplyDelay();
        lock (_sync)
        {
            var doc = ResolveDocument(expectedDocumentId);
            ClearPreviewInternal();
            return new CadPreviewStatus(doc.Id, false, 0, _previewGeneration, doc.ModelEntities.Count, DbMod);
        }
    }

    public void ClearAllOnDisconnect()
    {
        lock (_sync) ClearPreviewInternal();
    }

    private void ClearPreviewInternal()
    {
        _previewTimer?.Dispose();
        _previewTimer = null;
        _previewDocId = null;
        _previewEntities.Clear();
    }

    private FakeDoc ResolveDocument(string? expectedDocumentId)
    {
        if (_activeDocId == null || !_docs.TryGetValue(_activeDocId, out var doc))
            throw new CadBridgeException(CadBridgeErrorCodes.NoDocument, "No active document.");
        if (_boundDocId != null && !string.Equals(doc.Id, _boundDocId, StringComparison.Ordinal))
            throw new CadBridgeException(CadBridgeErrorCodes.DocumentMismatch,
                $"Active document '{doc.Id}' ({doc.Name}) does not match bound document '{_boundDocId}'.");
        if (!string.IsNullOrWhiteSpace(expectedDocumentId) &&
            !string.Equals(doc.Id, expectedDocumentId, StringComparison.Ordinal))
            throw new CadBridgeException(CadBridgeErrorCodes.DocumentMismatch,
                $"Active document '{doc.Id}' ({doc.Name}) does not match expected document '{expectedDocumentId}'.");
        return doc;
    }

    private CadDocumentInfo ToDocInfo(FakeDoc doc) => new(
        doc.Id,
        doc.Name,
        doc.IsNamedDrawing,
        true,
        doc.Layers.Count,
        doc.ModelEntities.Count,
        doc.SelectionHandles.Count,
        HostName);

    private void ApplyDelay()
    {
        int delay;
        lock (_sync) delay = _delayMs;
        if (delay > 0) Thread.Sleep(delay);
    }
}
