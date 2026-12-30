using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Graph.Core;
using static Graph.Editor.Wpf.Ui;

namespace Graph.Editor.Wpf;

// WPF depth-buffered viewport. Expensive geometry/tessellation and Freezable
// preparation occur on a worker thread; only immutable buffers enter WPF UI.
internal sealed class ShadedViewport : Grid
{
    private sealed record RenderBody(PreviewBody Source, MeshGeometry3D Mesh);
    private sealed record RenderSnapshot(PreviewScene Scene, IReadOnlyList<RenderBody> Bodies);
    private readonly Viewport3D viewport = new();
    private readonly TextBlock status = Label("", 10, Muted);
    private readonly TextBlock picked = Label("", 10, Gold);
    private readonly ModelVisual3D geometryVisual = new();
    private readonly Dictionary<GeometryModel3D, RenderBody> models = new();
    private readonly IGeometryKernel? kernel;
    private PreviewScene? baseScene;
    private RenderSnapshot? current;
    private GraphResult? source;
    private string[] hidden = Array.Empty<string>();
    private string? selected;
    private string? selectedBody;
    private bool isolate;
    private Point start;
    private bool orbiting, panning;
    private double yaw = 45, pitch = 25, zoom = 1;
    private Vector3D pan;
    private Rect3D sceneBounds = Rect3D.Empty;
    private int generation;
    private CancellationTokenSource? computation;
    private bool loadedOnce;
    private bool native;
    private string sectionAxis = "";
    private double sectionFraction = .5;
    private string[] diagnostics = Array.Empty<string>();
    private bool transparent, perspective;
    private PreviewClip? customSection;
    private static readonly Material BlueMaterial = MaterialOf(Color.FromRgb(83, 151, 202));
    private static readonly Material GoldenMaterial = MaterialOf(Color.FromRgb(235, 177, 69));
    private static readonly Material Translucent = MaterialOf(Color.FromArgb(110,83,151,202));
    private static readonly Material GoldTranslucent = MaterialOf(Color.FromArgb(150,235,177,69));
    public event Action<string?>? NodePicked;
    public event Action<string?>? BodyPicked;
    internal int RenderedTriangles => current?.Scene.TriangleCount ?? 0;
    internal string Caption => status.Text;

    public ShadedViewport(IGeometryKernel? kernel = null)
    {
        this.kernel = kernel;
        native = kernel != null;
        Background = Board;
        ClipToBounds = true;
        var lights = new Model3DGroup();
        lights.Children.Add(new AmbientLight(Color.FromRgb(80, 85, 90)));
        lights.Children.Add(new DirectionalLight(Colors.White, new Vector3D(-1,-1,-2)));
        lights.Children.Add(new DirectionalLight(Color.FromRgb(112,145,175), new Vector3D(1,.7,-.2)));
        viewport.Children.Add(new ModelVisual3D { Content = lights });
        viewport.Children.Add(geometryVisual);
        viewport.ClipToBounds = true;
        Children.Add(viewport);
        var overlay = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6), IsHitTestVisible = false };
        status.TextWrapping = TextWrapping.Wrap;
        status.Text = "Нет затенённой геометрии";
        picked.TextWrapping = TextWrapping.Wrap;
        overlay.Children.Add(status);
        overlay.Children.Add(picked);
        Children.Add(overlay);
        MouseDown += BeginDrag;
        MouseMove += Drag;
        MouseUp += EndDrag;
        LostMouseCapture += (_,_) => { orbiting = false; panning = false; moved = false; };
        MouseWheel += (_,e) => { zoom = Math.Clamp(zoom * Math.Pow(1.15,e.Delta/120.0),.03,40); UpdateCamera(); e.Handled=true; };
        SizeChanged += (_,_) => UpdateCamera();
        Unloaded += (_,_) => CancelComputation(clear:true);
        Loaded += (_,_) =>
        {
            if (loadedOnce && source != null && baseScene == null) StartBuild();
            loadedOnce = true;
        };
        UpdateCamera();
    }

    internal bool NativeAvailable => kernel != null;
    internal bool NativeMode
    {
        get => native;
        set
        {
            if (native == value) return;
            native = value;
            StartBuild();
        }
    }
    internal bool IsPerspective
    { get => perspective; set { perspective=value; UpdateCamera(); } }
    internal bool Transparent
    {
        get => transparent;
        set { transparent = value; UpdateMaterials(); }
    }
    internal bool IsolateSelected
    {
        get => isolate;
        set
        {
            if (isolate == value) return;
            isolate = value;
            UpdateMaterials();
        }
    }

    internal void Show(GraphResult? result, string? selectedNode, IReadOnlySet<string>? hiddenIds=null)
    {
        string[] nextHidden = hiddenIds?.OrderBy(x=>x,StringComparer.Ordinal).ToArray() ?? Array.Empty<string>();
        bool changed = !ReferenceEquals(source,result) || !hidden.SequenceEqual(nextHidden);
        if (selected != selectedNode) selectedBody=null;
        selected = selectedNode;
        if(changed)
        {
            source = result;
            hidden = nextHidden;
            picked.Text = "";
            selectedBody=null;
            StartBuild();
        }
        else UpdateMaterials();
    }

    internal void SetSection(string axis,double fraction)
    {
        if(axis != "" && axis != "X" && axis != "Y" && axis != "Z") throw new ArgumentException("Недопустимая ось сечения.");
        customSection=null;
        sectionAxis = axis;
        sectionFraction=Math.Clamp(fraction,0,1);
        if(baseScene != null) StartRender(baseScene);
    }
    internal void SetCustomSection(Point3 normal,double offset)
    {
        double n=Math.Sqrt(normal.X*normal.X+normal.Y*normal.Y+normal.Z*normal.Z);
        if (!(n>1e-12) || !double.IsFinite(n) || !double.IsFinite(offset))
            throw new ArgumentException("Некорректная плоскость сечения.");
        customSection=new PreviewClip(new(normal.X/n,normal.Y/n,normal.Z/n),offset);
        sectionAxis="";if(baseScene!=null)StartRender(baseScene);
    }
    internal void ResetCamera()
    { yaw=45;pitch=25;zoom=1;pan=new Vector3D();UpdateCamera(); }
    internal void ZoomToSelection()
    {
        if(selected==null||current==null) return;
        var bounds = Bounds(current.Bodies.Where(b=>b.Source.NodeId==selected));
        if(bounds.IsEmpty) return;
        // Shift the scene center to selected bounds, preserving main scene scale
        // and conservative projection bounds for the near plane.
        var center=Center(sceneBounds);
        var sel=Center(bounds);
        pan=sel-center;
        double selectedSize=Math.Max(1e-6,Diagonal(bounds));
        zoom=Math.Clamp(Diagonal(sceneBounds)/selectedSize,.03,40);
        UpdateCamera();
    }

    private void StartBuild()
    {
        CancelComputation(clear:true);
        computation = new CancellationTokenSource();
        CancellationToken ct = computation.Token;
        int id=++generation;
        var snapshot=source;
        var hiddenSnapshot=new HashSet<string>(hidden,StringComparer.Ordinal);
        bool exact=native;
        status.Text=exact?"Расчёт сетки ядром…":"Построение сетки предпросмотра…";
        _=BuildAsync();
        async Task BuildAsync()
        {
            try
            {
                var output=await Task.Run(async ()=>
                {
                    var visible=PreviewVisibility.Visible(snapshot,hiddenSnapshot);
                    if(exact)
                    {
                        if(kernel==null) throw new GeometryKernelException("kernel_unavailable","Нативное ядро не подключено.");
                        var result=await KernelPreviewGeometry.BuildAsync(visible,kernel,ct).ConfigureAwait(false);
                        return (result.Scene,result.Diagnostics.ToArray(),Bounds(result.Scene));
                    }
                    var basic=PreviewMeshBuilder.Build(visible,ct);
                    return (basic,Array.Empty<string>(),Bounds(basic));
                },ct);
                if(id!=generation||ct.IsCancellationRequested) return;
                baseScene=output.Item1;
                diagnostics=output.Item2;
                sceneBounds=output.Item3;
                ResetCamera();
                StartRender(output.Item1);
            }
            catch(OperationCanceledException) { }
            catch(Exception ex)
            {
                if(id!=generation||ct.IsCancellationRequested)return;
                // Failure is displayed; there is no automatic Basic substitution.
                status.Text="Ошибка 3D: "+ex.Message;
                status.ToolTip=ex.GetType().Name;
            }
        }
    }

    private void StartRender(PreviewScene scene)
    {
        CancelComputation(clear:false);
        computation=new CancellationTokenSource();
        CancellationToken ct=computation.Token;
        int id=++generation;
        PreviewClip? section=SectionPlane(sceneBounds);
        status.Text="Подготовка буферов…";
        _=RenderAsync();
        async Task RenderAsync()
        {
            try
            {
                var snapshot=await Task.Run(()=>
                {
                    var clipped=PreviewMeshBuilder.Section(scene,section,ct);
                    var render=new List<RenderBody>(clipped.Bodies.Count);
                    foreach(var body in clipped.Bodies)
                    {
                        ct.ThrowIfCancellationRequested();
                        var vertices=new Point3DCollection(body.Triangles.Count*3);
                        var indices=new Int32Collection(body.Triangles.Count*3);
                        var normals=new Vector3DCollection(body.Triangles.Count*3);
                        foreach(var tri in body.Triangles)
                        {
                            int ofs=vertices.Count;
                            var a=Point(tri.A);var b=Point(tri.B);var c=Point(tri.C);
                            var n=Vector3D.CrossProduct(b-a,c-a);
                            if(n.LengthSquared==0 || !double.IsFinite(n.LengthSquared)) n=new Vector3D(0,0,1);
                            else n.Normalize();
                            vertices.Add(a);vertices.Add(b);vertices.Add(c);
                            normals.Add(n);normals.Add(n);normals.Add(n);
                            indices.Add(ofs);indices.Add(ofs+1);indices.Add(ofs+2);
                        }
                        var mesh=new MeshGeometry3D { Positions=vertices, Normals=normals, TriangleIndices=indices };
                        mesh.Freeze();
                        render.Add(new RenderBody(body,mesh));
                    }
                    return new RenderSnapshot(clipped,render.AsReadOnly());
                },ct);
                if(id!=generation||ct.IsCancellationRequested)return;
                current=snapshot;
                var group=new Model3DGroup();
                models.Clear();
                foreach(var body in snapshot.Bodies)
                {
                    var model=new GeometryModel3D(body.Mesh,BlueMaterial) { BackMaterial=BlueMaterial };
                    models.Add(model,body);
                    group.Children.Add(model);
                }
                geometryVisual.Content=group;
                UpdateMaterials();
                string fidelity=string.Join(", ",snapshot.Bodies.Select(b=>b.Source.Fidelity).Distinct(StringComparer.Ordinal));
                if(fidelity.Length==0)fidelity=native?"Ядро":"Basic";
                if (!native && source?.GeometryRecipes.Count > 0) fidelity += " (B-Rep требует ядра)";
                status.Text=$"{fidelity} · {snapshot.Bodies.Count} тел · {snapshot.Scene.TriangleCount} треуг.";
                if(section!=null)status.Text+=" · сечение без крышки";
                if(source?.IsPartial==true)status.Text+=" · частичный Freeze";
                if(snapshot.Scene.Unsupported>0)status.Text+=$" · вне затенения: {snapshot.Scene.Unsupported} (см. каркас)";
                if(snapshot.Scene.LimitSkipped>0)status.Text+=$" · лимит: {snapshot.Scene.LimitSkipped}";
                if(diagnostics.Length>0)status.Text+=" · ошибки ядра: "+diagnostics.Length;
                status.ToolTip=diagnostics.Length>0?string.Join(Environment.NewLine,diagnostics):status.Text;
                UpdateCamera();
            }
            catch(OperationCanceledException){ }
            catch(Exception ex){if(id==generation&&!ct.IsCancellationRequested)status.Text="Ошибка предпросмотра: "+ex.Message;}
        }
    }

    private PreviewClip? SectionPlane(Rect3D bounds)
    {
        if(customSection!=null)return customSection;
        if(bounds.IsEmpty)return null;
        return sectionAxis switch
        {
            "X"=>new PreviewClip(new(1,0,0),bounds.X+bounds.SizeX*sectionFraction),
            "Y"=>new PreviewClip(new(0,1,0),bounds.Y+bounds.SizeY*sectionFraction),
            "Z"=>new PreviewClip(new(0,0,1),bounds.Z+bounds.SizeZ*sectionFraction),
            _=>null
        };
    }

    private void UpdateMaterials()
    {
        if(current==null)return;
        var group=geometryVisual.Content as Model3DGroup;
        if(group==null)return;
        group.Children.Clear();
        foreach(var (model,body) in models)
        {
            bool chosen=selectedBody!=null?body.Source.Id==selectedBody:selected!=null&&body.Source.NodeId==selected;
            if(isolate&&selected!=null&&!chosen)continue;
            var material=transparent?(chosen?GoldTranslucent:Translucent):(chosen?GoldenMaterial:BlueMaterial);
            model.Material=material;model.BackMaterial=material;
            group.Children.Add(model);
        }
    }

    private static Material MaterialOf(Color c)
    {
        var brush=new SolidColorBrush(c);brush.Freeze();
        var material=new DiffuseMaterial(brush);material.Freeze();return material;
    }
    private static Point3D Point(Point3 p)=>new(p.X,p.Y,p.Z);
    private static Rect3D Bounds(IEnumerable<RenderBody> bodies)
    {
        Rect3D bounds=Rect3D.Empty;
        foreach(var body in bodies) bounds.Union(body.Mesh.Bounds);
        return bounds;
    }
    private static Rect3D Bounds(PreviewScene scene)
    {
        Rect3D bounds=Rect3D.Empty;
        foreach(var b in scene.Bodies)
            foreach(var t in b.Triangles)
            {bounds.Union(Point(t.A));bounds.Union(Point(t.B));bounds.Union(Point(t.C));}
        return bounds;
    }
    private static Point3D Center(Rect3D b)=>b.IsEmpty?new Point3D():new(b.X+b.SizeX*.5,b.Y+b.SizeY*.5,b.Z+b.SizeZ*.5);
    private static double Diagonal(Rect3D b)=>b.IsEmpty?1:Math.Max(1e-6,Math.Sqrt(b.SizeX*b.SizeX+b.SizeY*b.SizeY+b.SizeZ*b.SizeZ));
    private void UpdateCamera()
    {
        var center=Center(sceneBounds)+pan;
        double d=Diagonal(sceneBounds),a=yaw*Math.PI/180,b=pitch*Math.PI/180;
        var away=new Vector3D(Math.Cos(a)*Math.Cos(b),Math.Sin(a)*Math.Cos(b),Math.Sin(b));
        double aspect=ActualHeight>0?Math.Max(.05,ActualWidth/ActualHeight):1;
        double width=d*1.25*Math.Max(1,aspect)/zoom;
        if (perspective)
        {
            const double fov=35;
            double distance=Math.Max(d*.05,width/(2*Math.Tan(fov*Math.PI/360)));
            var position=center+away*distance;
            viewport.Camera=new PerspectiveCamera(position,center-position,new Vector3D(0,0,1),fov)
            { NearPlaneDistance=Math.Max(d*.0001,1e-8),FarPlaneDistance=Math.Max(d*12,distance+d*4) };
        }
        else
        {
            var position=center+away*(d*3);
            viewport.Camera=new OrthographicCamera(position,center-position,new Vector3D(0,0,1),width)
            { NearPlaneDistance=Math.Max(d*.001,1e-8),FarPlaneDistance=d*12 };
        }
    }
    private void BeginDrag(object sender,MouseButtonEventArgs e)
    {
        if(e.ChangedButton==MouseButton.Left&&e.ClickCount==2){ResetCamera();e.Handled=true;return;}
        start=e.GetPosition(this);
        moved=false;
        orbiting=e.ChangedButton==MouseButton.Left;
        panning=e.ChangedButton is MouseButton.Middle or MouseButton.Right;
        if(orbiting||panning){CaptureMouse();e.Handled=true;}
    }
    private Point last;
    private bool moved;
    private void Drag(object sender,MouseEventArgs e)
    {
        if(!IsMouseCaptured)return;
        Point now=e.GetPosition(this);
        if(!moved&&(now-start).Length<4)return;
        Vector delta=now-(moved?last:start);last=now;moved=true;
        if(orbiting)
        {yaw+=delta.X*.6;pitch=Math.Clamp(pitch+delta.Y*.5,-85,85);}
        else if(panning&&viewport.Camera is ProjectionCamera camera&&ActualWidth>0)
        {
            Vector3D right=Vector3D.CrossProduct(camera.LookDirection,camera.UpDirection);
            if(right.LengthSquared>0)right.Normalize();
            Vector3D up=Vector3D.CrossProduct(right,camera.LookDirection);if(up.LengthSquared>0)up.Normalize();
            double width=camera is OrthographicCamera ortho?ortho.Width:camera.LookDirection.Length*2*Math.Tan(((PerspectiveCamera)camera).FieldOfView*Math.PI/360);
            pan+=right*(-delta.X*width/ActualWidth)+up*(delta.Y*width/ActualWidth);
        }
        UpdateCamera();
    }
    private void EndDrag(object sender,MouseButtonEventArgs e)
    {
        if(!IsMouseCaptured)return;
        bool pick=orbiting&&!moved;orbiting=panning=moved=false;
        ReleaseMouseCapture();
        if(pick)Pick(e.GetPosition(viewport));
        e.Handled=true;
    }
    private void Pick(Point p)
    {
        RayMeshGeometry3DHitTestResult? best=null;
        VisualTreeHelper.HitTest(viewport,null,h=>
        {
            if(h is RayMeshGeometry3DHitTestResult mesh && mesh.ModelHit is GeometryModel3D model && models.ContainsKey(model) &&
                (best==null||mesh.DistanceToRayOrigin<best.DistanceToRayOrigin))best=mesh;
            return HitTestResultBehavior.Continue;
        },new PointHitTestParameters(p));
        if(best==null){picked.Text="";selectedBody=null;selected=null;UpdateMaterials();BodyPicked?.Invoke(null);NodePicked?.Invoke(null);return;}
        var body=models[(GeometryModel3D)best.ModelHit].Source;
        int ix=best.VertexIndex1/3;
        string face=ix>=0&&ix<body.Triangles.Count?body.Triangles[ix].FaceIndex.ToString():"?";
        picked.Text=body.Id+" · грань/треугольник "+face;
        picked.ToolTip=body.Fidelity;
        selected=body.NodeId;
        selectedBody=body.Id;
        UpdateMaterials();
        BodyPicked?.Invoke(body.Id);
        NodePicked?.Invoke(selected);
    }
    internal void Deactivate()
    {
        CancelComputation(clear:true);
        source=null;hidden=Array.Empty<string>();
    }
    private void CancelComputation(bool clear)
    {
        generation++;
        var old=computation;computation=null;old?.Cancel();old?.Dispose();
        if(!clear)return;
        baseScene=null;current=null;models.Clear();geometryVisual.Content=null;
        sceneBounds=Rect3D.Empty;diagnostics=Array.Empty<string>();
    }
}
