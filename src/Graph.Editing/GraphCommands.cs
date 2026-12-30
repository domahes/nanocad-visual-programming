using System;
using System.Collections.Generic;
using System.Linq;
using Graph.Core;

namespace Graph.Editing;

public abstract record GraphCommand;
public sealed record AddNode(string Id, string Type, double Value = 0, bool BoolValue = false, string StringValue = "", ManualNodeSettings? Manual = null) : GraphCommand;
public sealed record RemoveNode(string Id) : GraphCommand;
public sealed record RenameNode(string Id, string NewId) : GraphCommand;
public sealed record SetNumber(string Id, double Value) : GraphCommand;
public sealed record SetBoolean(string Id, bool Value) : GraphCommand;
public sealed record SetString(string Id, string Value) : GraphCommand;
public sealed record SetManualSettings(string Id, ManualNodeSettings Settings) : GraphCommand;
public sealed record SetFrozen(string Id, bool Frozen) : GraphCommand;
public sealed record SetLacing(string Id, LacingMode Lacing) : GraphCommand;
public sealed record SetInputLevel(string Id, string Port, InputLevelSpec? Level) : GraphCommand;
public sealed record Connect(string Source, string Target, string Port) : GraphCommand;
public sealed record Disconnect(string Target, string Port) : GraphCommand;
public sealed record SetOutput(string Id, bool Enabled) : GraphCommand;

public sealed record GraphChangeSet(Guid DocumentId, long BaseRevision, IReadOnlyList<GraphCommand> Commands)
{
    // A caller reusing its mutable list cannot alter a proposal between preview and approval.
    public IReadOnlyList<GraphCommand> Commands { get; } =
        Array.AsReadOnly(Commands?.ToArray() ?? Array.Empty<GraphCommand>());
}
public enum ExecutionMode { Auto, Manual }

public sealed record EditorNode(
    string Id,
    string Type,
    double Value,
    IReadOnlyDictionary<string, string> Inputs,
    bool BoolValue = false,
    string StringValue = "",
    ManualNodeSettings? Manual = null,
    LacingMode Lacing = LacingMode.Auto,
    IReadOnlyDictionary<string, InputLevelSpec>? InputLevels = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool Frozen = false);
public sealed record Diagnostic(string Code, string Message, string? NodeId = null, string? Port = null);
public sealed record GraphPreview(
    IReadOnlyList<EditorNode> Nodes,
    IReadOnlyList<string> Outputs,
    GraphResult? Result,
    IReadOnlyList<Diagnostic> Diagnostics,
    bool IsStale = false,
    IReadOnlyDictionary<string, EvaluatedNode>? Watch = null)
{
    public Diagnostic? Error => Diagnostics.Count > 0 ? Diagnostics[0] : null;
}
