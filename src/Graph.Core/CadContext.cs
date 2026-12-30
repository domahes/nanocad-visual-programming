using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Graph.Core;

/// <summary>Host-independent immutable snapshot of a single CAD entity passed into Graph.Core evaluation.</summary>
public sealed record CadEntityData(
    string Handle,
    string Type,
    string Layer,
    double Length,
    double Area,
    double Volume,
    object? Geometry,
    BimMetadata? Bim = null,
    int ColorIndex = 256);

/// <summary>Host-independent immutable snapshot of the active CAD document's selection and model space.</summary>
public sealed record CadContextSnapshot(
    string DocumentId,
    string DocumentName,
    long Revision,
    IReadOnlyList<CadEntityData> Selection,
    IReadOnlyList<CadEntityData> Model)
{
    public static readonly CadContextSnapshot Empty = new(
        "",
        "",
        0,
        Array.Empty<CadEntityData>(),
        Array.Empty<CadEntityData>());
}

internal static class CadNodeOps
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static bool IsSourceNode(string type) =>
        type is "SelectEntity" or "SelectEntitiesByLayer";

    public static CadEntityData SelectEntity(string id, string handle, CadContextSnapshot? ctx)
    {
        if (ctx == null || string.IsNullOrEmpty(ctx.DocumentId))
            throw new GraphException($"Узел «{id}»: нет активного снимка CAD (выполните NVPBRIDGE и включите Live CAD).",
                "no_cad_context", id);

        string h = handle.Trim();
        if (h.Length == 0)
        {
            if (ctx.Selection.Count > 0) return ctx.Selection[0];
            if (ctx.Model.Count > 0) return ctx.Model[0];
            throw new GraphException($"Узел «{id}»: выборка и модель CAD пусты.", "entity_not_found", id);
        }

        var found = ctx.Selection.FirstOrDefault(e => string.Equals(e.Handle, h, StringComparison.OrdinalIgnoreCase))
            ?? ctx.Model.FirstOrDefault(e => string.Equals(e.Handle, h, StringComparison.OrdinalIgnoreCase));
        if (found == null)
            throw new GraphException($"Узел «{id}»: объект Handle={h} не найден в снимке документа «{ctx.DocumentName}».",
                "entity_not_found", id, "handle");
        return found;
    }

    public static IReadOnlyList<CadEntityData> SelectEntitiesByLayer(string layer, CadContextSnapshot? ctx)
    {
        if (ctx == null || string.IsNullOrEmpty(ctx.DocumentId))
            return Array.Empty<CadEntityData>();
        string target = layer.Trim();
        if (target.Length == 0 || target == "*")
            return ctx.Model.ToArray();
        return ctx.Model
            .Where(e => string.Equals(e.Layer, target, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    public static IReadOnlyList<CadEntityData> FilterByLayer(string id, object input, string layer)
    {
        var items = FlattenEntities(id, input);
        string target = layer.Trim();
        if (target.Length == 0 || target == "*") return items;
        return items
            .Where(e => string.Equals(e.Layer, target, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    public static IReadOnlyList<CadEntityData> FilterByBim(string id, object input, string category, string mark)
    {
        var items = FlattenEntities(id, input);
        string cat = category.Trim();
        string mk = mark.Trim();
        return items.Where(e =>
        {
            if (e.Bim == null) return false;
            if (cat.Length > 0 && cat != "*" && !string.Equals(e.Bim.Category, cat, StringComparison.OrdinalIgnoreCase))
                return false;
            if (mk.Length > 0 && mk != "*" && !string.Equals(e.Bim.Mark, mk, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }).ToArray();
    }

    public static IReadOnlyList<object> GetEntityGeometry(string id, object input)
    {
        var items = FlattenEntities(id, input);
        var result = new List<object>(items.Count);
        foreach (var e in items)
        {
            if (e.Geometry == null) continue;
            result.AddRange(GeometryOps.FlattenGeometry(e.Geometry, id));
        }
        return result.AsReadOnly();
    }

    public static string GetEntityProps(string id, object input, string property)
    {
        var entity = RequireSingleEntity(id, input);
        string key = property.Trim().ToLowerInvariant();
        return key switch
        {
            "" => JsonSerializer.Serialize(new
            {
                handle = entity.Handle,
                type = entity.Type,
                layer = entity.Layer,
                colorIndex = entity.ColorIndex,
                length = entity.Length,
                area = entity.Area,
                volume = entity.Volume
            }, JsonOptions),
            "handle" => entity.Handle,
            "type" => entity.Type,
            "layer" => entity.Layer,
            "color" or "colorindex" => entity.ColorIndex.ToString(CultureInfo.InvariantCulture),
            "length" => entity.Length.ToString("G7", CultureInfo.InvariantCulture),
            "area" => entity.Area.ToString("G7", CultureInfo.InvariantCulture),
            "volume" => entity.Volume.ToString("G7", CultureInfo.InvariantCulture),
            _ => throw new GraphException($"Неизвестное свойство «{property}» в узле «{id}».", "invalid_property", id, "property")
        };
    }

    public static string GetBimProperty(string id, object input, string field)
    {
        var entity = RequireSingleEntity(id, input);
        string key = field.Trim().ToLowerInvariant();
        if (key == "layer") return entity.Layer;
        if (entity.Bim == null) return "";
        return key switch
        {
            "category" => entity.Bim.Category,
            "mark" => entity.Bim.Mark,
            "material" => entity.Bim.Material,
            "level" => entity.Bim.Level,
            _ => throw new GraphException($"Неизвестное поле BIM «{field}» в узле «{id}».", "invalid_property", id, "field")
        };
    }

    private static IReadOnlyList<CadEntityData> FlattenEntities(string id, object input) => input switch
    {
        CadEntityData single => new[] { single },
        IReadOnlyList<CadEntityData> list => list,
        _ => throw new GraphException($"Вход узла «{id}» ожидает объект или список объектов CAD.", "type_mismatch", id)
    };

    private static CadEntityData RequireSingleEntity(string id, object input) => input switch
    {
        CadEntityData single => single,
        IReadOnlyList<CadEntityData> { Count: >= 1 } list => list[0],
        _ => throw new GraphException($"Вход узла «{id}» ожидает объект CAD.", "type_mismatch", id)
    };
}
