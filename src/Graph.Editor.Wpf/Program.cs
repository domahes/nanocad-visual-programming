using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using Graph.Core;
using Graph.Editing;
using Graph.Geometry.Worker;

[assembly: InternalsVisibleTo("Graph.Editor.Wpf.Tests")]
[assembly: InternalsVisibleTo("Graph.Session.Tests")]
[assembly: InternalsVisibleTo("Graph.Extensions.Tests")]
[assembly: InternalsVisibleTo("Graph.3dBim.Tests")]
[assembly: InternalsVisibleTo("Graph.Reliability.Tests")]
[assembly: InternalsVisibleTo("Graph.Release.Tests")]

namespace Graph.Editor.Wpf;

internal static class Program
{
    internal static bool FileError(Exception ex) => ex is IOException or InvalidDataException or
        UnauthorizedAccessException or GraphException or JsonException or ArgumentException or NotSupportedException;

    [STAThread]
    public static void Main(string[] args)
    {
        var app = new Application();
        string? graphArg = null;
        bool liveCad = false;
        bool playerMode = false;
        string? geometryWorker = null, nativeLibrary = null;
        var extFiles = new System.Collections.Generic.List<string>();
        var extDirs = new System.Collections.Generic.List<string>();
        var subgraphDirs = new System.Collections.Generic.List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--ext" when i + 1 < args.Length: extFiles.Add(args[++i]); break;
                case "--ext-dir" when i + 1 < args.Length: extDirs.Add(args[++i]); break;
                case "--subgraphs" when i + 1 < args.Length: subgraphDirs.Add(args[++i]); break;
                case "--pipe" when i + 1 < args.Length: Environment.SetEnvironmentVariable("NVP_CAD_PIPE", args[++i]); break;
                case "--live-cad": liveCad = true; break;
                case "--player": playerMode = true; break;
                case "--geometry-worker" when i + 1 < args.Length: geometryWorker = args[++i]; break;
                case "--geometry-library" when i + 1 < args.Length: nativeLibrary = args[++i]; break;
                default:
                    if (!args[i].StartsWith("--", StringComparison.Ordinal) && graphArg == null)
                        graphArg = args[i];
                    break;
            }
        }
        try
        {
            foreach (string dll in extFiles) NodeModuleLoader.LoadAssembly(dll);
            foreach (string dir in extDirs) NodeModuleLoader.LoadDirectory(dir);
            foreach (string path in subgraphDirs)
            {
                if (path.EndsWith(".nvpsub.json", StringComparison.OrdinalIgnoreCase))
                    Subgraphs.LoadFile(path);
                else
                    Subgraphs.LoadDirectory(path);
            }
        }
        catch (Exception ex) when (FileError(ex))
        {
            MessageBox.Show(ex.Message, "Ошибка загрузки расширений", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        Workspace workspace;
        string example = Path.Combine(AppContext.BaseDirectory, "examples", "truss.json");
        if (!File.Exists(example)) example = Path.Combine("examples", "truss.json");
        try
        {
            workspace = graphArg != null || File.Exists(example)
                ? Workspace.Open(graphArg ?? example) : new Workspace(GraphDocument.Empty());
        }
        catch (Exception ex) when (FileError(ex))
        {
            MessageBox.Show(ex.Message, "Ошибка открытия графа", MessageBoxButton.OK, MessageBoxImage.Warning);
            workspace = new Workspace(GraphDocument.Empty());
        }
        IGeometryKernel? geometryKernel = null;
        if (geometryWorker != null)
        {
            try { geometryKernel = new GeometryWorkerKernel(geometryWorker, nativeLibrary); }
            catch (Exception ex) when (ex is GeometryKernelException or IOException or ArgumentException or UnauthorizedAccessException)
            {
                MessageBox.Show(ex.Message, "Автономное ядро недоступно", MessageBoxButton.OK, MessageBoxImage.Warning);
                // An explicitly requested native configuration must not silently
                // turn into Basic. Restart without --geometry-worker for Basic.
                return;
            }
        }
        using var geometryLifetime = geometryKernel;
        if (playerMode)
        {
            try { app.Run(new PlayerWindow(workspace.Graph, geometryKernel)); }
            catch (Exception ex) when (FileError(ex))
            { MessageBox.Show(ex.Message, "NVP Player", MessageBoxButton.OK, MessageBoxImage.Warning); }
            return;
        }
        var editor = new EditorView(workspace, geometryKernel);
        var window = new Window
        {
            Title = "Graph Editor  ·  2.0", Content = editor, Background = Ui.Panel,
            Width = Math.Min(1480, SystemParameters.WorkArea.Width * .94),
            Height = Math.Min(910, SystemParameters.WorkArea.Height * .92),
            MinWidth = 920, MinHeight = 580, WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        if (liveCad)
            window.Loaded += (_, _) => editor.StartLiveCadOnLaunch();
        window.Closing += (_, e) => e.Cancel = !editor.MayClose();
        app.Run(window);
    }
}
