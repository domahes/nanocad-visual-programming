using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Graph.CadBridge;

public static class CadEventKinds
{
    public const string DocumentActivated = "document_activated";
    public const string DocumentClosing = "document_closing";
    public const string SelectionChanged = "selection_changed";
    public const string EntityModified = "entity_modified";
    public const string EntityErased = "entity_erased";
    public const string CommandEnded = "command_ended";
}

public sealed record CadBridgeEvent(
    long Sequence,
    string Kind,
    string DocumentId,
    string DocumentName,
    DateTimeOffset TimestampUtc,
    IReadOnlyList<string>? Handles = null,
    string? CommandName = null,
    string? Summary = null);

public sealed record CadEventsRequestParams(
    string? ExpectedDocumentId = null,
    long SinceSequence = 0,
    int MaxCount = 64,
    int WaitMs = 0);

public sealed record CadEventsBatch(
    string DocumentId,
    string DocumentName,
    long LatestSequence,
    bool Overflowed,
    IReadOnlyList<CadBridgeEvent> Events);

public interface ICadEventAdapter
{
    Task<CadEventsBatch> PollEventsAsync(
        string? expectedDocumentId,
        long sinceSequence,
        int maxCount,
        int waitMs,
        CancellationToken ct = default);
}

/// <summary>Thread-safe bounded ring buffer for coalesced CAD events with async long-poll notification.</summary>
public sealed class CadEventBuffer
{
    private readonly object _sync = new();
    private readonly int _capacity;
    private readonly Queue<CadBridgeEvent> _items;
    private long _sequence;
    private long _oldestSequence = 1;
    private TaskCompletionSource<bool> _signal = NewSignal();

    public long LatestSequence
    {
        get { lock (_sync) return _sequence; }
    }

    public CadEventBuffer(int capacity = 256)
    {
        _capacity = Math.Max(16, capacity);
        _items = new Queue<CadBridgeEvent>(_capacity);
    }

    public CadBridgeEvent Publish(
        string kind,
        string documentId,
        string documentName,
        IReadOnlyList<string>? handles = null,
        string? commandName = null,
        string? summary = null)
    {
        TaskCompletionSource<bool> toRelease;
        CadBridgeEvent ev;
        lock (_sync)
        {
            _sequence++;
            ev = new CadBridgeEvent(
                _sequence,
                kind,
                documentId,
                documentName,
                DateTimeOffset.UtcNow,
                handles is { Count: > 0 } ? handles.ToArray() : null,
                commandName,
                summary);
            if (_items.Count >= _capacity)
            {
                _items.Dequeue();
                _oldestSequence = _items.Count > 0 ? _items.Peek().Sequence : _sequence + 1;
            }
            else if (_items.Count == 0)
            {
                _oldestSequence = _sequence;
            }
            _items.Enqueue(ev);
            toRelease = _signal;
            _signal = NewSignal();
        }
        toRelease.TrySetResult(true);
        return ev;
    }

    public async Task WaitForNewAsync(long sinceSequence, int waitMs, CancellationToken ct = default)
    {
        int timeout = Math.Clamp(waitMs, 0, 2000);
        Task waitTask;
        lock (_sync)
        {
            if (_sequence > sinceSequence || timeout == 0) return;
            waitTask = _signal.Task;
        }
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delayTask = Task.Delay(timeout, delayCts.Token);
        var completed = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);
        if (completed == waitTask) delayCts.Cancel();
        ct.ThrowIfCancellationRequested();
    }

    public CadEventsBatch ReadSince(long sinceSequence, int maxCount, string documentId, string documentName)
    {
        int limit = Math.Clamp(maxCount, 1, 256);
        lock (_sync)
        {
            bool overflowed = sinceSequence > 0 && _items.Count > 0 && sinceSequence < _oldestSequence - 1;
            var list = new List<CadBridgeEvent>();
            foreach (var item in _items)
            {
                if (item.Sequence <= sinceSequence) continue;
                list.Add(item);
                if (list.Count >= limit) break;
            }
            return new CadEventsBatch(documentId, documentName, _sequence, overflowed, list);
        }
    }

    public void Clear()
    {
        TaskCompletionSource<bool> toRelease;
        lock (_sync)
        {
            _items.Clear();
            _oldestSequence = _sequence + 1;
            toRelease = _signal;
            _signal = NewSignal();
        }
        toRelease.TrySetResult(false);
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
