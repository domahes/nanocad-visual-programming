using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Graph.Core;
using Graph.Editing;

namespace Graph.Editor.Wpf.Tests;

internal static class Program
{
    private const string Example = "examples/truss.json";

    [STAThread]
    private static int Main()
    {
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine("artifacts", "editor", Guid.NewGuid().ToString("N")));
            Console.WriteLine(folder.FullName);
            var doc = Workspace.Open(Example);
            var view = new EditorView(doc);
            Render(view, folder, "editor", 1440, 865);
            var numeric = Find<TextBox>(view).Single(t => t.Text == "60");
            var export = Button(view, "Экспорт готового");
            Check("Открыта ферма", doc.Graph.Result?.Lines.Count == 3 && !doc.Dirty && export.IsEnabled);
            numeric.Text = "0";
            Check("Ошибочный предпросмотр без изменения ревизии", !export.IsEnabled && doc.Graph.Revision == 0);
            Submit(numeric);
            Check("Нулевая длина base блокирует экспорт", doc.Graph.Error?.NodeId == "base" && !export.IsEnabled);
            Render(view, folder, "error", 1280, 720);
            numeric.Text = "80,5";
            Submit(numeric);
            Check("Десятичная запятая и восстановление результата", doc.Graph.Result!.Lines[^1].End.X == 161 && export.IsEnabled);
            Undo(view);
            Undo(view);
            view.UpdateLayout();
            var increase = Button(view, "Увеличить на 1");
            increase.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Check("Параметр пересчитан из интерфейса", doc.Graph.Result?.Lines.Last().End.X == 122 && doc.Dirty);
            Undo(view);
            Check("Отмена в интерфейсе", doc.Graph.Result?.Lines.Last().End.X == 120 && !doc.Dirty);
            view.UpdateLayout();
            Button(view, "Добавить узел «Точка»").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Render(view, folder, "draft", 1100, 680);
            Check("Незавершённый граф", doc.Graph.Error?.Code == "missing_input" && !export.IsEnabled);
            var draft = Path.Combine(folder.FullName, "draft.nvp");
            doc.Save(draft);
            var another = Workspace.Open(draft);
            Check("Черновик после повторного открытия",
                another.Graph.Error?.Code == "missing_input" && another.Graph.Nodes.Count == 11 && !another.CanUndo);
            doc.Undo();
            var pos = doc.Positions["half"];
            doc.Move("half", new Point(16, 24));
            doc.Apply(doc.Changes(new SetNumber("half", 80), new SetNumber("rise", 50)));
            var path = Path.Combine(folder.FullName, "truss.nvp");
            doc.Save(path);
            var loaded = Workspace.Open(path);
            Check("Проект, порядок выходов и расположение",
                loaded.Positions["half"] == new Point(16, 24) && loaded.Graph.Result!.Lines.SequenceEqual(doc.Graph.Result!.Lines));
            var json = Path.Combine(folder.FullName, "export.json");
            loaded.Export(json);
            var lines = GraphEngine.Load(json).Lines;
            Check("Экспорт JSON v1", lines.Count == 3 && lines[0].End == new Point2(80, 50) &&
                lines[^1].End == new Point2(160, 0));
            doc.Undo();
            doc.Undo();
            Check("Общая история графа и раскладки", doc.Positions["half"] == pos &&
                doc.Graph.Result!.Lines[^1].End.X == 120);
            doc.Redo();
            doc.Redo();
            Check("Возврат к сохранённому состоянию", !doc.Dirty && doc.Graph.Result!.Lines.SequenceEqual(lines));
            Render(new EditorView(loaded), folder, "edited", 1280, 720);
            Render(new EditorView(new Workspace(GraphDocument.Empty())), folder, "empty", 920, 550);
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }

    private static void Submit(TextBox input) =>
        input.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, input, null)
        { RoutedEvent = Keyboard.LostKeyboardFocusEvent });

    private static void Undo(EditorView view) =>
        Button(view, "Отменить").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));

    private static void Check(string name, bool ok)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("OK  " + name);
    }

    private static IEnumerable<T> Find<T>(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); ++i)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var item in Find<T>(child)) yield return item;
        }
    }

    private static Button Button(DependencyObject root, string prefix) =>
        Find<Button>(root).Single(b => b.ToolTip is string tip && tip.StartsWith(prefix, StringComparison.Ordinal));

    private static void Render(EditorView view, DirectoryInfo folder, string name, int w, int h)
    {
        view.Measure(new Size(w, h));
        view.Arrange(new Rect(0, 0, w, h));
        view.UpdateLayout();
        var image = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        image.Render(view);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(Path.Combine(folder.FullName, name + ".png"));
        png.Save(stream);
    }
}
