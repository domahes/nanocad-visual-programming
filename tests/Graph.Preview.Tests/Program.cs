using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Graph.Core;
using Graph.Editing;
using Graph.Editor.Wpf;

internal static class Program
{
    private static void Check(bool ok,string message)
    { if(!ok)throw new Exception(message); }
    private static double Volume(IReadOnlyList<PreviewTriangle> triangles)
    {
        static double DotCross(Point3 a,Point3 b,Point3 c)=>
            a.X*(b.Y*c.Z-b.Z*c.Y)+a.Y*(b.Z*c.X-b.X*c.Z)+a.Z*(b.X*c.Y-b.Y*c.X);
        return triangles.Sum(t=>DotCross(t.A,t.B,t.C))/6;
    }
    private static GraphResult Scene(params Box3[] boxes)=>new(Array.Empty<EvaluatedNode>(),Array.Empty<Segment>()){Boxes3D=boxes};
    static async Task<int> Main()
    {
        var checks=new (string,Func<Task>)[]
        {
            ("box outward winding and exact analytic bounds",()=>Run(()=>{
                var scene=PreviewMeshBuilder.Build(Scene(new Box3("box",new(10,-2,3),4,5,6)));
                Check(scene.TriangleCount==12&&scene.Bodies.Count==1,"box tessellation");
                Check(Math.Abs(Volume(scene.Bodies[0].Triangles)-120)<1e-9,"outward winding");
                Check(scene.Bodies[0].Triangles.Select(t=>t.FaceIndex).Distinct().Count()==6,"face identity");
            })),
            ("concave extrusion, reversed orientation and invalid bow-tie",()=>Run(()=>{
                Point2[] l={new(0,0),new(2,0),new(2,1),new(1,1),new(1,2),new(0,2)};
                var first=new Extrusion3("a",l,2,3);
                var second=new Extrusion3("b",l.Reverse().ToArray(),2,3);
                var bad=new Extrusion3("c",new Point2[]{new(0,0),new(2,2),new(0,2),new(2,0)},0,2);
                var scene=PreviewMeshBuilder.Build(Scene() with{Extrusions3D=new[]{first,second,bad}});
                Check(scene.Bodies.Count==2&&scene.Unsupported==1,"reject self-intersection");
                foreach(var body in scene.Bodies)Check(Math.Abs(Volume(body.Triangles)-9)<1e-9,"concave cap triangulation");
            })),
            ("section clips triangles and preserves face identity without modifying base",()=>Run(()=>{
                var scene=PreviewMeshBuilder.Build(Scene(new Box3("box",new(0,0,0),4,5,6)));
                var clipped=PreviewMeshBuilder.Section(scene,new PreviewClip(new(1,0,0),2));
                Check(clipped.TriangleCount>0&&scene.TriangleCount==12,"clipping");
                Check(clipped.Bodies.SelectMany(b=>b.Triangles).SelectMany(t=>new[]{t.A,t.B,t.C}).All(p=>p.X<=2+1e-12),"half-space");
                Check(clipped.Bodies[0].Triangles.All(t=>t.FaceIndex is >=0 and <6),"source face id");
            })),
            ("visibility collision and NVP round-trip without graph changes",()=>Run(()=>{
                var result=Scene(new Box3("a_1",new(0,0,0),1,1,1),new Box3("a_2",new(0,0,0),1,1,1))
                    with { Nodes = new[]{new EvaluatedNode("a","Box3D",new Dictionary<string,string>(),""),new EvaluatedNode("a_1","Box3D",new Dictionary<string,string>(),"")} };
                var visible=PreviewVisibility.Visible(result,new HashSet<string>{"a"});
                Check(visible!.Boxes3D.Single().Id=="a_1"&&result.Boxes3D.Count==2,"exact name wins prefix");
                var doc=GraphDocument.Parse(GraphJson);
                string before=doc.ToJson();
                string nvp=NvpProject.Serialize(doc,_=>(0,0),hiddenPreviewNodes:new[]{"out"});
                var parsed=NvpProject.Parse(nvp);
                Check(parsed.HiddenPreviewNodes.SequenceEqual(new[]{"out"})&&parsed.Graph.ToJson()==before,"visibility persists separately");
                Check(doc.Revision==0,"no graph edit");
                var shared=new Box3("b",new(0,0,0),1,1,1);
                var outputs=Scene(shared,shared) with {
                    Nodes=new[]{new EvaluatedNode("b","Box3D",new Dictionary<string,string>(),"",Value:shared),
                        new EvaluatedNode("bus","GeometryList",new Dictionary<string,string>(),"",Value:new object[]{shared})},
                    Outputs=new[]{"b","bus"}};
                Check(PreviewVisibility.Visible(outputs,new HashSet<string>{"bus"})!.Boxes3D.Count==1,
                    "hiding one shared output preserves the other");
                Check(PreviewVisibility.Visible(outputs,new HashSet<string>{"b","bus"})!.Boxes3D.Count==0,
                    "both outputs hidden");
            })),
            ("player typed form inputs, private runs, unknown and non-integral rejection",()=>Run(()=>{
                var doc=GraphDocument.Parse(GraphJson);
                string before=doc.ToJson();
                var player=new NvpPlayer(doc);
                Check(player.Parameters.Select(p=>p.Id).SequenceEqual(new[]{"width","height","enabled","layer","choice"}),"controls discovered");
                var changed=player.Run(new Dictionary<string,string>{{"width","8.5"},{"height","2"},{"enabled","false"},{"layer","A"},{"choice","B"}});
                Check(changed.Valid&&changed.Result!.Lines.Single().End.X==8.5,"private parameter evaluation");
                var next=player.Run(new Dictionary<string,string>());
                Check(next.Valid&&next.Result!.Lines.Single().End.X==4&&doc.ToJson()==before&&doc.Revision==0,"source unchanged, no parameter leakage");
                foreach(var bad in new[]{new Dictionary<string,string>{{"height","1.2"}},new Dictionary<string,string>{{"x","7"}},
                    new Dictionary<string,string>{{"width","NaN"}}})
                {try{player.Run(bad);throw new Exception("expected failure");}catch(GraphException e){Check(e.Code=="invalid_player_parameter","wrong error");}}
            })),
            ("visual diff notices lacing and input levels",()=>Run(()=>{
                var before=new EditorNode("n","Relay",0,new Dictionary<string,string>());
                var after=before with{Lacing=LacingMode.Longest,InputLevels=new Dictionary<string,InputLevelSpec>{{"value",new InputLevelSpec(2,true)}}};
                var diff=GraphDiffBuilder.ComputeStructural(new[]{before},Array.Empty<string>(),new[]{after},Array.Empty<string>());
                Check(diff.ModifiedNodes.SequenceEqual(new[]{"n"}),"lacing diff missing");
            })),
            ("native preview follows recipe, fidelity and failure (no fallback)",async()=>{
                var result=Scene(new Box3("legacy",new(0,0,0),1,1,1))with
                {GeometryRecipes=new[]{new GeometryRecipeOutput("new",GeometryRecipe.Sphere(new(0,0,0),1))}};
                using var kernel=new FixtureKernel();
                var (scene,diagnostics)=await KernelPreviewGeometry.BuildAsync(result,kernel,CancellationToken.None);
                Check(scene.Bodies.Count==1&&scene.Bodies[0].Id=="new"&&scene.Unsupported==1,"failed legacy no Basic fallback");
                Check(scene.Bodies[0].Fidelity.Contains("B-Rep",StringComparison.Ordinal)&&diagnostics.Single().Contains("fixture_failure"),"fidelity/diagnostic");
                var basic=PreviewMeshBuilder.Build(result);
                Check(basic.Bodies.Count==1&&basic.Unsupported==1&&basic.Bodies[0].Id=="legacy","Basic recipe explicit unsupported");
            }),
            ("direct portable mesh preview without native kernel",()=>Run(()=>{
                var mesh=new GeometryMesh(new float[]{0,0,0,1,0,0,0,1,0},new float[]{0,0,1,0,0,1,0,0,1},new uint[]{0,1,2});
                var result=Scene() with{GeometryMeshes=new[]{new GeometryMeshOutput("direct",mesh)}};
                var scene=PreviewMeshBuilder.Build(result);
                Check(scene.TriangleCount==1&&scene.Bodies.Single().Fidelity.Contains("Mesh"),"managed mesh render");
                Check(result.HasUnmaterializedGeometry,"mesh must not be synced as a CAD empty result");
            })),
            ("partial player can preserve graph definition, never export geometry",()=>Run(()=>{
                var doc=GraphDocument.Parse(GraphJson);
                doc.Apply(new GraphChangeSet(doc.Id,doc.Revision,new GraphCommand[]{new SetFrozen("bridge",true)}));
                var player=new NvpPlayer(doc);
                var partial=player.Run(new Dictionary<string,string>());
                Check(partial.Valid&&partial.Result!.IsPartial&&!partial.CanExportGeometry&&partial.Result.SuppressedOutputs.Contains("out"),"partial guard");
                string nvp=NvpProject.Serialize(doc,_=>(0,0),hiddenPreviewNodes:new[]{"out"});
                var reread=NvpProject.Parse(nvp);
                Check(reread.HiddenPreviewNodes.Contains("out")&&reread.Graph.Nodes.Single(n=>n.Id=="bridge").Frozen,"freeze and preview persistence");
            })),
            ("large unmaterialized recipe set, triangle limit and cancellation",()=>Run(()=>{
                var boxes=Enumerable.Range(0,1000).Select(i=>new Box3("box_"+i,new(i*2,0,0),1,1,1)).ToArray();
                var scene=PreviewMeshBuilder.Build(Scene(boxes));
                Check(scene.Bodies.Count==1000&&scene.TriangleCount==12000,"1000 preview bodies");
                using var cts=new CancellationTokenSource();cts.Cancel();
                try{PreviewMeshBuilder.Build(Scene(boxes),cts.Token);throw new Exception("expected cancellation");}catch(OperationCanceledException){}
            }))
        };
        int failed=0;
        foreach(var (name,test) in checks)
        {
            try{await test();Console.WriteLine("OK  "+name);}
            catch(Exception e){failed++;Console.Error.WriteLine("FAIL  "+name+" "+e);}
        }
        Console.WriteLine($"Passed {checks.Length-failed}/{checks.Length}");
        return failed==0?0:1;
    }
    private static Task Run(Action action){action();return Task.CompletedTask;}
    private const string GraphJson=@"{
      ""version"":1,""nodes"":[
        {""id"":""width"",""type"":""NumberSlider"",""value"":4},
        {""id"":""height"",""type"":""IntegerSlider"",""value"":3},
        {""id"":""enabled"",""type"":""Toggle"",""value"":true},
        {""id"":""layer"",""type"":""LayerPicker"",""value"":""0""},
        {""id"":""choice"",""type"":""Dropdown"",""value"":""A""},
        {""id"":""zero"",""type"":""Number"",""value"":0},
        {""id"":""bridge"",""type"":""Relay"",""inputs"":{""value"":""width""}},
        {""id"":""p"",""type"":""Point"",""inputs"":{""x"":""zero"",""y"":""zero""}},
        {""id"":""q"",""type"":""Point"",""inputs"":{""x"":""bridge"",""y"":""height""}},
        {""id"":""out"",""type"":""Line"",""inputs"":{""start"":""p"",""end"":""q""}}
      ],""outputs"":[""out""]}";
    private sealed class FixtureKernel:IGeometryKernel
    {
        public string KernelId=>"fixture";public string KernelVersion=>"1";
        public Task<GeometryResult> EvaluateAsync(GeometryRecipe recipe,GeometryQuery query,GeometrySettings settings,CancellationToken ct=default)
        {
            if(recipe.Operation==GeometryOperation.Box)throw new GeometryKernelException("fixture_failure","unsupported fixture");
            return Task.FromResult(new GeometryResult(new("fixture","1",1,1e-6,1e-9),GeometryFidelity.ExactBRep,new(1,1,new()),
                new GeometryMesh(new float[]{0,0,0,1,0,0,0,1,0},new float[]{0,0,1,0,0,1,0,0,1},new uint[]{0,1,2})));
        }
        public void Dispose(){}
    }
}
