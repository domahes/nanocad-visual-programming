using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using HostMgd.ApplicationServices;
using HostMgd.EditorInput;
using Teigha.DatabaseServices;
using Teigha.Runtime;

namespace Graph.NanoCad.Bim;

/// <summary>
/// Optional MultiCAD / BIM / IFC adapter assembly isolated from Graph.NanoCad.dll.
/// Safe to load on non-commercial Platform nanoCAD 26 as well as commercial BIM editions.
/// </summary>
public sealed class BimAdapterCommands
{
    private const string BimXrecordName = "NVP_BIM_V1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [CommandMethod("NVPBIMDIAG")]
    public void Diagnose()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        Editor ed = doc.Editor;
        ed.WriteMessage($"\nBIMDIAG|HOST|version={Application.Version}, doc={doc.Name}");

        string[] interesting = { "mapimgd", "McBimAccess", "hostAecBaseMgd", "hostAeccDbMgd", "hostAecExtMgd", "nanoNODE.NodePackage.NCad.BIMStructure" };
        var loaded = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetName().Name ?? "")
            .Where(n => interesting.Any(k => n.Equals(k, StringComparison.OrdinalIgnoreCase)) || n.IndexOf("bim", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("ifc", StringComparison.OrdinalIgnoreCase) >= 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        ed.WriteMessage($"\nBIMDIAG|ASSEMBLIES|count={loaded.Length}|items={string.Join(",", loaded)}");

        // Probe MultiCAD runtime availability via reflection to stay safe on any edition.
        string mcStatus = ProbeType("Multicad.DatabaseServices.McObjectManager");
        string bimAccessStatus = ProbeType("Multicad.BimAccess.McBimDocument");
        string ifcStatus = ProbeType("Teigha.DatabaseServices.IfcEntity");
        ed.WriteMessage($"\nBIMDIAG|MULTICAD|{mcStatus}");
        ed.WriteMessage($"\nBIMDIAG|BIM_ACCESS|{bimAccessStatus}");
        ed.WriteMessage($"\nBIMDIAG|IFC_TYPE|{ifcStatus}");

        var inventory = ScanDrawing(doc.Database);
        ed.WriteMessage($"\nBIMDIAG|DWG|total={inventory.TotalEntities}, nvpBim={inventory.BimTaggedEntities}, nativeAecOrMc={inventory.NativeBimEntities}");
    }

    [CommandMethod("NVPBIMEXPORT")]
    public void ExportInventory()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        Editor ed = doc.Editor;
        var inventory = ScanDrawing(doc.Database);
        string json = JsonSerializer.Serialize(inventory, JsonOptions);
        ed.WriteMessage($"\nNVPBIMEXPORT: найдено объектов={inventory.TotalEntities}, с NVP_BIM_V1={inventory.BimTaggedEntities}, MultiCAD/AEC={inventory.NativeBimEntities}.");

        var opts = new PromptSaveFileOptions("\nСохранить BIM/IFC-опись чертежа (JSON)")
        {
            Filter = "JSON (*.json)|*.json",
            DialogCaption = "Экспорт описи BIM/IFC"
        };
        var choice = ed.GetFileNameForSave(opts);
        if (choice.Status != PromptStatus.OK) return;
        File.WriteAllText(choice.StringResult, json, new UTF8Encoding(false));
        ed.WriteMessage($"\nBIM-опись сохранена: {choice.StringResult}");
    }

    private static string ProbeType(string fullName)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                var t = asm.GetType(fullName, throwOnError: false);
                if (t != null) return $"AVAILABLE ({asm.GetName().Name})";
            }
            catch { }
        }
        return "UNAVAILABLE";
    }

    private sealed record BimItemDto(string Handle, string DxfType, string Layer, string? BimJson, bool IsNativeBim);
    private sealed record BimInventoryDto(string HostVersion, int TotalEntities, int BimTaggedEntities, int NativeBimEntities, IReadOnlyList<BimItemDto> Items);

    private static BimInventoryDto ScanDrawing(Database db)
    {
        var items = new List<BimItemDto>();
        int total = 0, tagged = 0, native = 0;
        using var tr = db.TransactionManager.StartOpenCloseTransaction();
        var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
        var model = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
        foreach (ObjectId oid in model)
        {
            if (oid.IsErased) continue;
            if (tr.GetObject(oid, OpenMode.ForRead, false) is not Entity ent) continue;
            total++;
            string typeName = ent.GetType().Name;
            string? bimJson = ReadBimXrecord(ent, tr);
            bool isNative = typeName.IndexOf("McDb", StringComparison.OrdinalIgnoreCase) >= 0
                || typeName.IndexOf("Aec", StringComparison.OrdinalIgnoreCase) >= 0
                || typeName.IndexOf("Ifc", StringComparison.OrdinalIgnoreCase) >= 0;
            if (bimJson != null) tagged++;
            if (isNative) native++;
            if (bimJson != null || isNative)
                items.Add(new BimItemDto(ent.Handle.ToString(), typeName, ent.Layer, bimJson, isNative));
        }
        return new BimInventoryDto(Application.Version.ToString(), total, tagged, native, items);
    }

    private static string? ReadBimXrecord(Entity ent, Transaction tr)
    {
        if (ent.ExtensionDictionary.IsNull) return null;
        if (tr.GetObject(ent.ExtensionDictionary, OpenMode.ForRead, false) is not DBDictionary dict) return null;
        if (!dict.Contains(BimXrecordName)) return null;
        if (tr.GetObject(dict.GetAt(BimXrecordName), OpenMode.ForRead, false) is not Xrecord xrec) return null;
        var data = xrec.Data;
        if (data == null) return null;
        var sb = new StringBuilder();
        foreach (var tv in data.AsArray())
            if (tv.TypeCode == (int)DxfCode.Text && tv.Value is string s) sb.Append(s);
        return sb.Length > 0 ? sb.ToString() : null;
    }
}
