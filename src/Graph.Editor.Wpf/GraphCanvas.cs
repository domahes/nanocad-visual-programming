using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Graph.Core;
using Graph.Editing;
using static Graph.Editor.Wpf.Ui;

namespace Graph.Editor.Wpf;

internal abstract class Surface : FrameworkElement
{
    protected void Caption(DrawingContext dc, string value, double x, double y, double size, Brush color,
        double width, bool bold = false, bool mono = false, TextAlignment align = TextAlignment.Left)
    {
        var font = new Typeface(mono ? Mono : Sans, FontStyles.Normal,
            bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
        var text = new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            font, size, color, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = Math.Max(1, width), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = align
        };
        dc.DrawText(text, new Point(x, y - text.Height / 2));
    }
}

internal sealed class GraphCanvas : Surface
{
    private const double W = Workspace.Width, H = Workspace.Height;
    private const double SocketY = 79, FirstY = 63, Gap = 32;
    private static readonly Brush Body = Ink("222732"), Frame = Ink("424B5A"), InputFill = Ink("181D26");
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Windows.Media.Geometry> Symbols = new(StringComparer.Ordinal);
    private static System.Windows.Media.Geometry SymbolOf(string type) => Symbols.GetOrAdd(type, t =>
    {
        var g = System.Windows.Media.Geometry.Parse(Glyph(t));
        if (g.CanFreeze) g.Freeze();
        return g;
    });

    private Workspace state = null!;
    private IReadOnlyList<EditorNode> nodes = Array.Empty<EditorNode>();
    private IReadOnlyDictionary<string, Point>? previewPositions;
    private IReadOnlyList<string> outputs = Array.Empty<string>();
    internal bool Reviewing { get; private set; }
    private Dictionary<string, string> values = new();
    private Dictionary<string, double> durations = new(StringComparer.Ordinal);
    private HashSet<string> addedNodes = new(StringComparer.Ordinal), modifiedNodes = new(StringComparer.Ordinal), addedLinks = new(StringComparer.Ordinal);
    private string[] removedNodes = Array.Empty<string>();
    private bool heatmap, hideRelayWires;
    private HashSet<string> blockedNodes = new(StringComparer.Ordinal);
    internal bool Heatmap { get => heatmap; set { heatmap = value; InvalidateVisual(); } }
    internal bool HideRelayWires { get => hideRelayWires; set { hideRelayWires = value; InvalidateVisual(); } }
    private string? selected;
    private readonly HashSet<string> selectedNodes = new(StringComparer.Ordinal);
    public IReadOnlyCollection<string> SelectedNodes => selectedNodes;
    private IReadOnlyList<Diagnostic> diagnostics = Array.Empty<Diagnostic>();
    private Point offset, mouse, start, anchor, moving;
    private string? dragged;
    private bool panning, refit = true;
    internal sealed record Port(string Node, string? Name, Point Position);
    private Port? cable;
    public double Zoom { get; private set; } = 1;
    public event Action? ViewChanged;
    public event Action<string?>? SelectNode;
    public event Action? SelectionSetChanged;
    public event Action? EditNumber;
    public event Action<GraphCommand>? Command;
    public event Action<string, Point>? Moved;

    public GraphCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
        SizeChanged += (_, _) => { if (refit) Fit(); };
        LostMouseCapture += (_, _) => CancelDrag();
    }

    public void Update(Workspace workspace, string? selection, GraphPreview? preview)
    {
        bool reviewing = preview != null && preview == workspace.PendingProposal?.Preview;
        if (state != workspace || reviewing != Reviewing) CancelDrag();
        Reviewing = reviewing;
        var diff = reviewing ? workspace.PendingProposal?.Diff : null;
        addedNodes = new HashSet<string>(diff?.AddedNodes ?? Array.Empty<string>(), StringComparer.Ordinal);
        modifiedNodes = new HashSet<string>(diff?.ModifiedNodes ?? Array.Empty<string>(), StringComparer.Ordinal);
        addedLinks = new HashSet<string>(diff?.AddedLinks ?? Array.Empty<string>(), StringComparer.Ordinal);
        removedNodes = diff?.RemovedNodes.ToArray() ?? Array.Empty<string>();
        state = workspace;
        selected = selection;
        selectedNodes.RemoveWhere(id => !workspace.Positions.ContainsKey(id));
        if (selection != null && selectedNodes.Count <= 1)
        {
            selectedNodes.Clear();
            selectedNodes.Add(selection);
        }
        else if (selection == null)
        {
            selectedNodes.Clear();
        }
        nodes = preview?.Nodes ?? state.Graph.Nodes;
        outputs = preview?.Outputs ?? state.Graph.Outputs;
        previewPositions = preview != null && (nodes.Count != state.Positions.Count || nodes.Any(n => !state.Positions.ContainsKey(n.Id)))
            ? Workspace.ArrangeNodes(nodes)
            : null;
        diagnostics = preview == null ? state.Graph.Diagnostics : preview.Diagnostics;
        var result = preview == null ? state.Graph.Result : preview.Result;
        var watch = preview?.Watch ?? state.Graph.Watch;
        blockedNodes = new HashSet<string>(result?.BlockedNodes ?? Array.Empty<string>(),StringComparer.Ordinal);
        durations = result?.Nodes.ToDictionary(n=>n.Id,n=>n.DurationMs,StringComparer.Ordinal)
            ?? watch?.ToDictionary(kv=>kv.Key,kv=>kv.Value.DurationMs,StringComparer.Ordinal) ?? new Dictionary<string,double>(StringComparer.Ordinal);
        if (result != null)
            values = result.Nodes.ToDictionary(n => n.Id, n => n.Label);
        else if (watch != null && watch.Count > 0)
        {
            values = nodes.Where(n => n.Type == "Number").ToDictionary(n => n.Id, n => Number(n.Value));
            foreach (var (id, eval) in watch) values[id] = eval.Label;
        }
        else
            values = nodes.Where(n => n.Type == "Number").ToDictionary(n => n.Id, n => Number(n.Value));
        InvalidateVisual();
    }

    private Point ScreenCenter => new(ActualWidth / 2, ActualHeight / 2);
    private Point World(Point p) => new((p.X - offset.X) / Zoom, (p.Y - offset.Y) / Zoom);
    private Point At(string id)
    {
        if (dragged == id) return moving;
        if (previewPositions != null && previewPositions.TryGetValue(id, out var pp)) return pp;
        return state.Positions.TryGetValue(id, out var p) ? p : new Point();
    }

    internal static double CardHeight(string type)
    {
        int count = NodeCatalog.Ports(type).Count;
        return Math.Max(H, FirstY + Math.Max(0, count - 1) * Gap + 28);
    }

    private static double CardHeight(EditorNode node) => CardHeight(node.Type);

    private double HeightOf(string id)
    {
        var n = nodes.FirstOrDefault(x => x.Id == id);
        return n != null ? CardHeight(n) : H;
    }

    public void Fit()
    {
        refit = true;
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var bounds = Rect.Empty;
        var posMap = previewPositions ?? state.Positions;
        foreach (var p in posMap) bounds.Union(new Rect(p.Value, new Size(W, HeightOf(p.Key))));
        if (bounds.IsEmpty) bounds = new Rect(0, 0, W, H);
        Zoom = Math.Clamp(Math.Min((ActualWidth - 62) / bounds.Width, (ActualHeight - 116) / bounds.Height), .08, 1.24);
        offset = new Point(ScreenCenter.X - (bounds.X + bounds.Width / 2) * Zoom,
            ScreenCenter.Y - (bounds.Y + bounds.Height / 2) * Zoom - 5);
        UpdateView();
    }

    public void ZoomBy(double factor, Point? center = null)
    {
        var pixel = center ?? ScreenCenter;
        var world = World(pixel);
        Zoom = Math.Clamp(Zoom * factor, .08, 3);
        offset = new Point(pixel.X - world.X * Zoom, pixel.Y - world.Y * Zoom);
        refit = false;
        UpdateView();
    }

    public Point FreePosition(string type)
    {
        Point center = World(ScreenCenter);
        double height = CardHeight(type);
        var pos = new Point(center.X - W / 2, center.Y - height / 2);
        var cards = state.Graph.Nodes.Select(n => new Rect(state.Positions[n.Id], new Size(W, CardHeight(n)))).ToList();
        bool Free(Point p) => !cards.Any(c => c.IntersectsWith(new Rect(p.X - 15, p.Y - 15, W + 30, height + 30)));
        if (Free(pos)) return pos;
        var neighbors = new[] { new Vector(Workspace.Column, 0), new Vector(-Workspace.Column, 0),
            new Vector(0, Workspace.Row), new Vector(0, -Workspace.Row) };
        return state.Positions.Values.SelectMany(v => neighbors.Select(delta => v + delta))
            .Distinct().OrderBy(p => (p - pos).LengthSquared).First(Free);
    }

    public void Reveal(string id)
    {
        if (refit) { Fit(); return; }
        var p = At(id);
        double x = p.X * Zoom + offset.X, y = p.Y * Zoom + offset.Y;
        if (x > 12 && y > 38 && x + W * Zoom < ActualWidth - 12 && y + H * Zoom < ActualHeight - 56) return;
        offset = new Point(ScreenCenter.X - (p.X + W / 2) * Zoom, ScreenCenter.Y - (p.Y + H / 2) * Zoom);
        refit = false;
        UpdateView();
    }

    internal Rect? ScreenRect(string id)
    {
        if (!nodes.Any(n => n.Id == id)) return null;
        var p = At(id);
        return new Rect(p.X * Zoom + offset.X, p.Y * Zoom + offset.Y, W * Zoom, HeightOf(id) * Zoom);
    }

    private void UpdateView()
    {
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    private Port Output(string id) => new(id, null, At(id) + new Vector(W, HeightOf(id) / 2 + 18));
    private Port Input(string id, string name, int index) =>
        new(id, name, At(id) + new Vector(0, FirstY + index * Gap));

    internal Port? HitPort(Point world)
    {
        if (Reviewing) return null;
        double radius = Math.Max(10, 7 / Zoom);
        foreach (var node in nodes.Reverse())
        {
            var port = Output(node.Id);
            if ((port.Position - world).Length < radius) return port;
            int i = 0;
            foreach (string name in NodeCatalog.Ports(node.Type))
            {
                port = Input(node.Id, name, i++);
                if ((port.Position - world).Length < radius) return port;
            }
        }
        return null;
    }

    private EditorNode? HitCard(Point world) =>
        nodes.LastOrDefault(n => new Rect(At(n.Id), new Size(W, CardHeight(n))).Contains(world));

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (!IsMouseCaptured) ZoomBy(Math.Pow(1.15, e.Delta / 120.0), e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        Focus();
        start = e.GetPosition(this);
        mouse = World(start);
        var port = HitPort(mouse);
        if (e.ChangedButton == MouseButton.Right)
        {
            CancelDrag();
            if (port?.Name is string name && nodes.First(n => n.Id == port.Node).Inputs.ContainsKey(name))
                Command?.Invoke(new Disconnect(port.Node, name));
            return;
        }
        var node = HitCard(mouse);
        if (e.ChangedButton == MouseButton.Middle || (e.ChangedButton == MouseButton.Left && (Reviewing || (port == null && node == null))))
        {
            panning = true;
            anchor = offset;
            Cursor = Cursors.ScrollAll;
        }
        else if (e.ChangedButton == MouseButton.Left && port != null)
        {
            cable = port;
            Cursor = Cursors.Cross;
        }
        else if (e.ChangedButton == MouseButton.Left && node != null)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                if (!selectedNodes.Remove(node.Id)) selectedNodes.Add(node.Id);
                selected = selectedNodes.Contains(node.Id) ? node.Id : selectedNodes.FirstOrDefault();
                SelectionSetChanged?.Invoke();
                SelectNode?.Invoke(selected);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (!selectedNodes.Contains(node.Id))
            {
                selectedNodes.Clear();
                selectedNodes.Add(node.Id);
                SelectionSetChanged?.Invoke();
            }
            SelectNode?.Invoke(node.Id);
            if (e.ClickCount == 2 && NodeCatalog.Describe(node.Type).HasNumericValue) { EditNumber?.Invoke(); return; }
            dragged = node.Id;
            anchor = moving = state.Positions[node.Id];
        }
        else return;
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var location = e.GetPosition(this);
        mouse = World(location);
        if (panning)
        {
            offset = anchor + (location - start);
            refit = false;
        }
        else if (dragged != null)
        {
            moving = anchor + (location - start) / Zoom;
            moving = new Point(Math.Clamp(moving.X, -1e7, 1e7), Math.Clamp(moving.Y, -1e7, 1e7));
            refit = false;
        }
        else if (cable == null)
        {
            Cursor = HitPort(mouse) != null ? Cursors.Cross : HitCard(mouse) == null ? Cursors.Arrow : Cursors.Hand;
            return;
        }
        InvalidateVisual();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        var from = cable;
        var to = HitPort(World(e.GetPosition(this)));
        var node = dragged;
        var position = moving;
        bool clear = panning && (start - e.GetPosition(this)).Length < 3;
        CancelDrag();
        if (clear && !Reviewing) SelectNode?.Invoke(null);
        if (node != null && state.Positions.ContainsKey(node)) Moved?.Invoke(node, position);
        if (from == null || to == null) return;
        if (from.Name != null) (from, to) = (to, from);
        if (from.Name == null && to.Name != null) Command?.Invoke(new Connect(from.Node, to.Node, to.Name));
    }

    public void CancelDrag()
    {
        panning = false;
        cable = null;
        dragged = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        Cursor = Cursors.Arrow;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Board, null, new Rect(RenderSize));
        double pitch = 22 * Zoom;
        while (pitch < 14) pitch *= 2;
        for (double x = offset.X % pitch; x < ActualWidth; x += pitch)
            for (double y = offset.Y % pitch; y < ActualHeight; y += pitch)
                dc.DrawEllipse(Dots, null, new Point(x, y), .95, .95);
        if (nodes.Count == 0)
        {
            Caption(dc, "Добавьте узел из библиотеки", 0, ActualHeight / 2, 17, Muted, ActualWidth,
                align: TextAlignment.Center);
            return;
        }

        dc.PushTransform(new MatrixTransform(Zoom, 0, 0, Zoom, offset.X, offset.Y));
        // Draw visual groups behind wires and cards.
        foreach (var grp in state.Groups)
        {
            var gBounds = Rect.Empty;
            foreach (string id in grp.NodeIds)
            {
                if (!nodes.Any(n => n.Id == id)) continue;
                gBounds.Union(new Rect(At(id), new Size(W, HeightOf(id))));
            }
            if (gBounds.IsEmpty) continue;
            gBounds.Inflate(18, 18);
            gBounds.Y -= 18;
            gBounds.Height += 18;
            var gColor = SafeBrush(grp.ColorHex, Blue);
            var fill = gColor is SolidColorBrush scb
                ? new SolidColorBrush(Color.FromArgb(30, scb.Color.R, scb.Color.G, scb.Color.B))
                : new SolidColorBrush(Color.FromArgb(24, 101, 184, 255));
            dc.DrawRoundedRectangle(fill, new Pen(gColor, 1.3), gBounds, 10, 10);
            Caption(dc, grp.Title, gBounds.X + 10, gBounds.Y + 12, 12.5, gColor, gBounds.Width - 20, bold: true);
        }
        // Draw canvas annotation notes.
        foreach (var note in state.Notes)
        {
            var nr = new Rect(note.X, note.Y, note.Width, 64);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(225, 42, 36, 22)),
                new Pen(Gold, 1.1), nr, 7, 7);
            var ft = new FormattedText(note.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(Sans, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                12, Text, VisualTreeHelper.GetDpi(this).PixelsPerDip)
            {
                MaxTextWidth = Math.Max(40, note.Width - 20),
                MaxTextHeight = 48,
                Trimming = TextTrimming.CharacterEllipsis
            };
            dc.DrawText(ft, new Point(nr.X + 10, nr.Y + 8));
        }

        var types = nodes.ToDictionary(n => n.Id, n => n.Type);
        foreach (var target in nodes)
        {
            int i = 0;
            foreach (var port in NodeCatalog.Ports(target.Type))
            {
                var end = Input(target.Id, port, i++).Position;
                if (!target.Inputs.TryGetValue(port, out var source)) continue;
                bool active = source == selected || target.Id == selected;
                if (hideRelayWires && !Reviewing && !active && (target.Type == "Relay" || types[source] == "Relay")) continue;
                dc.PushOpacity(active ? .98 : .6);
                Wire(dc, Output(source).Position, end, addedLinks.Contains($"{source}->{target.Id}.{port}") ? Green : Accent(types[source]), active ? 2.5 : 1.9);
                dc.Pop();
            }
        }
        foreach (var n in nodes.OrderBy(n => n.Id == selected)) DrawCard(dc, n);
        if (cable != null)
        {
            var a = cable.Position;
            if (cable.Name == null) Wire(dc, a, mouse, Text, 2);
            else Wire(dc, mouse, a, Text, 2);
        }
        dc.Pop();
        if (Reviewing)
        {
            Caption(dc, "DIFF: зелёный + · фиолетовый ~ · красный -", 8, 42, 12, Purple, ActualWidth - 16, bold: true);
            if (removedNodes.Length > 0)
                Caption(dc, "Удалены: " + string.Join(", ", removedNodes), 8, 59, 11, Red, ActualWidth - 16);
        }
    }

    private void Wire(DrawingContext dc, Point a, Point b, Brush color, double thickness)
    {
        double dx = Math.Max(42, (b.X - a.X) * .46);
        var curve = new StreamGeometry();
        using (var g = curve.Open())
        {
            g.BeginFigure(a, false, false);
            // Route long links around cards in the intervening columns.
            if (b.X - a.X > Workspace.Column)
            {
                double lane = a.Y + Math.Clamp((b.Y - a.Y) * .25, -40, 40);
                if (nodes.Select(n => At(n.Id)).Any(p => p.X > a.X && p.X + W < b.X &&
                    p.Y - 10 < lane && p.Y + H + 10 > lane))
                    lane = a.Y + (b.Y >= a.Y ? 74 : -110);
                g.BezierTo(new Point(a.X + 40, a.Y), new Point(a.X + 16, lane), new Point(a.X + 60, lane), true, false);
                g.LineTo(new Point(b.X - 80, lane), true, false);
                g.BezierTo(new Point(b.X - 22, lane), new Point(b.X - 62, b.Y), b, true, false);
            }
            else g.BezierTo(new Point(a.X + dx, a.Y), new Point(b.X - dx, b.Y), b, true, false);
        }
        dc.DrawGeometry(null, new Pen(color, thickness), curve);
    }

    private void DrawCard(DrawingContext dc, EditorNode node)
    {
        var p = At(node.Id);
        double cardH = CardHeight(node);
        dc.PushTransform(new TranslateTransform(p.X, p.Y));
        bool chosen = selected == node.Id || selectedNodes.Contains(node.Id);
        var color = Accent(node.Type);
        var edge = diagnostics.Any(d => d.NodeId == node.Id) ? Red : chosen ? Gold
            : addedNodes.Contains(node.Id) ? Green : modifiedNodes.Contains(node.Id) ? Purple : Frame;
        if (heatmap && !Reviewing && !chosen && !diagnostics.Any(d => d.NodeId == node.Id)
            && durations.TryGetValue(node.Id,out double ms) && ms > 0)
            edge = ms >= 10 ? Red : ms >= 1 ? Gold : Green;
        var rect = new Rect(0, 0, W, cardH);
        dc.DrawRoundedRectangle(Shadow, null, new Rect(0, 4, W, cardH), 9, 9);
        dc.DrawRoundedRectangle(Body, new Pen(edge, chosen ? 2 : 1.1), rect, 9, 9);
        dc.PushTransform(new TranslateTransform(11, 11));
        dc.DrawGeometry(null, new Pen(color, 1.9), SymbolOf(node.Type));
        dc.Pop();
        Caption(dc, node.Id, 37, 20, 14, Text, 82, true);
        if (node.Frozen || blockedNodes.Contains(node.Id)) Caption(dc, node.Frozen ? "FREEZE" : "BLOCK", 38, 36, 8.5, Blue, 54, bold:true);
        if (state.HiddenPreviewNodes.Contains(node.Id))
            Caption(dc, "◉×", 4, 36, 8.5, Muted, 22, bold:true);
        if (heatmap && durations.TryGetValue(node.Id, out double elapsed))
            Caption(dc, elapsed.ToString("0.###", CultureInfo.InvariantCulture) + "ms", 133, 36, 8.5, edge, 66, align: TextAlignment.Right);
        Caption(dc, node.Type, 118, 21, 11, color, 84, align: TextAlignment.Right);
        dc.DrawLine(new Pen(Line, 1), new Point(1, 41), new Point(W - 1, 41));

        if (node.Type == "Number")
        {
            dc.DrawRoundedRectangle(InputFill, null, new Rect(12, 55, W - 24, 48), 5, 5);
            Caption(dc, Number(node.Value), 23, SocketY, 19, Gold, W - 46, mono: true);
        }
        else if (node.Type is "NumberSlider" or "IntegerSlider")
        {
            dc.DrawRoundedRectangle(InputFill, null, new Rect(12, 55, W - 24, 48), 5, 5);
            double shown = node.Type == "IntegerSlider" ? Math.Round(node.Value, MidpointRounding.AwayFromZero) : node.Value;
            Caption(dc, Number(shown), 23, 71, 16, Gold, W - 46, mono: true);
            double max = Math.Max(100, Math.Ceiling(Math.Abs(shown) * 2 / 10) * 10);
            double frac = Math.Clamp(shown / max, 0, 1);
            dc.DrawRoundedRectangle(Line, null, new Rect(22, 88, W - 44, 5), 2.5, 2.5);
            dc.DrawRoundedRectangle(Gold, null, new Rect(22, 88, Math.Max(6, (W - 44) * frac), 5), 2.5, 2.5);
        }
        else if (node.Type is "Boolean" or "Toggle")
        {
            dc.DrawRoundedRectangle(InputFill, null, new Rect(12, 55, W - 24, 48), 5, 5);
            string label = node.Type == "Toggle" ? (node.BoolValue ? "ON" : "OFF") : (node.BoolValue ? "true" : "false");
            Caption(dc, label, 23, SocketY, 17, node.BoolValue ? Green : Red, W - 46, bold: node.Type == "Toggle", mono: true);
        }
        else if (node.Type is "String" or "LayerPicker" or "Dropdown")
        {
            dc.DrawRoundedRectangle(InputFill, null, new Rect(12, 55, W - 24, 48), 5, 5);
            Caption(dc, node.StringValue, 23, SocketY, 14, Text, W - 46, mono: true);
        }
        else if (node.Type == "CodeBlock")
        {
            dc.DrawRoundedRectangle(InputFill, null, new Rect(12, 55, W - 24, 48), 5, 5);
            string expr = string.IsNullOrWhiteSpace(node.StringValue) ? "expr..." : node.StringValue.Replace('\r', ' ').Replace('\n', ' ');
            Caption(dc, expr, 20, 69, 11.5, Purple, W - 40, mono: true);
            Caption(dc, values.GetValueOrDefault(node.Id, "—"), 20, 89, 12, Text, W - 40, mono: true);
        }
        else if (ManualNodeSettings.IsManual(node.Type))
        {
            var manual = node.Manual ?? new ManualNodeSettings();
            bool hasPin = manual.PinnedValue != null;
            bool stale = hasPin && manual.IsStale(node.Type);
            Brush stateColor = !hasPin ? Red : stale ? Gold : Green;
            string statusText = !hasPin ? "Требуется запуск" : stale ? "Устарел · фикс." : "Зафиксирован";
            string snippet = !hasPin ? "ручной режим" : manual.PinnedValue!.Replace('\r', ' ').Replace('\n', ' ');
            dc.DrawRoundedRectangle(InputFill, null, new Rect(12, 55, W - 24, 48), 5, 5);
            Caption(dc, statusText, 23, 70, 11.5, stateColor, W - 46, bold: true);
            Caption(dc, snippet, 23, 89, 11.5, Muted, W - 46, mono: true);
        }
        int i = 0;
        foreach (var port in NodeCatalog.Ports(node.Type))
        {
            double y = FirstY + i++ * Gap;
            var typed = Accent(NodeCatalog.InputType(node.Type, port));
            bool filled = node.Inputs.TryGetValue(port, out string? input);
            Brush outline = diagnostics.Any(d => d.NodeId == node.Id && d.Port == port) ? Red : typed;
            dc.DrawEllipse(filled ? outline : Body, new Pen(outline, 2), new Point(0, y), 4.5, 4.5);
            string portLabel = port;
            if (node.InputLevels != null && node.InputLevels.TryGetValue(port, out var lvlSpec))
                portLabel = $"{port} @L{lvlSpec.Level}{(lvlSpec.KeepListStructure ? "*" : "")}";
            Caption(dc, portLabel, 14, y, lvlSpecTag(node, port) ? 10.5 : 12.5,
                lvlSpecTag(node, port) ? Gold : Muted, 96, mono: true);
            string value = input == null ? "—" : values.GetValueOrDefault(input, input);
            Caption(dc, value, 110, y, 12, Text, node.Type == "Add" ? 30 : 90, mono: true,
                align: node.Type == "Add" ? TextAlignment.Left : TextAlignment.Right);
        }
        if (node.Lacing != LacingMode.Auto)
        {
            string badge = node.Lacing switch
            {
                LacingMode.Shortest => "S",
                LacingMode.Longest => "L",
                LacingMode.CrossProduct => "×",
                _ => ""
            };
            dc.DrawRoundedRectangle(Purple, null, new Rect(W - 26, cardH - 22, 18, 16), 4, 4);
            Caption(dc, badge, W - 26, cardH - 14, 10.5, Board, 18, bold: true, align: TextAlignment.Center);
        }
        if (node.Type == "Add")
            Caption(dc, values.GetValueOrDefault(node.Id, "—"), 134, SocketY, 15, Purple, 66,
                true, true, TextAlignment.Right);
        if (outputs.Contains(node.Id))
            dc.DrawRoundedRectangle(Green, null, new Rect(W - 2, 61, 4, cardH - 86), 2, 2);
        dc.DrawEllipse(color, new Pen(Board, 1.7), new Point(W, cardH / 2 + 18), 6.3, 6.3);
        dc.Pop();
    }

    private static bool lvlSpecTag(EditorNode node, string port) =>
        node.InputLevels != null && node.InputLevels.ContainsKey(port);

    private static Brush SafeBrush(string hex, Brush fallback)
    {
        try { return Ink(hex.TrimStart('#')); }
        catch { return fallback; }
    }
}
