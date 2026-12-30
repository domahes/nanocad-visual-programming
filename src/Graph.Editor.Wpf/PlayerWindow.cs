using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Graph.Core;
using Graph.Editing;
using Graph.Geometry.Occt;
using Microsoft.Win32;
using static Graph.Editor.Wpf.Ui;

namespace Graph.Editor.Wpf;

/// <summary>Standalone parameter form. The graph editor remains untouched and
/// CAD application still goes through its separate reviewed HumanLocal flow.</summary>
internal sealed class PlayerWindow : Window
{
    private readonly NvpPlayer player;
    private readonly IGeometryKernel? kernel;
    private readonly ShadedViewport shaded;
    private readonly Projection wireframe=new();
    private readonly StackPanel inputs=new();
    private readonly TextBlock status=Label("Готово к запуску",12,Muted);
    private readonly Button run,stop,export,geometryExport;
    private readonly Dictionary<string,Func<string>> fields=new(StringComparer.Ordinal);
    private CancellationTokenSource? action;
    private PlayerRun? last;
    private bool busy;
    private bool closed;
    private string? selectedBody;
    public PlayerWindow(GraphDocument source, IGeometryKernel? geometryKernel = null)
    {
        player=new NvpPlayer(source);kernel=geometryKernel;
        shaded=new ShadedViewport(kernel);
        shaded.BodyPicked += id=>{selectedBody=id;UpdateButtons();};
        Title="NVP Player · параметрический граф";
        Width=900;Height=620;MinWidth=620;MinHeight=420;
        WindowStartupLocation=WindowStartupLocation.CenterScreen;
        Background=Ui.Panel;
        var root=new DockPanel { Margin=new Thickness(16) };
        status.TextWrapping=TextWrapping.Wrap;
        status.Margin=new Thickness(0,10,0,0);DockPanel.SetDock(status,Dock.Bottom);root.Children.Add(status);
        run=Tool("play","Выполнить отдельный экземпляр графа",()=>_ = RunAsync(),"Запуск",Green);
        stop=Tool("stop","Отменить расчёт или экспорт",()=>action?.Cancel(),"Стоп",Red);
        export=Tool("save","Экспорт параметризованного JSON после успешного расчёта",ExportJson,"JSON",Blue);
        geometryExport=Tool("export","Экспорт выбранного тела или сетки; требуется подтверждение L2",()=>_ = ExportGeometryAsync(),"3D-файл",Gold);
        var edit=Tool("open","Открыть результат в редакторе для проверки и синхронизации DWG",OpenEditor,"В редактор",Blue);
        var buttons=Row(run,stop,export,geometryExport,edit);
        DockPanel.SetDock(buttons,Dock.Top);root.Children.Add(buttons);
        inputs.Width=265;inputs.Margin=new Thickness(0,12,12,0);
        foreach(var parameter in player.Parameters)AddField(parameter);
        if(fields.Count==0)
        {
            var note=Label("У графа нет открытых параметров (NumberSlider, IntegerSlider, Toggle, LayerPicker, Dropdown).",12,Muted);
            note.TextWrapping=TextWrapping.Wrap;inputs.Children.Add(note);
        }
        var scroll=new ScrollViewer{Content=inputs,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        DockPanel.SetDock(scroll,Dock.Left);root.Children.Add(scroll);
        var grid=new Grid();
        grid.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        grid.RowDefinitions.Add(new RowDefinition());
        var mode=new CheckBox{Content="Затенение",IsChecked=true,Foreground=Text,Margin=new Thickness(4)};
        mode.Click+=(_,_)=>ShowPreview();
        var native=new CheckBox{Content="Подключённое ядро",IsEnabled=kernel!=null,IsChecked=kernel!=null,Foreground=Text,Margin=new Thickness(4)};
        native.Click+=(_,_)=>shaded.NativeMode=native.IsChecked==true;
        native.ToolTip=kernel!=null?"Нативная сетка, без автоматической подмены Basic":"Ядро не подключено";
        grid.Children.Add(Row(mode,native));
        var scene=new Grid{Background=Board};scene.Children.Add(wireframe);scene.Children.Add(shaded);
        Grid.SetRow(scene,1);grid.Children.Add(scene);root.Children.Add(grid);Content=root;
        UpdateButtons();ShowPreview();
        Closed+=(_,_)=>{closed=true;action?.Cancel();shaded.Deactivate();};

        void ShowPreview()
        {
            bool useShading=mode.IsChecked==true;
            shaded.Visibility=useShading?Visibility.Visible:Visibility.Collapsed;
            wireframe.Visibility=useShading?Visibility.Collapsed:Visibility.Visible;
            if(useShading)shaded.Show(last?.Result,null);else shaded.Deactivate();
        }
    }

    private void AddField(PlayerParameter parameter)
    {
        var label=Label(parameter.Id+" · "+parameter.Kind,13,Text,true);
        label.Margin=new Thickness(0,9,0,3);inputs.Children.Add(label);
        if(parameter.Kind==PlayerParameterKind.Boolean)
        {
            var check=new CheckBox { Content="Вкл", IsChecked=parameter.DefaultValue=="true",Foreground=Text };
            fields.Add(parameter.Id,()=>check.IsChecked==true?"true":"false");
            check.Click+=(_,_)=>InvalidateResult();
            inputs.Children.Add(check);return;
        }
        if(parameter.Kind is PlayerParameterKind.Layer or PlayerParameterKind.Choice)
        {
            var combo=new ComboBox{IsEditable=true,Text=parameter.DefaultValue,Margin=new Thickness(0,2,0,7)};
            if(parameter.Kind==PlayerParameterKind.Layer)
                foreach(string item in new[]{"0","BIM_Columns","BIM_Slabs","BIM_Braces","Wall"})combo.Items.Add(item);
            else if (parameter.DefaultValue.Length>0) combo.Items.Add(parameter.DefaultValue);
            combo.AddHandler(TextBox.TextChangedEvent,new TextChangedEventHandler((_,_)=>InvalidateResult()));
            combo.SelectionChanged+=(_,_)=>InvalidateResult();
            fields.Add(parameter.Id,()=>combo.Text);inputs.Children.Add(combo);return;
        }
        var text=Input();text.Text=parameter.DefaultValue;text.Margin=new Thickness(0,2,0,3);
        fields.Add(parameter.Id,()=>
        {
            // UI accepts current-culture decimal separators, while the execution
            // service uses one canonical culture-independent parameter format.
            if(double.TryParse(text.Text,NumberStyles.Float,CultureInfo.CurrentCulture,out double value)||
               double.TryParse(text.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out value))
                return value.ToString("R",CultureInfo.InvariantCulture);
            return text.Text;
        });
        inputs.Children.Add(text);
        text.TextChanged+=(_,_)=>InvalidateResult();
        if(double.TryParse(parameter.DefaultValue,NumberStyles.Float,CultureInfo.InvariantCulture,out double initial)
            &&double.IsFinite(initial)&&Math.Abs(initial)<1e12)
        {
            double span=Math.Max(parameter.Kind==PlayerParameterKind.Integer?10:1,Math.Abs(initial));
            bool integer=parameter.Kind==PlayerParameterKind.Integer;
            var slider=new Slider{Minimum=integer?Math.Floor(initial-span):initial-span,
                Maximum=integer?Math.Ceiling(initial+span):initial+span,Value=initial,
                IsSnapToTickEnabled=integer,TickFrequency=integer?1:span/100,Margin=new Thickness(0,0,0,7)};
            slider.ValueChanged+=(_,_)=>text.Text=slider.Value.ToString("R",CultureInfo.CurrentCulture);
            inputs.Children.Add(slider);
        }
    }

    private void InvalidateResult()
    {
        if(last==null)return;
        last=null;selectedBody=null;
        wireframe.Show(null,null);shaded.Show(null,null);
        status.Text="Параметры изменены: запустите граф перед экспортом.";
        UpdateButtons();
    }
    private void UpdateButtons()
    {
        run.IsEnabled=!busy;stop.IsEnabled=busy;inputs.IsEnabled=!busy;
        export.IsEnabled=!busy&&last?.Valid==true;
        var selected=SelectedGeometry();
        geometryExport.IsEnabled=!busy&&last?.CanExportGeometry==true&&(selected is GeometryMesh || kernel!=null&&selected!=null);
    }
    private async Task RunAsync()
    {
        if(busy)return;
        var parameters=fields.ToDictionary(kv=>kv.Key,kv=>kv.Value(),StringComparer.Ordinal);
        last=null;selectedBody=null;busy=true;UpdateButtons();
        wireframe.Show(null,null);shaded.Show(null,null);
        var cts=action=new CancellationTokenSource();
        try
        {
            status.Text="Вычисление…";
            var result=await Task.Run(()=>player.Run(parameters,cts.Token),cts.Token);
            if(closed||cts.IsCancellationRequested)return;
            if(!result.Valid)
            {status.Text=string.Join(Environment.NewLine,result.Diagnostics.Select(d=>d.Message));return;}
            last=result;
            wireframe.Show(result.Result,null);
            if(shaded.Visibility==Visibility.Visible)shaded.Show(result.Result,null);
            status.Text="Расчёт завершён · "+result.Result!.ComputedNodeCount+" узлов." + (result.Result.IsPartial ? " Частичный результат: экспорт геометрии запрещён." : "");
        }
        catch(OperationCanceledException){if(!closed)status.Text="Расчёт отменён.";}
        catch(Exception ex){if(!closed)status.Text=ex.Message;}
        finally {busy=false;action=null;cts.Dispose();if(!closed)UpdateButtons();}
    }
    private void ExportJson()
    {
        if(last?.GraphJson is not string json||!last.Valid||busy)return;
        var dialog=new SaveFileDialog{Filter="Граф NVP JSON (*.json)|*.json",DefaultExt=".json",AddExtension=true,OverwritePrompt=true};
        if(dialog.ShowDialog(this)!=true)return;
        WriteApproved(dialog.FileName,Encoding.UTF8.GetBytes(json),"Граф JSON");
    }
    private object? SelectedGeometry()
    {
        if(last?.Result is not {} result)return null;
        var solids=KernelPreviewGeometry.Solids(result).Concat(result.GeometryMeshes.Select(m=>(Id:m.Id,Geometry:(object)m.Mesh))).ToArray();
        if(solids.Length==1)return solids[0].Geometry;
        if(selectedBody==null)return null;
        var selected=solids.Where(s=>s.Id==selectedBody).ToArray();
        // More than one body from an array node is ambiguous for single-body exports.
        return selected.Length==1?selected[0].Geometry:null;
    }
    private async Task ExportGeometryAsync()
    {
        if(busy||last?.CanExportGeometry!=true||SelectedGeometry() is not object geometry||
            geometry is not GeometryMesh&&kernel==null)return;
        var dialog=new SaveFileDialog{Filter=geometry is GeometryMesh ? "STL (*.stl)|*.stl|OBJ (*.obj)|*.obj|GLB (*.glb)|*.glb" :
            "STEP (*.step)|*.step|STL (*.stl)|*.stl|OBJ (*.obj)|*.obj|GLB (*.glb)|*.glb|BREP (*.brep)|*.brep|IGES (*.iges)|*.iges",
            AddExtension=true,OverwritePrompt=true};
        if(dialog.ShowDialog(this)!=true)return;
        GeometryExchangeFormat? format=Path.GetExtension(dialog.FileName).ToLowerInvariant() switch
        {
            ".step" or ".stp"=>GeometryExchangeFormat.Step,".stl"=>GeometryExchangeFormat.Stl,
            ".obj"=>GeometryExchangeFormat.Obj,".glb"=>GeometryExchangeFormat.Glb,
            ".brep"=>GeometryExchangeFormat.Brep,".iges" or ".igs"=>GeometryExchangeFormat.Iges,_=>null
        };
        if(format==null){status.Text="Неподдерживаемый формат.";return;}
        busy=true;UpdateButtons();var cts=action=new CancellationTokenSource();
        try
        {
            status.Text="Подготовка файла в ядре…";
            GeometryArtifact? artifact;
            if(geometry is GeometryMesh mesh)
                artifact=await Task.Run(()=>MeshExchange.Export(mesh,format.Value,1),cts.Token);
            else
            {
                var result=await kernel!.EvaluateAsync(GeometryRecipe.FromGeometry(geometry),new GeometryQuery(ExportFormat:format),new GeometrySettings(),cts.Token);
                artifact=result.Artifact;
            }
            if(closed||cts.IsCancellationRequested)return;
            if(artifact==null||artifact.Format!=format){status.Text="Ядро не вернуло запрошенный формат.";return;}
            WriteApproved(dialog.FileName,artifact.Bytes.ToArray(),artifact.Format+" · "+artifact.Fidelity);
        }
        catch(OperationCanceledException){if(!closed)status.Text="Экспорт отменён.";}
        catch(Exception ex){if(!closed)status.Text=ex.Message;}
        finally{busy=false;action=null;cts.Dispose();if(!closed)UpdateButtons();}
    }

    private void WriteApproved(string path,byte[] bytes,string description)
    {
        // Human chooses the exact absolute path through the OS picker. The
        // subsequent L2 confirmation names the actual path and fidelity. No
        // caller/model-generated paths are accepted.
        string full=Path.GetFullPath(path);
        string? root=Path.GetDirectoryName(full);
        if(root==null||!Directory.Exists(root)) {status.Text="Каталог не найден.";return;}
        if(MessageBox.Show(this,$"Записать {description}?\n{full}\nОбъём: {bytes.Length} байт","Подтверждение записи L2",
            MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
        // Reject reparse points/symlinks rather than following a path that
        // no longer denotes the confirmed directory or destination.
        string tmp=Path.Combine(root,"."+Guid.NewGuid().ToString("N")+".tmp");
        bool created=false;
        try
        {
            foreach(DirectoryInfo? dir in Parents(new DirectoryInfo(root)))
                if((dir.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("Каталог через ссылку не разрешён.");
            if(File.Exists(full)&&(File.GetAttributes(full)&FileAttributes.ReparsePoint)!=0)throw new IOException("Файл через ссылку не разрешён.");
            using(var f=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){created=true;f.Write(bytes,0,bytes.Length);f.Flush(true);}
            File.Move(tmp,full,overwrite:true);status.Text="Сохранено: "+full;
        }
        catch(Exception ex){status.Text="Запись не выполнена: "+ex.Message;}
        finally{if(created&&File.Exists(tmp)){try{File.Delete(tmp);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){/* best effort */}}}
        static IEnumerable<DirectoryInfo> Parents(DirectoryInfo dir)
        {
            for(DirectoryInfo? current=dir;current!=null;current=current.Parent)yield return current;
        }
    }
    private void OpenEditor()
    {
        if(last?.GraphJson is not string json||busy||!last.Valid){status.Text="Сначала выполните граф.";return;}
        var editor=new EditorView(new Workspace(GraphDocument.Parse(json)),kernel);
        var window=new Window{Owner=this,Title="NVP Player · проверка результата",Content=editor,
            Width=1200,Height=760,Background=Ui.Panel,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        window.Closing+=(_,e)=>e.Cancel=!editor.MayClose();
        window.Show();
    }
}
