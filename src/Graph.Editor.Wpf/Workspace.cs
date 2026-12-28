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
    private sealed record Frame(Dictionary<string, Point> Positions, int Serial);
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
    public bool CanUndo => past.Count != 0;
    public bool CanRedo => future.Count != 0;
    public bool Dirty => frame.Serial != saved;
    public PendingWorkspaceProposal? PendingProposal { get; private set; }
    public bool IsProposalStale => PendingProposal != null && PendingProposal.BaseRevision != Graph.Revision;
    public string? Source { get; private set; }
    public string? Project => Source != null && IsProject(Source) ? Source : null;
    public string Title => (Source == null ? "Новый граф" : Path.GetFileName(Source)) + (Dirty ? " *" : "");

    public Workspace(GraphDocument graph, string? source = null, Dictionary<string, Point>? positions = null)
    {
        Graph = graph;
        Source = source;
        frame = new Frame(positions ?? Arrange(graph), 0);
    }

    public GraphChangeSet Changes(params GraphCommand[] commands) => new(Graph.Id, Graph.Revision, commands);

    public void Apply(GraphChangeSet changes, Point? newPosition = null)
    {
        Graph.Apply(changes);
        var mapped = new Dictionary<string, Point>(frame.Positions);
        foreach (var command in changes.Commands)
        {
            if (command is RenameNode rename && rename.Id != rename.NewId && mapped.Remove(rename.Id, out var pos))
                mapped[rename.NewId] = pos;
        }
        var next = Graph.Nodes.ToDictionary(n => n.Id,
            n => mapped.TryGetValue(n.Id, out var p) ? p : newPosition ?? new Point());
        Record(next, true);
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
            var nodes = proposal.Preview.Nodes.Select(n => n.Type switch
            {
                "Number" => (object)new { id = n.Id, type = n.Type, value = n.Value },
                "Boolean" => new { id = n.Id, type = n.Type, value = n.BoolValue },
                "String" => new { id = n.Id, type = n.Type, value = n.StringValue },
                "AiPromptNode" or "McpToolNode" => new { id = n.Id, type = n.Type, manual = n.Manual ?? new ManualNodeSettings() },
                _ => new { id = n.Id, type = n.Type, inputs = n.Inputs }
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
        Record(next, true);
        PendingProposal = null;
    }

    public void RejectProposal() => PendingProposal = null;

    private void Record(Dictionary<string, Point> positions, bool editsGraph)
    {
        var next = new Frame(positions, ++serial);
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

    private sealed record PlacedNode(string Id, string Type, double Value,
        IReadOnlyDictionary<string, string> Inputs, double X, double Y,
        bool BoolValue = false, string StringValue = "", ManualNodeSettings? Manual = null);
    private sealed record ProjectData(int Version, PlacedNode[] Nodes, string[] Outputs);

    private static bool IsProject(string path) =>
        string.Equals(Path.GetExtension(path), ".nvp", StringComparison.OrdinalIgnoreCase);

    public static Workspace Open(string path)
    {
        path = Path.GetFullPath(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > (IsProject(path) ? 4096 : 1024) * 1024)
            throw new InvalidDataException("Слишком большой файл графа.");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        string json = reader.ReadToEnd();
        if (!IsProject(path)) return new Workspace(GraphDocument.Parse(json), path);

        var data = JsonSerializer.Deserialize<ProjectData>(json);
        if (data is not { Version: 1, Nodes.Length: <= GraphEngine.MaxNodes, Outputs.Length: <= GraphEngine.MaxNodes })
            throw new InvalidDataException("Ожидался проект NVP версии 1.");
        var commands = new List<GraphCommand>();
        var positions = new Dictionary<string, Point>();
        foreach (var n in data.Nodes)
        {
            if (n?.Id == null || n.Type == null || n.Inputs == null ||
                !double.IsFinite(n.X) || !double.IsFinite(n.Y) || Math.Max(Math.Abs(n.X), Math.Abs(n.Y)) > 1e7 ||
                !positions.TryAdd(n.Id, new Point(n.X, n.Y)))
                throw new InvalidDataException("Проверьте узлы и координаты проекта.");
            commands.Add(new AddNode(n.Id, n.Type, n.Value, n.BoolValue, n.StringValue ?? "", n.Manual));
            if (NodeCatalog.IsOutputType(n.Type)) commands.Add(new SetOutput(n.Id, false));
        }
        foreach (var n in data.Nodes)
            foreach (var (port, source) in n.Inputs)
                commands.Add(new Connect(source, n.Id, port));

        if (data.Outputs.Distinct().Count() != data.Outputs.Length)
            throw new InvalidDataException("В проекте повторяются выходы.");
        foreach (string id in data.Outputs) commands.Add(new SetOutput(id, true));
        return new Workspace(GraphDocument.FromDraft(commands), path, positions);
    }

    public void Save(string path)
    {
        if (!IsProject(path)) throw new InvalidDataException("Используйте расширение .nvp.");
        var data = new ProjectData(1, Graph.Nodes.Select(n => new PlacedNode(n.Id, n.Type, n.Value,
            n.Inputs, Positions[n.Id].X, Positions[n.Id].Y, n.BoolValue, n.StringValue, n.Manual)).ToArray(), Graph.Outputs.ToArray());
        Write(path, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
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
