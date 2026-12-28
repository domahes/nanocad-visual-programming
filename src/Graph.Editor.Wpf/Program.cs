using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using Graph.Core;
using Graph.Editing;

[assembly: InternalsVisibleTo("Graph.Editor.Wpf.Tests")]
[assembly: InternalsVisibleTo("Graph.Session.Tests")]

namespace Graph.Editor.Wpf;

internal static class Program
{
    internal static bool FileError(Exception ex) => ex is IOException or InvalidDataException or
        UnauthorizedAccessException or GraphException or JsonException or ArgumentException or NotSupportedException;

    [STAThread]
    public static void Main(string[] args)
    {
        var app = new Application();
        Workspace workspace;
        string example = Path.Combine(AppContext.BaseDirectory, "examples", "truss.json");
        if (!File.Exists(example)) example = Path.Combine("examples", "truss.json");
        try
        {
            workspace = args.Length > 0 || File.Exists(example)
                ? Workspace.Open(args.Length > 0 ? args[0] : example) : new Workspace(GraphDocument.Empty());
        }
        catch (Exception ex) when (FileError(ex))
        {
            MessageBox.Show(ex.Message, "Ошибка открытия графа", MessageBoxButton.OK, MessageBoxImage.Warning);
            workspace = new Workspace(GraphDocument.Empty());
        }
        var editor = new EditorView(workspace);
        var window = new Window
        {
            Title = "Graph Editor  ·  0.5B", Content = editor, Background = Ui.Panel,
            Width = Math.Min(1480, SystemParameters.WorkArea.Width * .94),
            Height = Math.Min(910, SystemParameters.WorkArea.Height * .92),
            MinWidth = 920, MinHeight = 580, WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        window.Closing += (_, e) => e.Cancel = !editor.MayClose();
        app.Run(window);
    }
}
