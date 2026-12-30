using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Graph.Core;

namespace Graph.Editing;

public sealed record SweepParameter(string NodeId, IReadOnlyList<double>? Values = null, double? Min = null, double? Max = null);
public sealed record SweepObjective(string NodeId, bool Maximize = false);
public sealed record SweepRequest(IReadOnlyList<SweepParameter> Parameters, IReadOnlyList<SweepObjective> Objectives,
    string Method = "grid", int Samples = 16, int Seed = 0, int TimeoutMs = 10000);

public sealed record SweepCase(int Index, IReadOnlyDictionary<string, double> Parameters, bool Valid,
    IReadOnlyDictionary<string, double> Objectives, IReadOnlyList<Diagnostic> Diagnostics);
public sealed record SweepReport(string Method, int Seed, string SourceSha256, IReadOnlyList<SweepCase> Cases,
    IReadOnlyList<int> ParetoIndices, TabularData Table);

/// <summary>Pure, bounded batch evaluation of a detached graph. No file writes, live CAD, manual nodes,
/// or dynamic plug-in execution. File export is a separate L2 TableExchange operation.</summary>
public static class ParameterSweepService
{
    public const int MaxSamples = 128;
    public const int MaxAxes = 8;
    public const int MaxObjectives = 8;
    public const int MaxNodeEvaluations = 32768;

    public static SweepReport Run(string graphJson, SweepRequest request, CancellationToken cancellationToken = default)
    {
        if (request == null || request.Parameters == null || request.Objectives == null ||
            request.Parameters.Count is < 1 or > MaxAxes || request.Objectives.Count is < 1 or > MaxObjectives ||
            request.Samples is < 1 or > MaxSamples || request.TimeoutMs is < 1 or > 30000 ||
            request.Method is not ("grid" or "latinHypercube"))
            throw new GraphException("Некорректные параметры исследования (лимиты: 8 осей, 8 целей, 128 сценариев, 30 секунд).", "invalid_sweep");
        cancellationToken.ThrowIfCancellationRequested();
        var graph = ParseSafe(graphJson);
        // Own all request inputs before sampling so later client edits cannot change the run.
        var parameters = request.Parameters.ToArray();
        var objectives = request.Objectives.ToArray();
        if (parameters.Any(p => p == null || string.IsNullOrEmpty(p.NodeId)) ||
            objectives.Any(o => o == null || string.IsNullOrEmpty(o.NodeId)) ||
            parameters.Select(p => p.NodeId).Distinct(StringComparer.Ordinal).Count() != parameters.Length ||
            objectives.Select(o => o.NodeId).Distinct(StringComparer.Ordinal).Count() != objectives.Length)
            throw new GraphException("Параметры и цели должны иметь уникальные идентификаторы.", "invalid_sweep");
        foreach (var parameter in parameters) RequireNumericLiteral(graph, parameter.NodeId);
        foreach (var objective in objectives)
        {
            if (!graph.Nodes.TryGetValue(objective.NodeId, out var target))
                throw new GraphException($"Цель {objective.NodeId} не найдена.", "invalid_sweep");
            if (NodeCatalog.OutputType(target.Type) is not ("Number" or "Any"))
                throw new GraphException($"Цель {objective.NodeId} должна быть числовой.", "invalid_sweep_objective", objective.NodeId);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(request.TimeoutMs);
        var token = timeout.Token;
        try
        {
            var samples = request.Method == "grid"
                ? Grid(graph, parameters, request.Samples)
                : LatinHypercube(graph, parameters, request.Samples, request.Seed);
            if ((long)samples.Count * graph.Nodes.Count > MaxNodeEvaluations)
                throw new GraphException($"Превышен лимит {MaxNodeEvaluations} вычислений узлов.", "sweep_limit");
            var cases = new List<SweepCase>(samples.Count);
            foreach (var values in samples)
            {
                token.ThrowIfCancellationRequested();
                var settings = new ReadOnlyDictionary<string, double>(parameters.Select((p, i) => (p.NodeId, Value: values[i]))
                    .ToDictionary(p => p.NodeId, p => p.Value, StringComparer.Ordinal));
                int index = cases.Count;
                try
                {
                    var candidate = Override(graph, settings);
                    // Never accumulate a cache over entire sweeps or modify the source document.
                    var result = GraphEngine.Evaluate(candidate, cancellationToken: token);
                    var byId = result.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
                    var scores = objectives.ToDictionary(o => o.NodeId, o =>
                    {
                        if (byId[o.NodeId].Value is double value && double.IsFinite(value)) return value;
                        throw new GraphException($"Цель {o.NodeId} должна вернуть конечное число.", "invalid_sweep_objective", o.NodeId);
                    }, StringComparer.Ordinal);
                    cases.Add(new SweepCase(index, settings, true, new ReadOnlyDictionary<string, double>(scores), Array.Empty<Diagnostic>()));
                }
                catch (GraphException ex)
                {
                    cases.Add(new SweepCase(index, settings, false, EmptyScores(),
                        Array.AsReadOnly(new[] { new Diagnostic(ex.Code, ex.Message, ex.NodeId, ex.Port) })));
                }
            }
            token.ThrowIfCancellationRequested();
            var valid = cases.Where(row => row.Valid).ToArray();
            var pareto = valid.Where(row => !valid.Any(other => other.Index != row.Index && Dominates(other, row, objectives)))
                .Select(row => row.Index).ToArray();
            var table = ToTable(cases, parameters, objectives, pareto);
            return new SweepReport(request.Method, request.Seed, Hash(graphJson), cases.AsReadOnly(), Array.AsReadOnly(pareto), table);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new GraphException("Превышен лимит времени исследования.", "sweep_timeout");
        }
    }

    internal static GraphDefinition ParseSafe(string graphJson)
    {
        if (string.IsNullOrWhiteSpace(graphJson) || Encoding.UTF8.GetByteCount(graphJson) > GraphEngine.MaxFileBytes)
            throw new GraphException("Граф исследования должен содержать не более 1 МиБ JSON.", "invalid_arguments");
        var graph = GraphDefinition.Parse(graphJson);
        if(graph.Nodes.Values.Any(n=>n.Frozen)) throw new GraphException("Неполный граф Freeze нельзя использовать в исследовании.","graph_partial");
        foreach (var node in graph.Nodes.Values)
            if (ManualNodeSettings.IsManual(node.Type) || CadNodeOps.IsSourceNode(node.Type) ||
                node.Type is "GetEntityGeometry" or "GetEntityProps" or "GetBimProperty" or "FilterByLayer" or "FilterByBim" ||
                (!GraphEngine.IsBuiltInType(node.Type) && !DataTreeNodes.Contains(node.Type)))
                throw new GraphException($"Узел {node.Id} ({node.Type}) не разрешён в автономном исследовании.", "sweep_node_forbidden", node.Id);
        return graph;
    }

    internal static Node RequireNumericLiteral(GraphDefinition graph, string nodeId)
    {
        if (string.IsNullOrEmpty(nodeId) || !graph.Nodes.TryGetValue(nodeId, out var node) ||
            node.Type is not ("Number" or "NumberSlider" or "IntegerSlider"))
            throw new GraphException("Изменять можно только Number/NumberSlider/IntegerSlider.", "invalid_sweep_parameter", nodeId);
        return node;
    }

    internal static GraphDefinition Override(GraphDefinition graph, IReadOnlyDictionary<string, double> values)
    {
        var nodes = new Dictionary<string, Node>(graph.Nodes, StringComparer.Ordinal);
        foreach (var value in values)
        {
            var node = RequireNumericLiteral(graph, value.Key);
            ValidateValue(node, value.Value);
            nodes[value.Key] = node with { Value = value.Value };
        }
        return graph with { Nodes = nodes };
    }

    private static void ValidateValue(Node node, double value)
    {
        if (!double.IsFinite(value) || (node.Type == "IntegerSlider" && (value != Math.Truncate(value) || Math.Abs(value) > 9007199254740991d)))
            throw new GraphException($"Недопустимое числовое значение для {node.Id}.", "invalid_sweep_parameter", node.Id);
    }

    private static (double Min, double Max) Bounds(SweepParameter parameter, Node node)
    {
        if (parameter.Min is not double min || parameter.Max is not double max || max < min ||
            !double.IsFinite(max - min))
            throw new GraphException($"Укажите конечные min ≤ max для {node.Id}.", "invalid_sweep");
        ValidateValue(node, min); ValidateValue(node, max);
        return (min, max);
    }

    private static IReadOnlyList<double[]> Grid(GraphDefinition graph, SweepParameter[] axes, int samples)
    {
        var dims = new List<double[]>(axes.Length);
        long total = 1;
        foreach (var axis in axes)
        {
            var node = RequireNumericLiteral(graph, axis.NodeId);
            double[] values;
            if (axis.Values != null)
            {
                if (axis.Values.Count is < 1 or > MaxSamples || axis.Min != null || axis.Max != null)
                    throw new GraphException("Укажите либо значения оси, либо min/max.", "invalid_sweep");
                values = axis.Values.Take(MaxSamples + 1).ToArray();
            }
            else
            {
                var (min, max) = Bounds(axis, node);
                values = Enumerable.Range(0, samples).Select(i =>
                    samples == 1 ? min : i == samples - 1 ? max : min + (max - min) * (i / (double)(samples - 1))).ToArray();
            }
            foreach (double value in values) ValidateValue(node, value);
            values = values.Distinct().ToArray();
            if (values.Length is < 1 or > MaxSamples || (total *= values.Length) > MaxSamples)
                throw new GraphException($"Декартово произведение превышает {MaxSamples} сценариев.", "sweep_limit");
            dims.Add(values);
        }
        var result = new List<double[]>((int)total);
        for (int row = 0; row < total; row++)
        {
            var values = new double[axes.Length];
            int code = row;
            for (int d = dims.Count - 1; d >= 0; d--)
            {
                values[d] = dims[d][code % dims[d].Length];
                code /= dims[d].Length;
            }
            result.Add(values);
        }
        return result;
    }

    private static IReadOnlyList<double[]> LatinHypercube(GraphDefinition graph, SweepParameter[] axes, int samples, int seed)
    {
        var random = new StableRandom(seed);
        var result = Enumerable.Range(0, samples).Select(_ => new double[axes.Length]).ToArray();
        for (int d = 0; d < axes.Length; d++)
        {
            var axis = axes[d];
            var node = RequireNumericLiteral(graph, axis.NodeId);
            if (axis.Values != null) throw new GraphException("Latin Hypercube требует min/max вместо values.", "invalid_sweep");
            var (min, max) = Bounds(axis, node);
            bool integer = node.Type == "IntegerSlider";
            // Discrete integer strata must contain at least one value. Keep arithmetic exactly representable.
            double discreteCount = max - min + 1;
            if (integer && (discreteCount < samples || discreteCount > 1000000000))
                throw new GraphException("Целочисленная ось должна содержать от samples до 1e9 значений.", "invalid_sweep");
            if (!integer && samples > 1 && min == max)
                throw new GraphException("Для Latin Hypercube с несколькими сценариями min должен быть меньше max.", "invalid_sweep");
            var strata = Enumerable.Range(0, samples).ToArray();
            for (int j = strata.Length - 1; j > 0; j--)
            {
                int k = (int)(random.Next() % (ulong)(j + 1));
                (strata[j], strata[k]) = (strata[k], strata[j]);
            }
            for (int row = 0; row < samples; row++)
            {
                int stratum = strata[row];
                double value;
                if (integer)
                {
                    long first = (long)Math.Floor(discreteCount * stratum / samples);
                    long next = (long)Math.Floor(discreteCount * (stratum + 1) / samples);
                    value = min + first + (long)(random.Next() % (ulong)(next - first));
                }
                else
                {
                    double unit = (stratum + random.Unit()) / samples;
                    value = Math.Clamp(min + (max - min) * unit, min, max);
                }
                ValidateValue(node, value);
                result[row][d] = value;
            }
            if (result.Select(row => row[d]).Distinct().Count() != samples)
                throw new GraphException($"Недостаточная числовая разрешающая способность для {node.Id}.", "invalid_sweep");
        }
        return result;
    }

    // Fixed algorithm (SplitMix64) makes seeded sampling independent of runtime Random implementations.
    private sealed class StableRandom
    {
        private ulong _state;
        public StableRandom(int seed) => _state = unchecked((ulong)(long)seed);
        public ulong Next()
        {
            unchecked
            {
                ulong n = (_state += 0x9E3779B97F4A7C15UL);
                n = (n ^ (n >> 30)) * 0xBF58476D1CE4E5B9UL;
                n = (n ^ (n >> 27)) * 0x94D049BB133111EBUL;
                return n ^ (n >> 31);
            }
        }
        public double Unit() => (Next() >> 11) * (1d / (1UL << 53));
    }

    private static bool Dominates(SweepCase a, SweepCase b, SweepObjective[] objectives)
    {
        bool better = false;
        foreach (var objective in objectives)
        {
            double av = a.Objectives[objective.NodeId], bv = b.Objectives[objective.NodeId];
            if (objective.Maximize ? av < bv : av > bv) return false;
            better |= av != bv;
        }
        return better;
    }

    private static IReadOnlyDictionary<string, double> EmptyScores() =>
        new ReadOnlyDictionary<string, double>(new Dictionary<string, double>());
    private static string Hash(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();

    private static TabularData ToTable(IReadOnlyList<SweepCase> cases, SweepParameter[] parameters,
        SweepObjective[] objectives, IReadOnlyList<int> pareto)
    {
        var columns = new[] { "index", "status", "pareto" }.Concat(parameters.Select(p => "parameter:" + p.NodeId))
            .Concat(objectives.Select(o => "objective:" + o.NodeId)).Concat(new[] { "diagnosticCode" }).ToArray();
        var rows = cases.Select(row => (IReadOnlyList<string>)Array.AsReadOnly(new[]
        {
            row.Index.ToString(CultureInfo.InvariantCulture), row.Valid ? "ok" : "error", pareto.Contains(row.Index) ? "true" : "false"
        }.Concat(parameters.Select(p => row.Parameters[p.NodeId].ToString("R", CultureInfo.InvariantCulture)))
         .Concat(objectives.Select(o => row.Objectives.TryGetValue(o.NodeId, out var v) ? v.ToString("R", CultureInfo.InvariantCulture) : ""))
         .Concat(new[] { row.Diagnostics.FirstOrDefault()?.Code ?? "" }).ToArray())).ToArray();
        return new TabularData(Array.AsReadOnly(columns), Array.AsReadOnly(rows), "Parameter Sweep");
    }
}

public sealed record SweepRepair(string NodeId, double Value);
public sealed record GraphDiagnosisReport(bool Valid, IReadOnlyList<Diagnostic> Diagnostics,
    string SourceSha256, SweepRepair? ProposedRepair = null, bool? RepairValidated = null,
    IReadOnlyList<Diagnostic>? RepairDiagnostics = null);

/// <summary>Read-only diagnostic and optional evaluated literal patch. The replacement value is supplied by a human/client;
/// it is never guessed, and the suggestion never applies itself to a document.</summary>
public static class GraphDiagnosticService
{
    public static GraphDiagnosisReport Diagnose(string graphJson, SweepRepair? repair = null, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(10000);
        try { return DiagnoseCore(graphJson, repair, timeout.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        { throw new GraphException("Превышен лимит времени диагностики.", "diagnosis_timeout"); }
    }

    private static GraphDiagnosisReport DiagnoseCore(string graphJson, SweepRepair? repair, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(graphJson) || Encoding.UTF8.GetByteCount(graphJson) > GraphEngine.MaxFileBytes)
            throw new GraphException("Граф диагностики должен содержать не более 1 МиБ JSON.", "invalid_arguments");
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(graphJson))).ToLowerInvariant();
        GraphDefinition graph;
        try { graph = ParameterSweepService.ParseSafe(graphJson); }
        catch (GraphException ex) { return new(false, One(ex), hash); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        { return new(false, new[] { new Diagnostic("invalid_json", "Некорректный JSON или структура графа.") }, hash); }
        Diagnostic[] original;
        try
        {
            _ = GraphEngine.Evaluate(graph, cancellationToken: cancellationToken);
            return new(true, Array.Empty<Diagnostic>(), hash);
        }
        catch (GraphException ex) { original = One(ex); }
        if (repair == null) return new(false, original, hash);
        if (string.IsNullOrEmpty(repair.NodeId))
            return new(false, original, hash, null, false, new[] { new Diagnostic("invalid_sweep_parameter", "Укажите идентификатор параметра.") });
        try
        {
            var candidate = ParameterSweepService.Override(graph, new Dictionary<string, double> { [repair.NodeId] = repair.Value });
            _ = GraphEngine.Evaluate(candidate, cancellationToken: cancellationToken);
            return new(false, original, hash, repair, true, Array.Empty<Diagnostic>());
        }
        catch (GraphException ex) { return new(false, original, hash, null, false, One(ex)); }
    }

    private static Diagnostic[] One(GraphException ex) => new[] { new Diagnostic(ex.Code, ex.Message, ex.NodeId, ex.Port) };
}
