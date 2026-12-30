using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Graph.Core;
using Graph.Geometry.Basic;
using Graph.Geometry.Occt;
using Graph.Geometry.Worker;

internal static class Program
{
    private static int _checks;
    private static readonly GeometrySettings Settings=new(LinearDeflection:0.05);
    private static readonly GeometryQuery MassOnly=new();
    private static void Check(bool condition,string label)
    {if(!condition)throw new Exception("Failed: "+label);Console.WriteLine("PASS  "+label);_checks++;}
    private static bool Close(double actual,double expected,double relative=1e-6)=>Math.Abs(actual-expected)<=relative*Math.Max(1,Math.Abs(expected));
    private static async Task Throws(string code,Func<Task> call)
    {
        try{await call();throw new Exception("Expected "+code);}
        catch(GeometryKernelException e){Check(e.Code==code,"reject "+code+" ("+e.Code+")");}
    }
    public static async Task<int> Main(string[] args)
    {
        try
        {
            var box=GeometryRecipe.Box(new Point3(0,0,0),10,10,10);
            var cylinder=GeometryRecipe.Cylinder(new Point3(5,5,0),2,10);
            var cut=GeometryRecipe.Boolean(GeometryOperation.Subtract,box,cylinder);
            using(var basic=new BasicGeometryKernel())
            {
                var result=await basic.EvaluateAsync(box,new GeometryQuery(IncludeMesh:true),Settings);
                Check(result.Fidelity==GeometryFidelity.Analytic&&Close(result.Mass.Volume,1000)&&result.Mesh?.TriangleCount==12,"Basic box analytic mass/tessellation");
                var topology=MeshGeometryOps.CheckTopology(result.Mesh!);
                Check(topology.IsWatertight&&Close(MeshGeometryOps.SignedVolume(result.Mesh!),1000),"mesh cube topology and signed volume");
                var plane=PlanarMeshOps.Delaunay(new[]{new Point2(0,0),new Point2(1,0),new Point2(1,1),new Point2(0,1)});
                Check(plane.TriangleCount==2&&!MeshGeometryOps.CheckTopology(plane).IsWatertight,"Delaunay square and open mesh boundary");
                var sites=new[]{new Point2(0.25,0.5),new Point2(0.75,0.5)};
                var vor=PlanarMeshOps.Voronoi(sites,new Point2(0,0),new Point2(1,1));
                Check(vor.Count==2&&Close(vor.Sum(p=>GeometryOps.PolygonArea(p.Points)),1),"Voronoi clipped cell coverage");
                Check(ReferenceEquals(plane,MeshGeometryOps.Smooth(plane,1,0.5))==false&&
                    MeshGeometryOps.Smooth(plane,1,0.5).Positions.SequenceEqual(plane.Positions),"smooth preserves open boundary");
                Check(MeshGeometryOps.Decimate(result.Mesh!,0.1).TriangleCount==12,"bounded grid mesh decimation");
                await Throws("mesh_not_watertight",()=>Task.FromResult(MeshGeometryOps.SignedVolume(plane)));
                Check(Close((await basic.EvaluateAsync(GeometryRecipe.Cone(new Point3(0,0,0),2,0,4),MassOnly,Settings)).Mass.Volume,16*Math.PI/3),"Basic cone with zero tip radius");
                await Throws("kernel_capability_unavailable",()=>basic.EvaluateAsync(cut,MassOnly,Settings));
                await Throws("unsupported_format",()=>basic.EvaluateAsync(box,new GeometryQuery(ExportFormat:GeometryExchangeFormat.Step),Settings));
                await Throws("invalid_geometry_settings",()=>basic.EvaluateAsync(box,MassOnly,new GeometrySettings(MaxTriangles:-1)));
            }
            try{new GeometryRecipe(GeometryOperation.Box,new[]{0.0,0,0,1,1,double.NaN});throw new Exception("NaN accepted");}
            catch(GeometryKernelException e){Check(e.Code=="invalid_recipe","nonfinite recipe refused");}
            string graphJson=@"{""version"":1,""nodes"":[{""id"":""zero"",""type"":""Number"",""value"":0},{""id"":""ten"",""type"":""Number"",""value"":10},{""id"":""two"",""type"":""Number"",""value"":2},{""id"":""o"",""type"":""Point3D"",""inputs"":{""x"":""zero"",""y"":""zero"",""z"":""zero""}},{""id"":""box"",""type"":""Solid.Box"",""inputs"":{""origin"":""o"",""width"":""ten"",""depth"":""ten"",""height"":""ten""}},{""id"":""drill"",""type"":""Solid.Cylinder"",""inputs"":{""origin"":""o"",""radius"":""two"",""height"":""ten""}},{""id"":""cut"",""type"":""Solid.Subtract"",""inputs"":{""a"":""box"",""b"":""drill""}}],""outputs"":[""cut""]}";
            var graph=GraphEngine.Evaluate(graphJson);
            Check(graph.Has3D&&graph.HasUnmaterializedGeometry&&graph.GeometryRecipes.Count==1&&
                graph.GeometryRecipes[0].Id=="cut"&&graph.GeometryRecipes[0].Recipe.Operation==GeometryOperation.Subtract&&graph.Solids3D.Count==0,
                "public JSON graph produces real recipe rather than a legacy AABB");
            string meshGraphJson=@"{""version"":1,""nodes"":[{""id"":""xs"",""type"":""CodeBlock"",""value"":""[0,1,1,0]""},{""id"":""ys"",""type"":""CodeBlock"",""value"":""[0,0,1,1]""},{""id"":""pts"",""type"":""PointsZip"",""inputs"":{""xs"":""xs"",""ys"":""ys""}},{""id"":""mesh"",""type"":""Mesh.Delaunay"",""inputs"":{""sites"":""pts""}}],""outputs"":[""mesh""]}";
            var meshGraph=GraphEngine.Evaluate(meshGraphJson);
            Check(meshGraph.HasUnmaterializedGeometry&&meshGraph.GeometryMeshes.Count==1&&meshGraph.GeometryMeshes[0].Mesh.TriangleCount==2,
                "public JSON mesh graph produces direct mesh output, not CAD geometry");
            var legacy=new Extrusion3("e",new[]{new Point2(0,0),new Point2(1,0),new Point2(1,1),new Point2(0,1)},0,2);
            Check(GeometryRecipe.FromGeometry(legacy).SourceFidelity==GeometryFidelity.Approximate,"legacy sampled profile does not claim exact fidelity");
            if(args.Length==0){Console.WriteLine("Native tests not requested; pass <native-library> <worker-dll>");return 0;}
            if(args.Length!=2)throw new Exception("Usage: Graph.Geometry.Tests <native-library> <worker-dll>");
            using(var native=new OcctGeometryKernel(args[0]))
            {
                var q=new GeometryQuery(IncludeMesh:true,ExportFormat:GeometryExchangeFormat.Step);
                var result=await native.EvaluateAsync(cut,q,Settings);
                Check(result.Fidelity==GeometryFidelity.ExactBRep&&result.IsValid==true&&Close(result.Mass.Volume,1000-40*Math.PI),"native exact cut volume and validity");
                Check(result.Inertia is not null&&result.Inertia.Ixx>0&&result.Inertia.Iyy>0&&result.Inertia.Izz>0,"native centroidal inertia tensor");
                Check(result.Bounds is not null&&Close(result.Bounds.Maximum.Z,10)&&result.Mesh?.TriangleCount>12,"native bounds and mesh");
                var roundtrip=await native.ImportAsync(result.Artifact!,MassOnly,Settings);
                Check(Close(roundtrip.Mass.Volume,result.Mass.Volume),"native STEP AP242 roundtrip");
                Check(Close((await native.EvaluateAsync(GeometryRecipe.Sphere(new Point3(0,0,0),3),MassOnly,Settings)).Mass.Volume,36*Math.PI),"native sphere");
                Check(Close((await native.EvaluateAsync(GeometryRecipe.Torus(new Point3(0,0,0),5,1),MassOnly,Settings)).Mass.Volume,10*Math.PI*Math.PI),"native torus");
                Check(Close((await native.EvaluateAsync(GeometryRecipe.Cone(new Point3(0,0,0),2,0,4),MassOnly,Settings)).Mass.Volume,16*Math.PI/3),"native cone");
                var loft=await native.EvaluateAsync(GeometryRecipe.CircleLoft(new Point3(0,0,0),2,new Point3(0,0,9),1),MassOnly,Settings);
                Check(Close(loft.Mass.Volume,21*Math.PI),"native analytic circle loft frustum");
                var sweep=await native.EvaluateAsync(GeometryRecipe.CircleSweep(new Point2(0,0),1,new[]{new Point3(0,0,0),new Point3(0,0,10)}),MassOnly,Settings);
                Check(Close(sweep.Mass.Volume,10*Math.PI),"native exact circular sweep");
                var square=new[]{new Point2(-1,-1),new Point2(1,-1),new Point2(1,1),new Point2(-1,1)};
                Check(Close((await native.EvaluateAsync(GeometryRecipe.PolygonPrism(square,0,10),MassOnly,Settings)).Mass.Volume,40),"native polygon prism");
                Check(Close((await native.EvaluateAsync(GeometryRecipe.PolygonLoft(square,0,square,10),MassOnly,Settings)).Mass.Volume,40),"native polygon loft");
                Check(Close((await native.EvaluateAsync(GeometryRecipe.PolygonSweep(square,new[]{new Point3(0,0,0),new Point3(0,0,10)}),MassOnly,Settings)).Mass.Volume,40),"native polygon sweep");
                var rounded=await native.EvaluateAsync(GeometryRecipe.Fillet(box,0.5),MassOnly,Settings);
                var chamfer=await native.EvaluateAsync(GeometryRecipe.Chamfer(box,0.5),MassOnly,Settings);
                Check(rounded.Mass.Volume<1000&&rounded.Mass.Volume>900&&chamfer.Mass.Volume<1000&&chamfer.Mass.Volume>900,"native fillet/chamfer remove real material");
                Check((await native.EvaluateAsync(GeometryRecipe.FromGeometry(legacy),MassOnly,Settings)).Fidelity==GeometryFidelity.Approximate,"native sampled legacy profile fidelity");
                var cm=await native.EvaluateAsync(box,MassOnly,new GeometrySettings(MillimetersPerUnit:10));
                Check(Close(cm.Mass.Volume,1000)&&Close(cm.Bounds!.Maximum.Z,10)&&cm.Kernel.MillimetersPerUnit==10,"native unit conversion");
                await Throws("unsupported_tolerance",()=>native.EvaluateAsync(box,MassOnly,new GeometrySettings(LinearTolerance:1e-5)));
                Check(native.LiveCounts()==(0U,0U),"native ownership released on success/error");
                for(int i=0;i<100;i++)await native.EvaluateAsync(cut,MassOnly,Settings);
                Check(native.LiveCounts()==(0U,0U),"100 managed/native boolean evaluations release every handle");
            }
            using(var worker=new GeometryWorkerKernel(args[1],args[0]))
            {
                var r=await worker.EvaluateAsync(cut,new GeometryQuery(IncludeMesh:true,ExportFormat:GeometryExchangeFormat.Step),Settings);
                Check(r.Fidelity==GeometryFidelity.ExactBRep&&Close(r.Mass.Volume,1000-40*Math.PI)&&r.Mesh!.TriangleCount>12&&r.Artifact!.Bytes.Count>500,"isolated worker binary mesh and STEP");
                var overlap=await worker.CompareAsync(box,cylinder,Settings);
                Check(Close(overlap.IntersectionVolume,40*Math.PI)&&Close(overlap.Distance,0),"native worker true volumetric intersection");
                var far=GeometryRecipe.Box(new Point3(15,0,0),5,5,5);
                var touch=GeometryRecipe.Box(new Point3(10,0,0),5,5,5);
                var disjoint=await worker.CompareAsync(box,far,Settings);
                var contact=await worker.CompareAsync(box,touch,Settings);
                Check(disjoint.IntersectionVolume==0&&Close(disjoint.Distance,5)&&contact.IntersectionVolume==0&&Close(contact.Distance,0),"native worker disjoint vs touching distinction");
                var cl=await GeometryClashDetector.DetectAsync(worker,new[]{box},new[]{cylinder,far,touch},Settings);
                Check(cl.Count==3&&cl[0].IsClash&&Close(cl[0].IntersectionVolume,40*Math.PI)&&!cl[1].IsClash&&!cl[2].IsClash,
                    "native clash matrix uses AABB negative prefilter, not estimated positive volumes");
                var rt=await worker.ImportAsync(r.Artifact!,MassOnly,Settings);Check(Close(rt.Mass.Volume,r.Mass.Volume),"isolated STEP import bytes");
                foreach(var format in new[]{GeometryExchangeFormat.Brep,GeometryExchangeFormat.Iges})
                {
                    var exported=await worker.EvaluateAsync(cut,new GeometryQuery(ExportFormat:format),Settings);
                    var imported=await worker.ImportAsync(exported.Artifact!,MassOnly,Settings);
                    Check(Close(imported.Mass.Volume,1000-40*Math.PI),"isolated "+format+" roundtrip");
                }
                var generated=await worker.EvaluateAsync(graph.GeometryRecipes[0].Recipe,MassOnly,Settings);
                Check(Close(generated.Mass.Volume,1000-10*Math.PI),"public graph recipe exact quarter-cylinder cut");
                var stl=(await worker.EvaluateAsync(box,new GeometryQuery(ExportFormat:GeometryExchangeFormat.Stl),Settings)).Artifact!;
                Check(stl.Bytes.Count==84+12*50&&stl.Fidelity==GeometryFidelity.Approximate,"binary STL export");
                var obj=(await worker.EvaluateAsync(box,new GeometryQuery(ExportFormat:GeometryExchangeFormat.Obj),Settings)).Artifact!;
                Check(System.Text.Encoding.UTF8.GetString(obj.Bytes.ToArray()).Contains("f 1//1"),"OBJ export");
                var glb=(await worker.EvaluateAsync(box,new GeometryQuery(ExportFormat:GeometryExchangeFormat.Glb),Settings)).Artifact!;
                Check(glb.Bytes.Take(4).SequenceEqual(new byte[]{0x67,0x6c,0x54,0x46})&&glb.Fidelity==GeometryFidelity.Approximate,"GLB export magic/fidelity");
                // This real OCCT operation is intentionally much longer than the kill delay.
                var large=GeometryRecipe.Box(new Point3(0,0,0),200,20,10);
                for(int i=0;i<35;i++)large=GeometryRecipe.Boolean(GeometryOperation.Subtract,large,
                    GeometryRecipe.Cylinder(new Point3(3+i*5,10,0),1,10));
                // Start the actual native computation, interrupt it, and verify the same client recovers.
                int busyId=worker.WorkerProcessId??throw new Exception("Worker not running");
                var running=worker.EvaluateAsync(large,MassOnly,Settings);
                await Task.Delay(40);
                Check(!running.IsCompleted,"worker is computing before forced termination");
                worker.TerminateWorker();
                await Throws("geometry_worker_failed",async()=>{await running;});
                Check(Close((await worker.EvaluateAsync(box,MassOnly,Settings)).Mass.Volume,1000)&&worker.WorkerProcessId!=busyId,
                    "worker forced during native operation and recovered");
                using(var during=new CancellationTokenSource())
                {
                    var cancellable=worker.EvaluateAsync(large,MassOnly,Settings,during.Token);
                    await Task.Delay(30);during.Cancel();
                    try{await cancellable;throw new Exception("Active cancellation failed");}
                    catch(OperationCanceledException){Check(true,"active worker cancellation");}
                }
                Check(Close((await worker.EvaluateAsync(box,MassOnly,Settings)).Mass.Volume,1000),"worker recovery after active cancellation");
                await Throws("geometry_timeout",async()=>{await worker.EvaluateAsync(large,MassOnly,new GeometrySettings(TimeoutMilliseconds:100));});
                Check(Close((await worker.EvaluateAsync(box,MassOnly,Settings)).Mass.Volume,1000),"watchdog timeout recovery");
                int id=worker.WorkerProcessId??throw new Exception("Worker not running");
                worker.TerminateWorker();
                // Ensure killed process is observed before issuing next request.
                await Task.Delay(300);
                var revived=await worker.EvaluateAsync(box,MassOnly,Settings);
                Check(worker.WorkerProcessId!=id&&Close(revived.Mass.Volume,1000),"process kill/restart");
                using(var cancelled=new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    try{await worker.EvaluateAsync(box,MassOnly,Settings,cancelled.Token);throw new Exception("Cancelled request succeeded");}
                    catch(OperationCanceledException){Check(true,"pre-cancelled request refused");}
                }
                await Throws("unsupported_tolerance",()=>worker.EvaluateAsync(box,MassOnly,new GeometrySettings(LinearTolerance:1e-5)));
                Check(Close((await worker.EvaluateAsync(box,MassOnly,Settings)).Mass.Volume,1000),"worker recovers after structured geometry failure");
            }
            Console.WriteLine($"{_checks} checks passed.");return 0;
        }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
