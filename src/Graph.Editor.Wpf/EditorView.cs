using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Graph.Core;
using Graph.Editing;
using static Graph.Editor.Wpf.Ui;

namespace Graph.Editor.Wpf;

internal sealed partial class EditorView : DockPanel
{
    private readonly GraphCanvas canvas = new();
    private readonly Projection projection = new();
    private readonly ShadedViewport shaded;
    private readonly IGeometryKernel? geometryKernel;
    private bool showShaded;
    private FrameworkElement shadeControls = null!;
    private readonly StackPanel properties = new();
    private readonly StackPanel watchPanel = new();
    private readonly StackPanel reviewDetails = new() { Visibility = Visibility.Collapsed };
    private UIElement library = null!;
    private StackPanel libraryEntriesPanel = null!;
    private TextBox librarySearch = null!;
    private readonly HashSet<string> runningManualNodes = new(StringComparer.Ordinal);
    private Button arrange = null!;
    private readonly TextBlock zoom = Label("", 13, Text, true);
    private readonly TextBlock fileName = Label("", 14, Text, true);
    private readonly TextBlock summary = Label("", 12, Muted);
    private readonly TextBlock cadLiveBadge = Label("", 12, Muted);
    private readonly TextBlock status = Label("", 13);
    private readonly TextBlock nodeCount = Label("", 12, Muted);
    private readonly Border statusLight = new() { Width = 8, Height = 8, CornerRadius = new CornerRadius(4) };
    private Button undo = null!, redo = null!, export = null!;
    private Button runButton = null!, autoButton = null!, stopButton = null!, aiButton = null!, sessionButton = null!, liveCadButton = null!, autoSyncButton = null!;
    private Border conflictBar = null!;
    private TextBlock conflictText = null!;
    private readonly CadLivePreviewController cadLive = new();
    internal CadLivePreviewController LivePreview => cadLive;
    private GraphSessionServer? sessionServer;
    private Border assistantBar = null!, proposalCard = null!;
    private Border quickSearchOverlay = null!;
    private TextBox quickSearchBox = null!;
    private ListBox quickSearchList = null!;
    private TextBox aiPrompt = null!;
    private TextBlock proposalSummary = null!, aiPlaceholder = null!;
    private Button acceptProposalButton = null!, rejectProposalButton = null!;
    private CancellationTokenSource? runCts;
    private bool isRunning;
    private Workspace workspace;
    private string? selected;
    private TextBox? number;
    private Slider? numberSlider;
    private TextBlock? sliderMinLabel, sliderMaxLabel;
    private bool sliderDirty;
    private TextBox? idInput;
    private GraphDocument Document => workspace.Graph;

    public EditorView(Workspace initial, IGeometryKernel? geometryKernel = null)
    {
        workspace = initial;
        this.geometryKernel = geometryKernel;
        shaded = new ShadedViewport(geometryKernel) { Visibility = Visibility.Collapsed };
        shaded.NodePicked += id =>
        {
            if (!canvas.Reviewing && CommitNumber() && CommitRename())
            {
                Select(id, reveal: true);
                cadLive.HighlightNodeInCad(Document.Result, id);
            }
        };
        Background = Ui.Panel;
        TextElement.SetFontFamily(this, Sans);
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        DockItem(this, Toolbar(), Dock.Top);
        DockItem(this, Rule(), Dock.Top);
        DockItem(this, StatusBar(), Dock.Bottom);
        DockItem(this, Rule(), Dock.Bottom);
        conflictText = Label("", 12, Gold);
        conflictText.TextWrapping = TextWrapping.Wrap;
        var keepDwgBtn = Tool("check", "Оставить ручную правку DWG и снять предупреждение", () => cadLive.ResolveKeepDwgEdits(), "Сохранить правку DWG", Gold);
        var overwriteBtn = Tool("auto", "Перезаписать конфликтные объекты DWG из графа", () => _ = OverwriteConflictsFromGraphAsync(), "Перезаписать из графа", Red);
        var conflictRow = new DockPanel();
        DockItem(conflictRow, Row(keepDwgBtn, overwriteBtn), Dock.Right);
        conflictRow.Children.Add(conflictText);
        conflictBar = new Border
        {
            Child = conflictRow,
            Background = Board,
            BorderBrush = Gold,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 6, 16, 6),
            Visibility = Visibility.Collapsed
        };
        DockItem(this, conflictBar, Dock.Bottom);
        library = Library();
        DockItem(this, library, Dock.Left);
        DockItem(this, Inspector(), Dock.Right);
        Children.Add(Floor());
        canvas.ViewChanged += () => zoom.Text = $"{Math.Round(canvas.Zoom * 100)}%";
        canvas.SelectNode += id => Select(id);
        canvas.EditNumber += FocusNumber;
        canvas.Moved += (id, to) => { workspace.Move(id, to); Refresh(); };
        canvas.Command += command => Apply(command);
        cadLive.StateChanged += OnCadLiveStateChanged;
        cadLive.ContextUpdated += OnCadContextUpdated;
        cadLive.DwgNodeSelected += OnDwgNodeSelected;
        Loaded += (_, _) => canvas.Focus();
        PreviewKeyDown += Shortcut;
        PreviewMouseDown += (_, e) =>
        {
            if (number?.IsKeyboardFocusWithin == true && !number.IsMouseOver && !CommitNumber())
                e.Handled = true;
        };
        LoadDocument(initial);
    }

    private UIElement Toolbar()
    {
        var bar = new DockPanel { Margin = new Thickness(18, 11, 16, 11), LastChildFill = false };
        var title = Label("Graph Editor", 17, Text, true);
        title.Margin = new Thickness(10, 0, 18, 0);
        var brand = Row(Icon("logo", Gold, 28), title);
        brand.Width = 167;
        DockItem(bar, brand, Dock.Left);
        DockItem(bar, Tool("plus", "Новый граф  Ctrl+N", New), Dock.Left);
        DockItem(bar, Tool("open", "Открыть .json или .nvp  Ctrl+O", Open, "Открыть"), Dock.Left);
        DockItem(bar, Tool("save", "Сохранить проект .nvp  Ctrl+S\nСохранить как  Ctrl+Shift+S",
            () => Save(false), "Сохранить"), Dock.Left);
        DockItem(bar, Rule(true), Dock.Left);
        undo = Tool("undo", "Отменить  Ctrl+Z", () => Travel(false));
        redo = Tool("redo", "Повторить  Ctrl+Y", () => Travel(true));
        DockItem(bar, undo, Dock.Left);
        DockItem(bar, redo, Dock.Left);
        DockItem(bar, Rule(true), Dock.Left);
        runButton = Tool("play", "Выполнить граф  F5", RunGraph, "Запуск", Green);
        autoButton = Tool("auto", "Автопересчёт: включён", ToggleAutoRun, "Авто", Gold);
        stopButton = Tool("stop", "Остановить вычисление", StopRun, null, Red);
        stopButton.IsEnabled = false;
        DockItem(bar, runButton, Dock.Left);
        DockItem(bar, autoButton, Dock.Left);
        DockItem(bar, stopButton, Dock.Left);
        DockItem(bar, Rule(true), Dock.Left);
        aiButton = Tool("spark", "AI-ассистент · локальные шаблоны и проверка JSON", ToggleAssistant, "AI", Purple);
        sessionButton = Tool("auto", "Общая сессия MCP: доступ закрыт", ToggleSession, "MCP", Muted);
        liveCadButton = Tool("live", "Live-предпросмотр в nanoCAD: выключен", ToggleLiveCad, "Live CAD", Blue);
        liveCadButton.Opacity = 0.6;
        autoSyncButton = Tool("auto", "Auto Sync в DWG (только HumanLocal, требует NVPLIVESYNC в nanoCAD): выключен", ToggleAutoSync, "Auto Sync", Green);
        autoSyncButton.Opacity = 0.55;
        autoSyncButton.IsEnabled = false;
        DockItem(bar, aiButton, Dock.Left);
        DockItem(bar, sessionButton, Dock.Left);
        DockItem(bar, liveCadButton, Dock.Left);
        DockItem(bar, autoSyncButton, Dock.Left);
        DockItem(bar, Tool("module", "Менеджер пакетов расширений NVP (nvp-package.json)", OpenPackageManager, "Пакеты", Blue), Dock.Left);
        DockItem(bar, Tool("play", "Открыть параметрическую форму NVP Player", OpenPlayer, "Player", Green), Dock.Left);
        export = Tool("export", "Экспорт готового графа для CLI и nanoCAD  Ctrl+E", Export,
            "Экспорт JSON", Gold, Ink("413627"));
        export.Padding = new Thickness(14, 9, 14, 9);
        DockItem(bar, export, Dock.Right);
        return bar;
    }

    private UIElement StatusBar()
    {
        var bar = new DockPanel { Margin = new Thickness(18, 0, 18, 0), Height = 36 };
        statusLight.Margin = new Thickness(0, 0, 9, 0);
        DockItem(bar, statusLight, Dock.Left);
        DockItem(bar, summary, Dock.Right);
        cadLiveBadge.Margin = new Thickness(0, 0, 14, 0);
        cadLiveBadge.Visibility = Visibility.Collapsed;
        DockItem(bar, cadLiveBadge, Dock.Right);
        status.Cursor = Cursors.Hand;
        status.Margin = new Thickness(0, 0, 14, 0);
        status.MouseLeftButtonDown += (_, _) =>
        {
            var errorNodes = Document.Diagnostics.Where(d => d.NodeId != null)
                .Select(d => d.NodeId!).Distinct(StringComparer.Ordinal).ToList();
            if (errorNodes.Count == 0) return;
            int idx = selected != null ? errorNodes.IndexOf(selected) : -1;
            Select(errorNodes[(idx + 1) % errorNodes.Count], true);
        };
        bar.Children.Add(status);
        return bar;
    }

    private UIElement Library()
    {
        var pane = new DockPanel { LastChildFill = true, Width = 192, Margin = new Thickness(0, 0, 1, 0) };
        var help = new StackPanel { Margin = new Thickness(16, 10, 10, 16) };
        foreach (var (keys, text) in new[] { ("Мышь", "Связать порты"), ("ПКМ", "Разорвать связь"),
            ("Колесо", "Масштаб"), ("F", "Весь граф") })
        {
            var key = Label(keys, 11, Text, true);
            key.Width = 49;
            var hint = Row(key, Label(text, 12, Muted));
            hint.Height = 25;
            help.Children.Add(hint);
        }
        DockItem(pane, help, Dock.Bottom);
        var list = new StackPanel { Margin = new Thickness(12, 18, 12, 12) };
        list.Children.Add(Heading("Библиотека"));
        var extRow = Row(
            Tool("subgraph", "Сохранить текущий граф как подграф (.nvpsub.json)", SaveAsSubgraph, "Подграф", Gold),
            Tool("open", "Импортировать подграф (.nvpsub.json)", ImportSubgraph, null, Gold),
            Tool("module", "Загрузить модуль узлов (.dll)", LoadNodeModule, null, Blue));
        extRow.Margin = new Thickness(0, -4, 0, 10);
        list.Children.Add(extRow);
        var search = Input();
        librarySearch = search;
        var placeholder = Label("Поиск узлов", 12, Muted);
        placeholder.IsHitTestVisible = false;
        placeholder.Margin = new Thickness(4, 0, 0, 0);
        var field = new Grid();
        field.Children.Add(placeholder);
        field.Children.Add(search);
        var searchBar = new DockPanel();
        DockItem(searchBar, Icon("search", Muted, 15), Dock.Left);
        searchBar.Children.Add(field);
        var box = Box(searchBar, Board);
        box.Padding = new Thickness(9, 2, 5, 2);
        box.Margin = new Thickness(2, 0, 2, 14);
        list.Children.Add(box);
        libraryEntriesPanel = new StackPanel();
        list.Children.Add(libraryEntriesPanel);
        RebuildLibraryList();
        search.TextChanged += (_, _) =>
        {
            placeholder.Visibility = search.Text.Length > 0 ? Visibility.Hidden : Visibility.Visible;
            FilterLibraryList();
        };
        pane.Children.Add(Scroll(list));
        return new Border { BorderBrush = Line, BorderThickness = new Thickness(0, 0, 1, 0), Child = pane };
    }

    internal void RebuildLibraryList()
    {
        if (libraryEntriesPanel == null) return;
        libraryEntriesPanel.Children.Clear();
        foreach (var desc in NodeCatalog.All)
        {
            string type = desc.Type;
            var labels = new StackPanel { Margin = new Thickness(10, 0, 0, 0) };
            labels.Children.Add(Label(desc.DisplayName, 14, Text, true));
            labels.Children.Add(Label(type, 12, Muted));
            var content = new DockPanel();
            DockItem(content, Icon(type, Accent(type), 20), Dock.Left);
            DockItem(content, Icon("plus", Muted, 14), Dock.Right);
            content.Children.Add(labels);
            var add = Action(content, $"Добавить узел «{desc.DisplayName}» — {desc.Description}", () => Add(type));
            add.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            add.Padding = new Thickness(9, 9, 9, 9);
            add.Tag = type;
            libraryEntriesPanel.Children.Add(add);
        }
        FilterLibraryList();
    }

    private void FilterLibraryList()
    {
        if (libraryEntriesPanel == null || librarySearch == null) return;
        var matched = NodeCatalog.Search(librarySearch.Text).Select(d => d.Type).ToHashSet(StringComparer.Ordinal);
        foreach (UIElement child in libraryEntriesPanel.Children)
        {
            if (child is Button b && b.Tag is string type)
                b.Visibility = matched.Contains(type) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private UIElement Floor()
    {
        var surface = new Grid { Background = Board, ClipToBounds = true };
        surface.Children.Add(canvas);
        var file = Row(fileName, Rule(true), nodeCount);
        var badge = Box(file, Board, 4);
        badge.Padding = new Thickness(7, 4, 7, 4);
        badge.Margin = new Thickness(14);
        badge.HorizontalAlignment = HorizontalAlignment.Left;
        badge.VerticalAlignment = VerticalAlignment.Top;
        badge.IsHitTestVisible = false;
        fileName.MaxWidth = 255;
        surface.Children.Add(badge);
        zoom.Width = 54;
        zoom.TextAlignment = TextAlignment.Center;
        var buttons = Row(
            Tool("minus", "Уменьшить", () => canvas.ZoomBy(1 / 1.2)), zoom,
            Tool("plus", "Увеличить", () => canvas.ZoomBy(1.2)), Rule(true),
            Tool("fit", "Показать граф целиком  F", canvas.Fit),
            arrange = Tool("layout", "Расположить узлы автоматически", () =>
            {
                workspace.Rearrange();
                canvas.Fit();
                Refresh();
            }), Rule(true),
            Tool("subgraph", "Сгруппировать выбранные узлы (Ctrl+клик)", AddGroupFromSelection, "Группа", Blue),
            Tool("spark", "Добавить заметку на канву", AddNoteOnCanvas, "Заметка", Gold),
            Tool("fit", "Выровнять выбранные узлы по вертикали", AlignSelection, "Выровнять", Muted),
            Tool("auto", "Heatmap: подсветить время вычисления карточек", () => canvas.Heatmap = !canvas.Heatmap, "мс", Gold),
            Tool("subgraph", "Именованные реле: скрывать неактивные линии к/от Relay (связи сохраняются)", () => canvas.HideRelayWires = !canvas.HideRelayWires, "Шины", Purple));
        var controls = Box(buttons, Ui.Panel, 7, 3);
        controls.BorderThickness = new Thickness(1);
        controls.BorderBrush = Line;
        controls.HorizontalAlignment = HorizontalAlignment.Left;
        controls.VerticalAlignment = VerticalAlignment.Bottom;
        controls.Margin = new Thickness(18);
        surface.Children.Add(controls);

        // Quick node search overlay (Ctrl+Space)
        quickSearchBox = Input();
        quickSearchBox.FontSize = 13;
        quickSearchBox.ToolTip = "Быстрый поиск узла (Ctrl+Space)";
        quickSearchBox.TextChanged += (_, _) => UpdateQuickSearchResults();
        quickSearchBox.PreviewKeyDown += QuickSearchKeyDown;
        quickSearchList = new ListBox
        {
            Background = Board,
            Foreground = Text,
            BorderThickness = new Thickness(0),
            MaxHeight = 220,
            Margin = new Thickness(0, 6, 0, 0)
        };
        quickSearchList.MouseDoubleClick += (_, _) => CommitQuickSearch();
        var qsHeader = Label("Быстрый поиск узла  ·  Enter — добавить, Esc — закрыть", 11, Muted);
        qsHeader.Margin = new Thickness(0, 0, 0, 6);
        var qsStack = new StackPanel();
        qsStack.Children.Add(qsHeader);
        var qsBox = Box(quickSearchBox, Board, 6, 4);
        qsBox.BorderBrush = Blue;
        qsBox.BorderThickness = new Thickness(1);
        qsStack.Children.Add(qsBox);
        qsStack.Children.Add(quickSearchList);
        quickSearchOverlay = new Border
        {
            Child = qsStack,
            Width = 340,
            Background = Ui.Panel,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 64, 0, 0),
            Visibility = Visibility.Collapsed
        };
        surface.Children.Add(quickSearchOverlay);
        var floor = new DockPanel { Background = Board };
        DockItem(floor, AssistantPanel(), Dock.Top);
        floor.Children.Add(surface);
        return floor;
    }

    private UIElement AssistantPanel()
    {
        var stack = new StackPanel();
        var promptRow = new DockPanel();
        var generate = Tool("spark", "Сгенерировать предложение графа", GenerateProposalFromPrompt, "Предложить", Purple);
        DockItem(promptRow, generate, Dock.Right);
        DockItem(promptRow, Tool("open", "Предложить замену графа из JSON без применения", ReviewJson, "JSON"), Dock.Right);
        aiPrompt = Input();
        aiPrompt.ToolTip = "Опишите параметрическую модель по шаблону. Ферма 12 м с 8 секциями, сетка колонн 4x3 или радиальный массив";
        aiPlaceholder = Label("Шаблон · ферма 12 м с 8 секциями", 12, Muted);
        aiPlaceholder.IsHitTestVisible = false;
        aiPlaceholder.Margin = new Thickness(4, 0, 0, 0);
        aiPrompt.TextChanged += (_, _) =>
            aiPlaceholder.Visibility = aiPrompt.Text.Length > 0 ? Visibility.Hidden : Visibility.Visible;
        aiPrompt.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { GenerateProposalFromPrompt(); e.Handled = true; }
        };
        var inputGrid = new Grid();
        inputGrid.Children.Add(aiPlaceholder);
        inputGrid.Children.Add(aiPrompt);
        var inputBox = Box(inputGrid, Board, 6, 2);
        inputBox.BorderBrush = Line;
        inputBox.BorderThickness = new Thickness(1);
        inputBox.Margin = new Thickness(0, 0, 8, 0);
        promptRow.Children.Add(inputBox);
        stack.Children.Add(promptRow);

        var reviewRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        acceptProposalButton = Tool("check", "Принять предложение (одно действие Undo)", AcceptPendingProposal, "Принять", Green);
        rejectProposalButton = Tool("close", "Отклонить предложение без изменений", RejectPendingProposal, "Отклонить", Red);
        var actions = Row(acceptProposalButton, rejectProposalButton);
        DockItem(reviewRow, actions, Dock.Right);
        proposalSummary = Label("", 12, Text);
        proposalSummary.TextWrapping = TextWrapping.Wrap;
        proposalSummary.Margin = new Thickness(0, 0, 10, 0);
        reviewRow.Children.Add(proposalSummary);

        proposalCard = new Border
        {
            Child = reviewRow,
            Background = Board,
            BorderBrush = Purple,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6, 8, 6),
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed
        };
        stack.Children.Add(proposalCard);

        assistantBar = new Border
        {
            Child = stack,
            Background = Ui.Panel,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(14, 10, 14, 0),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed
        };
        return assistantBar;
    }

    private UIElement Inspector()
    {
        var panel = new DockPanel { Width = 260 };
        var view = new StackPanel { Margin = new Thickness(14, 18, 14, 16) };
        var projHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var modeSwitch = Row(
            Action(Label("XY", 10.5, Muted, true), "Проекция XY", () => ShowWireframe(ProjectionMode.XY)),
            Action(Label("XZ", 10.5, Muted, true), "Проекция XZ", () => ShowWireframe(ProjectionMode.XZ)),
            Action(Label("3D", 10.5, Muted, true), "Интерактивная 3D-проекция (ЛКМ орбита, ПКМ панорама, колесо зум)", () => ShowWireframe(ProjectionMode.Iso)),
            Action(Label("Персп", 10.5, Muted, true), "Перспектива в 3D-вьюпорте", () => { if (showShaded) shaded.IsPerspective = !shaded.IsPerspective; else { ShowWireframe(ProjectionMode.Iso); projection.IsPerspective = !projection.IsPerspective; } }),
            Action(Label("Изол", 10.5, Muted, true), "Изолировать выбранный узел", () => { if (showShaded) shaded.IsolateSelected = !shaded.IsolateSelected; else projection.IsolateSelected = !projection.IsolateSelected; if (showShaded ? shaded.IsolateSelected : projection.IsolateSelected) cadLive.HighlightNodeInCad(Document.Result, selected); }),
            Action(Label("Сброс", 10.5, Muted, true), "Сбросить 3D-камеру", () => { if(showShaded) shaded.ResetCamera(); else projection.ResetCamera(); }));
        DockItem(projHeader, modeSwitch, Dock.Right);
        var projTitle = Label("Проекция", 16, Text, true);
        projTitle.Margin = new Thickness(3, 0, 0, 0);
        projHeader.Children.Add(projTitle);
        view.Children.Add(projHeader);
        var modes = Row(
            Action(Label("Тени", 11, Blue, true), "Затенённый 3D-вьюпорт (Basic или подключённое ядро)", ToggleShaded),
            Action(Label("Вписать", 10.5, Muted, true), "Вписать выбранное тело", () => { if (showShaded) shaded.ZoomToSelection(); else projection.ResetCamera(); }),
            Action(Label("Прозр.", 10.5, Muted, true), "Прозрачность затенённой сцены", () => { shaded.Transparent = !shaded.Transparent; }));
        view.Children.Add(modes);
        shadeControls = BuildShadeControls();
        shadeControls.Visibility = Visibility.Collapsed;
        view.Children.Add(shadeControls);
        var viewportHost = new Grid();
        viewportHost.Children.Add(projection);
        viewportHost.Children.Add(shaded);
        SizeChanged += (_, _) => viewportHost.Height = Math.Clamp(ActualHeight - 510, 112, 235);
        viewportHost.Height = 186;
        view.Children.Add(new Border { Child = viewportHost, BorderBrush = Line, BorderThickness = new Thickness(1) });
        DockItem(panel, view, Dock.Top);
        DockItem(panel, Rule(), Dock.Top);
        properties.Margin = new Thickness(17, 16, 17, 16);
        reviewDetails.Margin = properties.Margin;
        var inspector = new Grid();
        inspector.Children.Add(properties);
        inspector.Children.Add(reviewDetails);
        panel.Children.Add(Scroll(inspector));
        return new Border { BorderBrush = Line, BorderThickness = new Thickness(1, 0, 0, 0), Child = panel };
    }

    private FrameworkElement BuildShadeControls()
    {
        var row = new StackPanel();
        var native = new CheckBox
        {
            Content = "Ядро (без подмены Basic)", Foreground = Text,
            IsEnabled = shaded.NativeAvailable, IsChecked = shaded.NativeMode,
            ToolTip = shaded.NativeAvailable ? "Использовать подключённое автономное ядро" : "Нативное ядро не установлено/не подключено",
            FontSize = 11, Margin = new Thickness(0, 3, 0, 3)
        };
        native.Click += (_, _) => shaded.NativeMode = native.IsChecked == true;
        row.Children.Add(native);
        var section = new ComboBox { FontSize = 11, Margin = new Thickness(0, 3, 0, 3) };
        foreach (string axis in new[] { "Нет сечения", "X", "Y", "Z" }) section.Items.Add(axis);
        section.SelectedIndex = 0;
        var fraction = new Slider { Minimum = 0, Maximum = 1, Value = .5, IsEnabled = false, Width = 90,
            ToolTip = "Положение секущей плоскости; отсечение сетки предпросмотра, не CAD-тела" };
        void Section()
        {
            string axis = section.SelectedIndex > 0 ? (string)section.SelectedItem : "";
            fraction.IsEnabled = axis.Length != 0;
            shaded.SetSection(axis, fraction.Value);
        }
        section.SelectionChanged += (_, _) => Section();
        fraction.ValueChanged += (_, _) => Section();
        row.Children.Add(Row(section, fraction));
        row.Children.Add(Action(Label("Произвольная плоскость…", 10.5, Muted, true), "Сечение по нормали и расстоянию в единицах графа", CustomSection));
        return row;
    }

    private void CustomSection()
    {
        var fields = new TextBox[4];
        var form = new StackPanel { Margin = new Thickness(14) };
        var names = new[] { "Нормаль X", "Нормаль Y", "Нормаль Z", "Расстояние от начала" };
        for (int i=0;i<4;i++)
        {
            form.Children.Add(Label(names[i],12,Text));
            fields[i]=new TextBox { Text=i==2?"1":"0", Margin=new Thickness(0,2,0,8) };
            form.Children.Add(fields[i]);
        }
        var dialog = new Window{Owner=Host,Title="Секущая плоскость", Content=form, SizeToContent=SizeToContent.WidthAndHeight,
            MinWidth=270, Background=Ui.Panel, WindowStartupLocation=WindowStartupLocation.CenterOwner};
        form.Children.Add(Tool("check","Применить плоскость предпросмотра",()=>
        {
            double Read(int i)
            {
                if (double.TryParse(fields[i].Text,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.CurrentCulture,out double v)
                    || double.TryParse(fields[i].Text,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out v)) return v;
                throw new ArgumentException("Введите конечные числа.");
            }
            try { shaded.SetCustomSection(new Point3(Read(0),Read(1),Read(2)),Read(3)); dialog.Close(); }
            catch (ArgumentException ex) { MessageBox.Show(dialog,ex.Message,"Сечение",MessageBoxButton.OK,MessageBoxImage.Warning); }
        },"Применить",Green));
        dialog.ShowDialog();
    }

    private void ShowWireframe(ProjectionMode mode)
    {
        showShaded = false;
        shaded.Visibility = Visibility.Collapsed;
        shaded.Deactivate();
        shadeControls.Visibility = Visibility.Collapsed;
        projection.Visibility = Visibility.Visible;
        projection.Mode = mode;
    }

    private void ToggleShaded()
    {
        if (showShaded) { ShowWireframe(ProjectionMode.Iso); return; }
        showShaded = true;
        projection.Visibility = Visibility.Collapsed;
        shadeControls.Visibility = Visibility.Visible;
        shaded.Visibility = Visibility.Visible;
        Refresh();
    }

    private static ScrollViewer Scroll(UIElement child) => new()
    {
        Content = child, ClipToBounds = true,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private static TextBlock Heading(string title)
    {
        var heading = Label(title, 16, Text, true);
        heading.Margin = new Thickness(3, 0, 0, 14);
        return heading;
    }
}
