using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Graph.Core;

namespace Graph.Editing;

public enum PlayerParameterKind { Number, Integer, Boolean, Layer, Choice }
public sealed record PlayerParameter(string Id, PlayerParameterKind Kind, string DefaultValue);
public sealed record PlayerRun(GraphResult? Result, IReadOnlyList<Diagnostic> Diagnostics, string? GraphJson)
{
    public bool Valid => Result != null && Diagnostics.Count == 0 && GraphJson != null;
    public bool CanExportGeometry => Valid && Result?.IsPartial == false;
}

/// <summary>A private parameter-only execution of a graph. It never applies edits
/// to the source document, invokes a live CAD operation or writes a file.</summary>
public sealed class NvpPlayer
{
    private readonly string _sourceJson;
    public IReadOnlyList<PlayerParameter> Parameters { get; }
    public NvpPlayer(GraphDocument source)
    {
        _sourceJson = source.ToJson();
        Parameters = Array.AsReadOnly(source.Nodes.Select(ToParameter).OfType<PlayerParameter>().ToArray());
    }

    private static PlayerParameter? ToParameter(EditorNode node) => node.Type switch
    {
        "NumberSlider" => new(node.Id, PlayerParameterKind.Number,node.Value.ToString("R",CultureInfo.InvariantCulture)),
        "IntegerSlider" => new(node.Id,PlayerParameterKind.Integer,Math.Round(node.Value,MidpointRounding.AwayFromZero).ToString("R",CultureInfo.InvariantCulture)),
        "Toggle" => new(node.Id,PlayerParameterKind.Boolean,node.BoolValue?"true":"false"),
        "LayerPicker" => new(node.Id,PlayerParameterKind.Layer,node.StringValue),
        "Dropdown" => new(node.Id,PlayerParameterKind.Choice,node.StringValue),
        _ => null
    };

    public PlayerRun Run(IReadOnlyDictionary<string,string> inputs, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (inputs == null) throw new ArgumentNullException(nameof(inputs));
        var allowed = Parameters.ToDictionary(p=>p.Id,StringComparer.Ordinal);
        if(inputs.Keys.Any(k=>!allowed.ContainsKey(k)))
            throw new GraphException("Форма содержит неизвестный параметр.", "invalid_player_parameter");
        var commands=new List<GraphCommand>();
        foreach(var p in Parameters)
        {
            ct.ThrowIfCancellationRequested();
            if(!inputs.TryGetValue(p.Id,out string? value))continue;
            if(value==null)throw Invalid(p.Id);
            switch(p.Kind)
            {
                case PlayerParameterKind.Number:
                case PlayerParameterKind.Integer:
                    if(!double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out double number)||
                        !double.IsFinite(number)||p.Kind==PlayerParameterKind.Integer&&number!=Math.Truncate(number)) throw Invalid(p.Id);
                    commands.Add(new SetNumber(p.Id,number));
                    break;
                case PlayerParameterKind.Boolean:
                    if(!bool.TryParse(value,out bool boolean))throw Invalid(p.Id);
                    commands.Add(new SetBoolean(p.Id,boolean));
                    break;
                default:
                    commands.Add(new SetString(p.Id,value));break;
            }
        }
        // Each run starts from the original snapshot. Invalid, failed or cancelled
        // parameter sets cannot replace the last successful state or the document.
        var document=GraphDocument.Parse(_sourceJson);
        document.SetExecutionMode(ExecutionMode.Manual);
        if(commands.Count>0)document.Apply(new GraphChangeSet(document.Id,document.Revision,commands));
        document.Evaluate(ct);
        ct.ThrowIfCancellationRequested();
        return new(document.Result,document.Diagnostics,document.Result!=null&&document.Diagnostics.Count==0?document.ToJson():null);
    }

    private static GraphException Invalid(string id)=>new($"Некорректное значение параметра «{id}».","invalid_player_parameter",id);
}
