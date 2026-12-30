using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Graph.Core;
using Graph.Editing;

namespace Graph.Cli;

internal static class SweepCommand
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy=JsonNamingPolicy.CamelCase,PropertyNameCaseInsensitive=true,MaxDepth=32 };
    public static int Run(string[] args)
    {
        try
        {
            bool sweep=args[0]=="graph-sweep";
            if(args.Length<2)throw new ArgumentException("graph-sweep <graph.json> --request <request.json> [--out <csv|json|xlsx> --root <dir> --approve] | graph-diagnose <graph.json> [--request <repair.json>]");
            string? request=null,output=null;string root=Directory.GetCurrentDirectory();bool approve=false;
            var flags=new HashSet<string>(StringComparer.Ordinal);
            for(int i=2;i<args.Length;i++)
            {
                string name=args[i];if(!flags.Add(name))throw new ArgumentException("Duplicate option "+name);
                string Next()=>++i<args.Length?args[i]:throw new ArgumentException("Missing option value.");
                switch(name)
                {
                    case "--request": request=Next();break;
                    case "--out": output=Next();break;
                    case "--root":root=Next();break;
                    case "--approve":approve=true;break;
                    default:throw new ArgumentException("Unknown option "+name);
                }
            }
            if(!sweep&&(output!=null||approve||flags.Contains("--root")))throw new ArgumentException("Diagnosis is read-only.");
            if(output!=null)
            {
                if(!approve)throw new GraphException("File export requires --approve.","approval_required");
                output=GeometryCommand.ValidateExportPath(root,output);
            }
            string graph=Read(args[1]);
            if(sweep)
            {
                if(request==null)throw new ArgumentException("Sweep requires --request.");
                var config=JsonSerializer.Deserialize<SweepRequest>(Read(request),Json)??throw new ArgumentException("Empty sweep request.");
                var report=ParameterSweepService.Run(graph,config);
                if(output!=null)
                {
                    byte[] payload;
                    switch(Path.GetExtension(output).ToLowerInvariant())
                    {
                        case ".csv":payload=Encoding.UTF8.GetBytes(TableExchange.ToCsv(report.Table));break;
                        case ".json":payload=Encoding.UTF8.GetBytes(TableExchange.ToJson(report.Table));break;
                        case ".xlsx": using(var stream=new MemoryStream()){TableExchange.WriteXlsx(report.Table,stream);payload=stream.ToArray();}break;
                        default:throw new ArgumentException("Expected csv, json or xlsx.");
                    }
                    GeometryCommand.WriteApproved(root,output,payload);
                }
                Console.WriteLine(JsonSerializer.Serialize(report,Json));return 0;
            }
            var repair=request==null?null:JsonSerializer.Deserialize<SweepRepair>(Read(request),Json);
            var diagnostic=GraphDiagnosticService.Diagnose(graph,repair);
            Console.WriteLine(JsonSerializer.Serialize(diagnostic,Json));return diagnostic.Valid?0:1;
        }
        catch(ArgumentException ex){Console.Error.WriteLine(ex.Message);return 2;}
        catch(Exception ex) when(ex is GraphException or GeometryKernelException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {Console.Error.WriteLine(ex.Message);return 1;}
    }
    private static string Read(string path)
    {
        using var file=File.OpenRead(path);if(file.Length>GraphEngine.MaxFileBytes)throw new GraphException("Input exceeds 1 MiB.","file_too_large");
        using var reader=new StreamReader(file,Encoding.UTF8);return reader.ReadToEnd();
    }
}
