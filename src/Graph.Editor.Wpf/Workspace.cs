using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using Graph.Core;
using Graph.Editing;

namespace Graph.Editor.Wpf;

// View positions belong to the editor. Moving a node never invalidates a graph revision.
internal sealed class Workspace : IGraphSessionHost
{
    public const double Width = 212, Height = 122, Column = 292, Row = 184;
    private sealed record Frame(Dictionary<string, Point> Positions, int Serial,
        List<CanvasGroup>? Groups = null, List<CanvasNote>? Notes = null,
        HashSet<string>? HiddenPreviewNodes = null);
    private sealed record Step(Frame Before, Frame After, bool EditsGraph);

    private readonly List<Step> past = new();
    private readonly Stack<Step> future = new();
    private Frame frame;
    private int serial, saved;
    public GraphDocument Graph { get; }
    public IGraphModelAdapter? ModelAdapter { get; set; }
    public IReadOnlyList<AllowedMcpTool>? AllowedMcpTools { get; set; }
    public bool SessionAccessGranted { get; private set; }
    bool IGraphSessionHost.AccessGranted => SessionAccessGranted;
    public event Action? ExternalProposalReceived;
    public event Action? ExternalStateChanged;
    public IReadOnlyDictionary<string, Point> Positions => frame.Positions;
    public IReadOnlyList<CanvasGroup> Groups => (IReadOnlyList<CanvasGroup>?)frame.Groups ?? Array.Empty<CanvasGroup>();
    public IReadOnlyList<CanvasNote> Notes => (IReadOnlyList<CanvasNote>?)frame.Notes ?? Array.Empty<CanvasNote>();
    public IReadOnlySet<string> HiddenPreviewNodes => frame.HiddenPreviewNodes ?? new HashSet<string>(StringComparer.Ordinal);
    public bool CanUndo => past.Count != 0;
    public bool CanRedo => future.Count != 0;
    public bool Dirty => frame.Serial != saved;
    public PendingWorkspaceProposal? PendingProposal { get; private set; }
    public bool IsProposalStale => PendingProposal != null && PendingProposal.BaseRevision != Graph.Revision;
    public string? Source { get; private set; }
    public string? Project => Source != null && IsProject(Source) ? Source : null;
    public string Title => (Source == null ? "Новый граф" : Path.GetFileName(Source)) + (Dirty ? " *" : "");

    public Workspace(GraphDocument graph, string? source = null, Dictionary<string, Point>? positions = null,
        IEnumerable<CanvasGroup>? groups = null, IEnumerable<CanvasNote>? notes = null,
        IEnumerable<string>? hiddenPreviewNodes = null)
    {
        Graph = graph;
        Source = source;
        frame = new Frame(positions ?? Arrange(graph), 0,
            groups != null ? groups.ToList() : new List<CanvasGroup>(),
            notes != null ? notes.ToList() : new List<CanvasNote>(),
            new HashSet<string>(hiddenPreviewNodes ?? Array.Empty<string>(), StringComparer.Ordinal));
    }

    public GraphChangeSet Changes(params GraphCommand[] commands) => new(Graph.Id, Graph.Revision, commands);

    public void Apply(GraphChangeSet changes, Point? newPosition = null)
    {
        Graph.Apply(changes);
        var mapped = new Dictionary<string, Point>(frame.Positions);
        var hidden = new HashSet<string>(HiddenPreviewNodes, StringComparer.Ordinal);
        foreach (var command in changes.Commands)
        {
            if (command is RenameNode rename && rename.Id != rename.NewId)
            {
                if (mapped.Remove(rename.Id, out var pos)) mapped[rename.NewId] = pos;
                if (hidden.Remove(rename.Id)) hidden.Add(rename.NewId);
            }
        }
        var next = Graph.Nodes.ToDictionary(n => n.Id,
            n => mapped.TryGetValue(n.Id, out var p) ? p : newPosition ?? new Point());
        hidden.IntersectWith(next.Keys);
        Record(next, true, hidden: hidden);
    }

    public void SetPreviewVisible(string id, bool visible)
    {
        if (!Positions.ContainsKey(id)) return;
        var hidden = new HashSet<string>(HiddenPreviewNodes, StringComparer.Ordinal);
        bool changed = visible ? hidden.Remove(id) : hidden.Add(id);
        if (changed) Record(new Dictionary<string, Point>(frame.Positions), false, hidden: hidden);
    }

    public void Move(string id, Point to)
    {
        if (Positions[id] == to) return;
        Record(new Dictionary<string, Point>(frame.Positions) { [id] = to }, false);
    }

    public void Rearrange()
    {
        var next = Arrange(Graph);
        if (next.Any(kv => kv.Value != Positions[kv.Key])) Record(next, false);
    }

    public CanvasGroup AddGroup(string title, string colorHex, IEnumerable<string> nodeIds)
    {
        var ids = nodeIds.Where(Positions.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) throw new InvalidOperationException("Выберите хотя бы один узел для группы.");
        var group = new CanvasGroup("grp-" + Guid.NewGuid().ToString("N")[..8],
            string.IsNullOrWhiteSpace(title) ? "Группа" : title.Trim(),
            string.IsNullOrWhiteSpace(colorHex) ? "65B8FF" : colorHex.TrimStart('#'),
            ids);
        var nextGroups = (frame.Groups ?? new List<CanvasGroup>()).ToList();
        nextGroups.Add(group);
        Record(new Dictionary<string, Point>(frame.Positions), false, nextGroups, frame.Notes);
        return group;
    }

    public bool RemoveGroup(string id)
    {
        var existing = frame.Groups;
        if (existing == null || !existing.Any(g => g.Id == id)) return false;
        var nextGroups = existing.Where(g => g.Id != id).ToList();
        Record(new Dictionary<string, Point>(frame.Positions), false, nextGroups, frame.Notes);
        return true;
    }

    public CanvasNote AddNote(string text, Point position, double width = 220)
    {
        var note = new CanvasNote("note-" + Guid.NewGuid().ToString("N")[..8],
            string.IsNullOrWhiteSpace(text) ? "Заметка" : text.Trim(),
            position.X, position.Y, Math.Clamp(width, 120, 600));
        var nextNotes = (frame.Notes ?? new List<CanvasNote>()).ToList();
        nextNotes.Add(note);
        Record(new Dictionary<string, Point>(frame.Positions), false, frame.Groups, nextNotes);
        return note;
    }

    public bool RemoveNote(string id)
    {
        var existing = frame.Notes;
        if (existing == null || !existing.Any(n => n.Id == id)) return false;
        var nextNotes = existing.Where(n => n.Id != id).ToList();
        Record(new Dictionary<string, Point>(frame.Positions), false, frame.Groups, nextNotes);
        return true;
    }

    public void AlignNodes(IEnumerable<string> nodeIds, bool horizontal)
    {
        var ids = nodeIds.Where(Positions.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length < 2) return;
        var next = new Dictionary<string, Point>(frame.Positions);
        if (horizontal)
        {
            double anchorY = ids.Min(id => next[id].Y);
            foreach (string id in ids) next[id] = new Point(next[id].X, anchorY);
        }
        else
        {
            double anchorX = ids.Min(id => next[id].X);
            foreach (string id in ids) next[id] = new Point(anchorX, next[id].Y);
        }
        if (ids.Any(id => next[id] != frame.Positions[id]))
            Record(next, false);
    }

    public PendingWorkspaceProposal Propose(GraphChangeSet changes, string description)
    {
        var preview = Graph.Preview(changes);
        var comparison = GraphDiffBuilder.Compare(
            Graph.Nodes, Graph.Outputs, Graph.Result,
            preview.Nodes, preview.Outputs, preview.Result);
        var proposal = new PendingWorkspaceProposal(
            Guid.NewGuid(), Graph.Revision, description, changes, preview, comparison.Diff, comparison.Geometry);
        PendingProposal = proposal;
        return proposal;
    }

    public PendingWorkspaceProposal ProposeFromDescription(string description, IGraphModelAdapter? modelAdapter = null)
    {
        var generated = GraphAssistant.GenerateFromDescription(description, modelAdapter ?? ModelAdapter);
        return ProposeReplacement(generated.GraphJson, generated.Summary);
    }

    public void GrantSessionAccess() => SessionAccessGranted = true;
    public void RevokeSessionAccess() => SessionAccessGranted = false;

    public GraphSessionPingInfo Ping() => new(
        GraphSessionConstants.ProtocolVersion,
        SessionAccessGranted,
        SessionAccessGranted ? Graph.Id : null,
        SessionAccessGranted ? Graph.Revision : null,
        SessionAccessGranted ? Title : null,
        SessionAccessGranted && PendingProposal != null && !IsProposalStale);

    public GraphSnapshot GetSharedGraph()
    {
        EnsureSessionAccess();
        return new GraphSnapshot(Graph.Id, Source, Graph.Revision, Graph.Nodes, Graph.Outputs, Graph.Diagnostics);
    }

    public ProposalReport SubmitProposal(Guid documentId, long baseRevision, IReadOnlyList<GraphCommand> commands, string? description)
    {
        EnsureSessionAccess();
        if (documentId != Graph.Id)
            throw new GraphSessionException(GraphSessionErrorCodes.DocumentMismatch,
                $"Открыт другой документ ({Graph.Id}); ожидался {documentId}.");
        if (baseRevision != Graph.Revision)
            throw new GraphSessionException(GraphSessionErrorCodes.StaleRevision,
                $"Предложение устарело: базовая ревизия {baseRevision}, текущая {Graph.Revision}.");
        if (PendingProposal != null && !IsProposalStale)
            throw new GraphSessionException(GraphSessionErrorCodes.CompetingProposal,
                "В редакторе уже есть активное предложение на проверке.");
        var proposal = Propose(new GraphChangeSet(documentId, baseRevision, commands),
            string.IsNullOrWhiteSpace(description) ? "Предложение агента MCP" : description);
        ExternalProposalReceived?.Invoke();
        return ToProposalReport(proposal, "pending");
    }

    public ProposalReport CompareProposal(Guid proposalId)
    {
        EnsureSessionAccess();
        if (PendingProposal is not { } proposal || proposal.ProposalId != proposalId)
            throw new GraphSessionException(GraphSessionErrorCodes.MissingProposal,
                $"Предложение {proposalId} не найдено.");
        return ToProposalReport(proposal, IsProposalStale ? "stale" : "pending");
    }

    public ProposalReport RejectProposal(Guid proposalId)
    {
        EnsureSessionAccess();
        if (PendingProposal is not { } proposal || proposal.ProposalId != proposalId)
            throw new GraphSessionException(GraphSessionErrorCodes.MissingProposal,
                $"Предложение {proposalId} не найдено.");
        PendingProposal = null;
        ExternalStateChanged?.Invoke();
        return ToProposalReport(proposal, "rejected");
    }

    private void EnsureSessionAccess()
    {
        if (!SessionAccessGranted)
            throw new GraphSessionException(GraphSessionErrorCodes.AccessRevoked,
                "Доступ к общей сессии WPF закрыт пользователем.");
    }

    private ProposalReport ToProposalReport(PendingWorkspaceProposal proposal, string status)
    {
        var bounds = proposal.Geometry.BoundsAfter;
        string? graphJson = null;
        if (proposal.Preview.Error == null)
        {
            var nodes = proposal.Preview.Nodes.Select(n =>
            {
                var desc = NodeCatalog.Describe(n.Type);
                var obj = new Dictionary<string,object> { ["id"] = n.Id, ["type"] = n.Type };
                if (desc.HasNumericValue) obj["value"] = n.Value;
                else if (desc.HasBooleanValue) obj["value"] = n.BoolValue;
                else if (desc.HasStringValue) obj["value"] = n.StringValue;
                else if (ManualNodeSettings.IsManual(n.Type)) obj["manual"] = n.Manual ?? new ManualNodeSettings();
                else
                {
                    obj["inputs"] = n.Inputs;
                    if(n.Lacing != LacingMode.Auto) obj["lacing"] = LacingCodec.Format(n.Lacing);
                    if(n.InputLevels is { Count: > 0 } levels)
                    {
                        var map=new Dictionary<string,object>();
                        foreach(var (port,spec) in levels)
                            map[port]=new { level=spec.Level, keepListStructure=spec.KeepListStructure };
                        obj["inputLevels"]=map;
                    }
                }
                if(n.Frozen) obj["frozen"]=true;
                return obj;
            }).ToArray();
            graphJson = JsonSerializer.Serialize(
                new { version = 1, nodes, outputs = proposal.Preview.Outputs },
                new JsonSerializerOptions { WriteIndented = true });
        }
        return new ProposalReport(
            proposal.ProposalId,
            Graph.Id,
            proposal.BaseRevision,
            proposal.Preview.Error == null,
            proposal.Diff,
            bounds,
            proposal.Preview.Diagnostics,
            proposal.Geometry,
            status,
            proposal.Description,
            graphJson);
    }

    public PendingWorkspaceProposal ProposeFile(string path)
    {
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Ожидался граф JSON v1.");
        using var stream = File.OpenRead(path);
        if (stream.Length > GraphApplication.MaxFileBytes)
            throw new InvalidDataException("Файл графа больше 1 МиБ.");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        return ProposeReplacement(reader.ReadToEnd(), Path.GetFileName(path));
    }

    private PendingWorkspaceProposal ProposeReplacement(string json, string description)
    {
        var commands = GraphDiffBuilder.BuildReplaceGraphCommands(Graph, json);
        return Propose(Changes(commands.ToArray()), "Замена графа · " + description);
    }

    public void AcceptProposal()
    {
        if (PendingProposal is not { } proposal)
            throw new GraphException("Нет активного предложения.", "missing_proposal");
        if (IsProposalStale)
            throw new GraphException("Граф уже изменён. Обновите предложение.", "stale_revision");
        if (proposal.Preview.Error is { } err)
            throw new GraphException(err.Message, err.Code, err.NodeId, err.Port);

        Graph.Apply(proposal.ChangeSet);
        bool keepExisting = proposal.Diff.AddedNodes.Count == 0 && proposal.Diff.RemovedNodes.Count == 0;
        var next = keepExisting
            ? frame.Positions
            : Arrange(Graph);
        var hidden = new HashSet<string>(HiddenPreviewNodes, StringComparer.Ordinal);
        foreach (var cmd in proposal.ChangeSet.Commands)
            if (cmd is RenameNode rename && hidden.Remove(rename.Id)) hidden.Add(rename.NewId);
        hidden.IntersectWith(next.Keys);
        Record(next, true, hidden: hidden);
        PendingProposal = null;
    }

    public void RejectProposal() => PendingProposal = null;

    private void Record(Dictionary<string, Point> positions, bool editsGraph,
        List<CanvasGroup>? groups = null, List<CanvasNote>? notes = null, HashSet<string>? hidden = null)
    {
        var nextGroups = (groups ?? frame.Groups)?.ToList();
        var nextNotes = (notes ?? frame.Notes)?.ToList();
        var next = new Frame(positions, ++serial, nextGroups, nextNotes,
            new HashSet<string>(hidden ?? HiddenPreviewNodes, StringComparer.Ordinal));
        past.Add(new Step(frame, next, editsGraph));
        if (past.Count > GraphDocument.HistoryLimit) past.RemoveAt(0);
        future.Clear();
        frame = next;
    }

    public void Undo()
    {
        if (!CanUndo) return;
        var step = past[^1];
        if (step.EditsGraph) Graph.Undo();
        frame = step.Before;
        past.RemoveAt(past.Count - 1);
        future.Push(step);
    }

    public void Redo()
    {
        if (!CanRedo) return;
        var step = future.Pop();
        if (step.EditsGraph) Graph.Redo();
        frame = step.After;
        past.Add(step);
    }

    // A geometry output may in turn feed another transformation.
    internal static Dictionary<string, Point> ArrangeNodes(IReadOnlyList<EditorNode> nodeList)
    {
        var nodes = nodeList.ToDictionary(n => n.Id);
        var ranks = new Dictionary<string, int>(nodeList.Count, StringComparer.Ordinal);
        var rankStack = new Stack<(EditorNode Node, bool Expanded)>();
        foreach (var root in nodeList)
        {
            if (ranks.ContainsKey(root.Id)) continue;
            rankStack.Push((root, false));
            while (rankStack.Count > 0)
            {
                var (n, expanded) = rankStack.Pop();
                if (!expanded)
                {
                    if (ranks.ContainsKey(n.Id)) continue;
                    ranks[n.Id] = 0;
                    rankStack.Push((n, true));
                    foreach (string srcId in n.Inputs.Values)
                        if (nodes.TryGetValue(srcId, out var src) && !ranks.ContainsKey(srcId))
                            rankStack.Push((src, false));
                }
                else
                {
                    int best = 0;
                    foreach (string srcId in n.Inputs.Values)
                        if (ranks.TryGetValue(srcId, out int sr) && sr + 1 > best)
                            best = sr + 1;
                    ranks[n.Id] = best;
                }
            }
        }
        // Align terminal geometry and move intermediate cards closer to their
        // first consumer. Keep literals on the left regardless of fan-out.
        int last = ranks.Values.DefaultIfEmpty(0).Max();
        var consumers = nodeList.SelectMany(n => n.Inputs.Values.Select(id => (id, target: n.Id)))
            .ToLookup(link => link.id, link => link.target);
        foreach (var n in nodeList.OrderByDescending(n => ranks[n.Id]))
        {
            if (n.Inputs.Count == 0) continue;
            if (consumers.Contains(n.Id)) ranks[n.Id] = consumers[n.Id].Min(id => ranks[id]) - 1;
            else if (NodeCatalog.IsOutputType(n.Type)) ranks[n.Id] = last;
        }

        var result = new Dictionary<string, Point>();
        foreach (var col in nodeList.GroupBy(n => ranks[n.Id]).OrderBy(g => g.Key))
        {
            const double gap = Row - Height;
            double y = -(col.Sum(n => GraphCanvas.CardHeight(n.Type) + gap) - gap - Height) / 2;
            foreach (var n in col.OrderBy(n => n.Inputs.Values.Where(result.ContainsKey)
                .Select(id => result[id].Y).DefaultIfEmpty().Average()))
            {
                result[n.Id] = new Point(col.Key * Column, y);
                y += GraphCanvas.CardHeight(n.Type) + gap;
            }
        }
        return result;
    }

    private static Dictionary<string, Point> Arrange(GraphDocument graph) => ArrangeNodes(graph.Nodes);

    private static bool IsProject(string path) =>
        string.Equals(Path.GetExtension(path), ".nvp", StringComparison.OrdinalIgnoreCase);

    public static Workspace Open(string path)
    {
        path = Path.GetFullPath(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > (IsProject(path) ? NvpProject.MaxFileBytes : GraphEngine.MaxFileBytes))
            throw new InvalidDataException("Слишком большой файл графа.");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        string json = reader.ReadToEnd();
        if (!IsProject(path)) return new Workspace(GraphDocument.Parse(json), path);

        var data = NvpProject.Parse(json);
        var positions = data.Positions.ToDictionary(pair => pair.Key, pair => new Point(pair.Value.X, pair.Value.Y));
        return new Workspace(data.Graph, path, positions, data.Groups, data.Notes, data.HiddenPreviewNodes);
    }

    public void Save(string path)
    {
        if (!IsProject(path)) throw new InvalidDataException("Используйте расширение .nvp.");
        Write(path, NvpProject.Serialize(Graph, id => (Positions[id].X, Positions[id].Y), Groups, Notes, HiddenPreviewNodes));
        Source = Path.GetFullPath(path);
        saved = frame.Serial;
    }

    public void Export(string path)
    {
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Используйте расширение .json.");
        Write(path, Graph.ToJson());
    }

    private static void Write(string path, string text)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, text);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
