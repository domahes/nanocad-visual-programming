using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Shapes;
using Graph.Core;

namespace Graph.Editor.Wpf;

internal static class Ui
{
    public static SolidColorBrush Ink(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + hex));
        brush.Freeze();
        return brush;
    }

    public static readonly Brush Board = Ink("13161D"), Panel = Ink("1C2029"), Field = Ink("252A35"),
        Line = Ink("323846"), Hover = Ink("343B49"), Muted = Ink("9BA7BB"), Text = Ink("E8ECF4"),
        Gold = Ink("FFC369"), Green = Ink("59D5AC"), Blue = Ink("65B8FF"), Purple = Ink("C19DFF"),
        Red = Ink("FF8589"), Dots = Ink("343A48"), Shadow = Ink("42000000");
    public static readonly FontFamily Sans = new("Segoe UI");
    public static readonly FontFamily Mono = new("Consolas");
    public static Brush Accent(string type) => type switch
    {
        "Number" or "NumberList" or "NumberSlider" or "IntegerSlider" => Gold,
        "Boolean" or "Toggle" or "Equal" or "Less" or "Greater" or "And" or "Or" or "Not" => Red,
        "String" or "LayerPicker" or "Dropdown" => Muted,
        "CodeBlock" or "Formula" => Purple,
        "ListFlatten" or "ListTranspose" or "ListChop" or "ListGroupByKey" or "ListFilterByBoolMask" or "ListSortByKey" or "ListUniqueItems" => Gold,
        "AiPromptNode" or "McpToolNode" => Purple,
        "Point" or "PointList" or "GridPoints" or "PointsZip" or "Point3D" or "Points3DZip" or "Box3D" or "Extrude" => Blue,
        "BimElement" or "TotalVolume" or "BimTakeoff" or "TableFromBim" or "TableToCsv" or "TableFromCsv" => Gold,
        "Spline" or "Arc3D" or "Loft" or "Sweep" or "SolidUnion" or "SolidSubtract" or "SolidIntersect" => Blue,
        "Text" or "MText" or "DimensionAligned" or "Hatch" or "BlockInsert" or "BlockSetAttr" or "BlockGetAttr" => Purple,
        "SelectEntity" or "SelectEntitiesByLayer" or "GetEntityGeometry" or "GetEntityProps" or "GetBimProperty" or "FilterByLayer" or "FilterByBim" => Green,
        "Add" or "Subtract" or "Multiply" or "Divide" or "Power" or "Abs" or "Round" or "Min" or "Max" or "Sin" or "Cos" => Purple,
        "Circle" or "Arc" or "Polyline" or "CircleAtPoints" => Blue,
        string s when s.StartsWith("Subgraph.", StringComparison.Ordinal) => Gold,
        string s when s.Contains('.') => Blue,
        _ => Green
    };
    public static string Name(string type) =>
        NodeCatalog.TryDescribe(type, out var d) ? d!.DisplayName : type;

    public static TextBlock Label(string text, double size = 13, Brush? color = null, bool bold = false) => new()
    {
        Text = text, FontFamily = Sans, FontSize = size, Foreground = color ?? Text,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };

    public static StackPanel Row(params UIElement[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var item in items) row.Children.Add(item);
        return row;
    }

    public static Border Box(UIElement child, Brush? color = null, int radius = 6, int padding = 0) => new()
    {
        Child = child, Background = color, CornerRadius = new CornerRadius(radius),
        Padding = new Thickness(padding)
    };

    public static void DockItem(DockPanel panel, UIElement item, Dock side)
    {
        DockPanel.SetDock(item, side);
        panel.Children.Add(item);
    }

    public static Border Rule(bool vertical = false) =>
        vertical ? new Border { Width = 1, Height = 22, Background = Line, Margin = new Thickness(10, 0, 10, 0) }
            : new Border { Height = 1, Background = Line };

    // All glyphs share a 20 x 20 design grid.
    public static string Glyph(string key) => key switch
    {
        "logo" => "M5,12 L9,6 M11,6 L16,13 M6,15 H14 M1,15 A2.5,2.5 0 1 0 6,15 A2.5,2.5 0 1 0 1,15 M7.5,4 A2.5,2.5 0 1 0 12.5,4 A2.5,2.5 0 1 0 7.5,4 M14,15 A2.5,2.5 0 1 0 19,15 A2.5,2.5 0 1 0 14,15",
        "Number" => "M8,3 L5,17 M15,3 L12,17 M3,7 H18 M2,13 H17",
        "Add" or "plus" => "M4,10 H16 M10,4 V16",
        "Point" => "M10,2 V6 M10,14 V18 M2,10 H6 M14,10 H18 M4,10 A6,6 0 1 0 16,10 A6,6 0 1 0 4,10",
        "Line" => "M5.5,14.5 L14.5,5.5 M2,16 A2,2 0 1 0 6,16 A2,2 0 1 0 2,16 M14,4 A2,2 0 1 0 18,4 A2,2 0 1 0 14,4",
        "open" => "M2,16 V4 H8 L10,6 H17 V9 M2,16 L5,9 H19 L16,16 Z",
        "save" => "M3,3 H14 L17,6 V17 H3 Z M6,3 V8 H13 V3 M6,17 V12 H14 V17",
        "export" => "M10,12 V2 M6,6 L10,2 L14,6 M3,11 V17 H17 V11",
        "undo" => "M7,3 L3,7 L7,11 M3,7 H11 Q17,7 17,13 V16",
        "redo" => "M13,3 L17,7 L13,11 M17,7 H9 Q3,7 3,13 V16",
        "fit" => "M2,7 V3 H7 M13,3 H18 V7 M18,13 V17 H13 M7,17 H2 V13 M6,7 H14 V13 H6 Z",
        "layout" => "M2,7 H7 V13 H2 Z M13,2 H18 V7 H13 Z M13,13 H18 V18 H13 Z M7,10 H10 V4.5 H13 M10,10 V15.5 H13",
        "minus" => "M4,10 H16",
        "check" => "M3,10 L8,15 L17,5",
        "close" => "M5,5 L15,15 M5,15 L15,5",
        "trash" => "M3,5 H17 M8,5 V2 H12 V5 M5,5 L6,18 H14 L15,5 M9,9 V14 M11,9 V14",
        "search" => "M3,8 A5.5,5.5 0 1 0 14,8 A5.5,5.5 0 1 0 3,8 M13,12 L18,17",
        "alert" => "M10,2 L19,18 H1 Z M10,7 V11 M10,14 V14.5",
        "play" => "M5,3 L17,10 L5,17 Z",
        "stop" => "M5,5 H15 V15 H5 Z",
        "auto" => "M4,10 A6,6 0 1 1 10,16 M4,10 L1.5,12.5 M4,10 L6.5,12.5 M16,10 A6,6 0 0 1 10,16",
        "live" => "M10,10 A1.5,1.5 0 1 0 10,10.01 M6.2,6.2 A5.4,5.4 0 0 0 6.2,13.8 M13.8,6.2 A5.4,5.4 0 0 1 13.8,13.8 M3.3,3.3 A9.5,9.5 0 0 0 3.3,16.7 M16.7,3.3 A9.5,9.5 0 0 1 16.7,16.7",
        "spark" or "AiPromptNode" => "M10,2 L12,8 L18,10 L12,12 L10,18 L8,12 L2,10 L8,8 Z",
        "McpToolNode" => "M4,10 A6,6 0 1 1 10,16 M4,10 L1.5,12.5 M4,10 L6.5,12.5 M16,10 A6,6 0 0 1 10,16",
        "subgraph" => "M2,4 H8 V9 H2 Z M12,4 H18 V9 H12 Z M7,11 H13 V16 H7 Z M5,9 V13 H7 M15,9 V13 H13",
        "module" => "M10,2 L18,6.5 V13.5 L10,18 L2,13.5 V6.5 Z M2,6.5 L10,11 L18,6.5 M10,11 V18",
        "Box3D" or "Extrude" => "M10,2 L18,6.5 V13.5 L10,18 L2,13.5 V6.5 Z M2,6.5 L10,11 L18,6.5 M10,11 V18",
        "BimElement" or "TotalVolume" or "BimTakeoff" => "M3,4 H17 V16 H3 Z M3,9 H17 M8,9 V16",
        _ when key.StartsWith("Subgraph.", StringComparison.Ordinal) => "M2,4 H8 V9 H2 Z M12,4 H18 V9 H12 Z M7,11 H13 V16 H7 Z M5,9 V13 H7 M15,9 V13 H13",
        _ when key.Contains('.') => "M10,2 L18,6.5 V13.5 L10,18 L2,13.5 V6.5 Z M2,6.5 L10,11 L18,6.5 M10,11 V18",
        _ => "M4,4 H16 V16 H4 Z"
    };

    public static Grid Icon(string key, Brush? stroke = null, double size = 17)
    {
        var g = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        g.Children.Add(new Path
        {
            Data = System.Windows.Media.Geometry.Parse(Glyph(key)), Stroke = stroke ?? Muted, StrokeThickness = 1.75,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            RenderTransform = new ScaleTransform(size / 20, size / 20)
        });
        return g;
    }

    private static ControlTemplate ButtonTemplate()
    {
        var box = new FrameworkElementFactory(typeof(Border));
        box.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        box.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        box.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty,
            new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
        box.AppendChild(content);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = box };
        foreach (var (property, value, brush) in new[] {
            (UIElement.IsMouseOverProperty, true, Hover), (Button.IsPressedProperty, true, Line) })
        {
            var trigger = new Trigger { Property = property, Value = value };
            trigger.Setters.Add(new Setter(Control.BackgroundProperty, brush));
            template.Triggers.Add(trigger);
        }
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, .38));
        template.Triggers.Add(disabled);
        return template;
    }

    private static readonly ControlTemplate Buttons = ButtonTemplate();

    public static Button Action(UIElement content, string hint, Action onClick, Brush? background = null)
    {
        var button = new Button
        {
            Content = content, ToolTip = hint, Template = Buttons, Cursor = Cursors.Hand,
            Padding = new Thickness(9, 7, 9, 7), HorizontalContentAlignment = HorizontalAlignment.Center
        };
        // Set the resting background through a style so template triggers take precedence.
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.BackgroundProperty, background ?? Brushes.Transparent));
        button.Style = style;
        System.Windows.Automation.AutomationProperties.SetName(button, hint);
        button.Click += (_, _) => onClick();
        return button;
    }

    public static Button Tool(string glyph, string hint, Action run, string? label = null,
        Brush? color = null, Brush? background = null)
    {
        var content = Row(Icon(glyph, color ?? Text));
        if (label != null)
        {
            var title = Label(label, 13, color, true);
            title.Margin = new Thickness(7, 0, 0, 0);
            content.Children.Add(title);
        }
        return Action(content, hint, run, background);
    }

    public static TextBox Input() => new()
    {
        Background = Brushes.Transparent, BorderThickness = new Thickness(0),
        Foreground = Text, CaretBrush = Gold, SelectionBrush = Blue, FontFamily = Sans, FontSize = 14,
        Padding = new Thickness(3, 4, 3, 4), VerticalContentAlignment = VerticalAlignment.Center
    };

    public static string Number(double number) => number.ToString("G7", CultureInfo.InvariantCulture);
}
