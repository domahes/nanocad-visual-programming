using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Graph.Core;

namespace Graph.Editing;

public sealed record GraphMigrationResult(string Json, bool Changed, IReadOnlyList<Diagnostic> Diagnostics);

/// <summary>Validates and normalizes persisted version 1 graphs and projects without writing files.</summary>
public static class GraphMigrator
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static GraphMigrationResult Read(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string extension = Path.GetExtension(path).ToLowerInvariant();
        bool project = extension switch
        {
            ".nvp" => true,
            ".json" when !path.EndsWith(".nvpsub.json", StringComparison.OrdinalIgnoreCase) => false,
            _ => throw new GraphException("Для миграции нужен граф .json или проект .nvp.", "unsupported_format")
        };
        int limit = project ? NvpProject.MaxFileBytes : GraphEngine.MaxFileBytes;
        using var file = File.OpenRead(path);
        if (file.Length > limit)
            throw new GraphException($"Файл превышает предел {limit / (1024 * 1024)} МиБ.", "file_too_large");
        var bytes = new byte[(int)file.Length];
        int next = 0;
        while (next < bytes.Length)
        {
            int read = file.Read(bytes, next, bytes.Length - next);
            if (read == 0) throw new EndOfStreamException("Файл изменился во время чтения.");
            next += read;
        }
        if (file.ReadByte() != -1) throw new IOException("Файл изменился во время чтения.");

        string original = Utf8.GetString(bytes);
        string content = original.StartsWith('\uFEFF') ? original[1..] : original;
        string json;
        IReadOnlyList<Diagnostic> diagnostics;
        if (project)
        {
            var data = NvpProject.Parse(content, strict: true);
            json = NvpProject.Serialize(data.Graph, id => data.Positions[id], data.Groups, data.Notes, data.HiddenPreviewNodes);
            diagnostics = data.Graph.Diagnostics;
        }
        else
        {
            var graph = GraphDocument.Parse(content);
            json = graph.NormalizeJson();
            diagnostics = graph.Diagnostics;
        }
        return new GraphMigrationResult(json, !string.Equals(original, json, StringComparison.Ordinal), diagnostics);
    }
}
