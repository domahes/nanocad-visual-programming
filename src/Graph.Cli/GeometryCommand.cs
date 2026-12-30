using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Graph.Core;
using Graph.Geometry.Basic;
using Graph.Geometry.Worker;
using Graph.Geometry.Occt;

namespace Graph.Cli;

/// <summary>Standalone geometry entry points. Only the human CLI may authorize durable artifact output.</summary>
internal static class GeometryCommand
{
    private const string Usage = "Graph.Cli geometry-evaluate|geometry-export|geometry-import <graph.json> [--id <body-id>] [--recipe] [--kernel occt|basic] [--worker <dll>] [--native <library>] [--unit mm|cm|m] [--out <path> --root <dir> --approve] [--allow-approximate] [--ifc-schema IFC4|IFC4X3_ADD2] [--ids <file.ids> (IFC import)]";
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        MaxDepth = 64,
        Converters = { new JsonStringEnumConverter() }
    };

    public static int Run(string[] args)
    {
        try
        {
            bool export = args[0] == "geometry-export", import = args[0] == "geometry-import";
            if (args.Length < 2) throw new ArgumentException(Usage);
            string input = args[1], root = Directory.GetCurrentDirectory(), kernel = "occt";
            string worker = Path.Combine(AppContext.BaseDirectory, "Graph.Geometry.Worker.dll");
            string? native = null, output = null, id = null, idsPath = null;
            string ifcSchema = "IFC4X3_ADD2";
            bool recipeFile = false, approve = false, approximate = false;
            double millimeters = 1;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 2; i < args.Length; i++)
            {
                string option = args[i];
                if (!seen.Add(option)) throw new ArgumentException($"Duplicate option {option}.");
                string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"Missing value for {option}.");
                switch (option)
                {
                    case "--id": id = Next(); break;
                    case "--recipe": recipeFile = true; break;
                    case "--kernel": kernel = Next(); break;
                    case "--worker": worker = Path.GetFullPath(Next()); break;
                    case "--native": native = Path.GetFullPath(Next()); break;
                    case "--out": output = Next(); break;
                    case "--root": root = Next(); break;
                    case "--approve": approve = true; break;
                    case "--allow-approximate": approximate = true; break;
                    case "--ifc-schema": ifcSchema = Next(); break;
                    case "--ids": idsPath = Next(); break;
                    case "--unit": millimeters = Next() switch { "mm" => 1, "cm" => 10, "m" => 1000, _ => throw new ArgumentException("Unknown unit.") }; break;
                    default: throw new ArgumentException($"Unknown option {option}.");
                }
            }
            if (import && (recipeFile || id != null)) throw new ArgumentException("Import accepts a single STEP/BREP/IGES file.");
            if (recipeFile && id != null) throw new ArgumentException("A recipe represents a single body; --id is only for graph input.");
            if (!export && (output != null || approve || approximate)) throw new ArgumentException("Output options require geometry-export.");
            GeometryExchangeFormat? format = null;
            bool ifc = false;
            if (export)
            {
                if (!approve) throw new GeometryKernelException("approval_required", "Geometry export requires explicit L2 --approve.");
                if (output == null) throw new ArgumentException("Specify --out <path>.");
                output = ValidateExportPath(root, output);
                ifc = Path.GetExtension(output).Equals(".ifc",StringComparison.OrdinalIgnoreCase);
                if (!ifc) format = Path.GetExtension(output).ToLowerInvariant() switch
                {
                    ".step" or ".stp" => GeometryExchangeFormat.Step,
                    ".stl" => GeometryExchangeFormat.Stl,
                    ".obj" => GeometryExchangeFormat.Obj,
                    ".glb" => GeometryExchangeFormat.Glb,
                    ".brep" => GeometryExchangeFormat.Brep,
                    ".iges" or ".igs" => GeometryExchangeFormat.Iges,
                    _ => throw new ArgumentException("Unsupported geometry export extension.")
                };
            }
            if (idsPath != null && (!import || !Path.GetExtension(input).Equals(".ifc",StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("IDS checks require IFC import.");
            if (!ifc && seen.Contains("--ifc-schema")) throw new ArgumentException("--ifc-schema requires .ifc export.");
            if(import && Path.GetExtension(input).Equals(".ifc",StringComparison.OrdinalIgnoreCase))
            {
                if(seen.Contains("--unit")) throw new ArgumentException("IFC uses declared length units; --unit is not applicable.");
                using var file=File.OpenRead(input);var model=IfcTessellatedImport.Read(file);
                IfcIdsReport? ids=null;if(idsPath!=null){using var idsFile=File.OpenRead(idsPath);ids=IfcIdsChecks.Check(model,idsFile);}
                // Bounded metadata and statistics, not enormous mesh buffers on stdout. Import API retains mesh.
                var products=model.Products.Select(p=>new {p.GlobalId,p.IfcType,p.Name,p.Description,p.ObjectType,p.Tag,p.PredefinedType,p.SpatialPath,p.PropertySets,p.Closed,p.Bounds,p.Fidelity,triangleCount=p.Mesh.TriangleCount,vertexCount=p.Mesh.Positions.Count/3});
                Console.WriteLine(JsonSerializer.Serialize(new {model.Schema,model.SourceLengthUnit,model.SourceMillimetersPerUnit,model.Project,model.CoordinateUnit,model.Representation,products,ids},Json));
                return ids!=null&&!ids.Passed?1:0;
            }
            var body = import ? null : recipeFile ? new Body(ReadRecipe(input), "Recipe", null) : ReadBody(input, id);
            if (body?.Mesh is GeometryMesh directMesh)
            {
                var fingerprint = new GeometryKernelFingerprint("mesh","1",millimeters,1e-6,1e-9);
                var topology=MeshGeometryOps.CheckTopology(directMesh);
                double? volumeEstimate=topology.IsWatertight?Math.Abs(MeshGeometryOps.SignedVolume(directMesh)):null;
                if(export)
                {
                    if(!approximate)throw new GeometryKernelException("approximate_geometry","Direct mesh export requires --allow-approximate.");
                    byte[] meshBytes=ifc?IfcGeometryExchange.Write(directMesh,fingerprint,GeometryFidelity.Approximate,body.Id,body.Bim,ifcSchema):
                        MeshExchange.Export(directMesh,format!.Value,millimeters).Bytes.ToArray();
                    WriteApproved(root,output!,meshBytes);
                }
                Console.WriteLine(JsonSerializer.Serialize(new { kernel=fingerprint,fidelity=GeometryFidelity.Approximate,topology,volumeEstimate,exported=output,format=ifc?ifcSchema+" tessellated":format?.ToString() },Json));
                return 0;
            }
            using IGeometryKernel evaluator = kernel switch
            {
                "occt" => new GeometryWorkerKernel(worker, native),
                "basic" => new BasicGeometryKernel(),
                _ => throw new ArgumentException("Unknown geometry kernel.")
            };
            var settings = new GeometrySettings(MillimetersPerUnit: millimeters);
            var query = new GeometryQuery(IncludeMesh: ifc, ExportFormat: format);
            GeometryResult result;
            if (import)
            {
                if(evaluator is not GeometryWorkerKernel workerKernel) throw new GeometryKernelException("unsupported_format", "Native import requires OCCT.");
                var inputFormat=Path.GetExtension(input).ToLowerInvariant() switch { ".step" or ".stp"=>GeometryExchangeFormat.Step,".brep"=>GeometryExchangeFormat.Brep,".iges" or ".igs"=>GeometryExchangeFormat.Iges,_=>throw new ArgumentException("Only STEP/BREP/IGES import is supported.") };
                using var file=File.OpenRead(input);
                if(file.Length<=0||file.Length>32*1024*1024)throw new GeometryKernelException("geometry_budget_exceeded","Import exceeds 32 MiB or is empty.");
                var data=new byte[(int)file.Length];int pos=0;while(pos<data.Length){int count=file.Read(data,pos,data.Length-pos);if(count==0)throw new EndOfStreamException();pos+=count;}
                result=workerKernel.ImportAsync(new GeometryArtifact(inputFormat,GeometryFidelity.ExactBRep,data),query,settings).GetAwaiter().GetResult();
            }
            else result = evaluator.EvaluateAsync(body!.Recipe!, query, settings).GetAwaiter().GetResult();
            string? exportFidelity = null;
            if (export)
            {
                if (result.Fidelity == GeometryFidelity.Approximate && !approximate)
                    throw new GeometryKernelException("approximate_geometry", "Export of approximate input requires --allow-approximate; no file written.");
                byte[] bytes;
                if(ifc) { bytes=IfcGeometryExchange.Write(result,body!.Id,body.Bim,ifcSchema); exportFidelity="Tessellated"; }
                else
                {
                    var artifact=result.Artifact??throw new GeometryKernelException("artifact_unavailable","Kernel did not return the requested format.");
                    if(artifact.Format!=format)throw new GeometryKernelException("artifact_mismatch","Kernel returned a different format.");
                    if(artifact.Fidelity==GeometryFidelity.Approximate&&!approximate&&format is not (GeometryExchangeFormat.Stl or GeometryExchangeFormat.Obj or GeometryExchangeFormat.Glb))
                        throw new GeometryKernelException("approximate_geometry","Approximate B-Rep export requires --allow-approximate.");
                    exportFidelity=artifact.Fidelity.ToString();
                    bytes=artifact.Bytes.ToArray();
                }
                WriteApproved(root,output!,bytes);
            }
            Console.WriteLine(JsonSerializer.Serialize(new { result.Kernel, result.Fidelity, result.Mass, exported = output, exportFidelity, format = ifc ? ifcSchema + " tessellated" : format?.ToString() }, Json));
            return 0;
        }
        catch (GeometryKernelException e) { Console.Error.WriteLine($"[{e.Code}] {e.Message}"); return 1; }
        catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 2; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or GraphException or InvalidOperationException)
        { Console.Error.WriteLine(e.Message); return 1; }
    }

    public static int Compare(string[] args)
    {
        try
        {
            if(args.Length<3)throw new ArgumentException("geometry-compare <left-recipe.json> <right-recipe.json> [--worker <dll>] [--native <library>] [--unit mm|cm|m]");
            string worker=Path.Combine(AppContext.BaseDirectory,"Graph.Geometry.Worker.dll");string? native=null;double scale=1;
            var seen=new HashSet<string>(StringComparer.Ordinal);
            for(int i=3;i<args.Length;i++)
            {
                string flag=args[i];if(!seen.Add(flag)||i+1>=args.Length)throw new ArgumentException("Missing or duplicate option "+flag);
                string value=args[++i];
                switch(flag)
                {
                    case "--worker":worker=Path.GetFullPath(value);break;
                    case "--native":native=Path.GetFullPath(value);break;
                    case "--unit":scale=value switch {"mm"=>1,"cm"=>10,"m"=>1000,_=>throw new ArgumentException("Unknown unit.")};break;
                    default:throw new ArgumentException("Unknown option "+flag);
                }
            }
            using var evaluator=new GeometryWorkerKernel(worker,native);
            var result=evaluator.CompareAsync(ReadRecipe(args[1]),ReadRecipe(args[2]),new GeometrySettings(MillimetersPerUnit:scale)).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(result,Json));return 0;
        }
        catch(GeometryKernelException e){Console.Error.WriteLine($"[{e.Code}] {e.Message}");return 1;}
        catch(ArgumentException e){Console.Error.WriteLine(e.Message);return 2;}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException){Console.Error.WriteLine(e.Message);return 1;}
    }

    private static GeometryRecipe ReadRecipe(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 1024 * 1024) throw new GeometryKernelException("geometry_budget_exceeded", "Recipe exceeds 1 MiB.");
        return JsonSerializer.Deserialize<GeometryRecipe>(stream, Json) ?? throw new GeometryKernelException("invalid_recipe", "Recipe is empty.");
    }

    private sealed record Body(GeometryRecipe? Recipe,string Id,BimMetadata? Bim,GeometryMesh? Mesh=null);
    private static Body ReadBody(string path, string? id)
    {
        var graph = GraphEngine.Load(path);
        graph.RequireComplete("экспорт/расчёт геометрии");
        var bodies = graph.Boxes3D.Select(b => (b.Id, (object)b))
            .Concat(graph.Extrusions3D.Select(b => (b.Id, (object)b)))
            .Concat(graph.Solids3D.Select(b => (b.Id, (object)b))).ToList();
        // A typed native recipe output is not a legacy geometry DTO. Read it without changing output identity.
        foreach (var recipeOutput in graph.GeometryRecipes) bodies.Add((recipeOutput.Id, (object)recipeOutput.Recipe));
        foreach (var mesh in graph.GeometryMeshes) bodies.Add((mesh.Id, (object)mesh.Mesh));
        var selected = id == null ? bodies : bodies.Where(b => b.Id == id).ToList();
        if (selected.Count != 1) throw new GeometryKernelException("select_body", "Select exactly one solid output with --id; no output is silently dropped.");
        var value=selected[0].Item2;
        if(value is GeometryMesh meshValue)return new Body(null,selected[0].Id,null,meshValue);
        var recipe=value is GeometryRecipe direct?direct:GeometryRecipe.FromGeometry(value);
        var bim=value switch { Box3 b=>b.Bim, Extrusion3 e=>e.Bim, SolidOp3 s=>s.Bim, _=>null };
        return new Body(recipe,selected[0].Id,bim);
    }

    internal static void WriteApproved(string root,string output,byte[] bytes)
    {
        output=ValidateExportPath(root,output);
        string temporary = Path.Combine(Path.GetDirectoryName(output)!, ".nvp-export-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using(var stream = new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            { stream.Write(bytes);stream.Flush(true); }
            ValidateExportPath(root,output);
            File.Move(temporary,output,overwrite:false);
        }
        finally { if(File.Exists(temporary))File.Delete(temporary); }
    }

    // Geometry writes are intentionally stricter than ordinary path normalization: no symlinks/junctions,
    // no implicit parent creation, no overwrite, and Linux case-sensitive containment.
    internal static string ValidateExportPath(string root, string output)
    {
        string rootFull = Path.GetFullPath(root);
        string full = Path.GetFullPath(output);
        string relative = Path.GetRelativePath(rootFull, full);
        if (relative == "." || Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            throw new GeometryKernelException("access_denied", "Output is outside allowed root.");
        string? parent = Path.GetDirectoryName(full);
        if (parent == null || !Directory.Exists(rootFull) || !Directory.Exists(parent))
            throw new GeometryKernelException("invalid_path", "The root and output directory must already exist.");
        for (DirectoryInfo? dir = new(parent); dir != null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new GeometryKernelException("access_denied", "Symbolic links and junctions are not allowed in export paths.");
        if (File.Exists(full) || Directory.Exists(full) || new FileInfo(full).LinkTarget != null)
            throw new GeometryKernelException("file_exists", "Export does not overwrite an existing file.");
        return full;
    }
}
