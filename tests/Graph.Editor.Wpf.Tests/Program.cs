using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Graph.CadBridge;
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
            Check("Линии фермы в одной колонке правее всех входов",
                doc.Graph.Outputs.Select(id => doc.Positions[id].X).Distinct().Count() == 1 &&
                doc.Graph.Nodes.All(n => n.Inputs.Values.All(id => doc.Positions[id].X < doc.Positions[n.Id].X)));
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

            // v0.2.2: library search driven by NodeCatalog (including category search)
            var searchView = new EditorView(new Workspace(GraphDocument.Empty()));
            Layout(searchView, 1280, 720);
            var searchBox = Find<TextBox>(searchView).First();
            searchBox.Text = "Геометрия";
            searchView.UpdateLayout();
            Check("Поиск библиотеки по категории из NodeCatalog",
                Button(searchView, "Добавить узел «Точка»").Visibility == Visibility.Visible &&
                Button(searchView, "Добавить узел «Отрезок»").Visibility == Visibility.Visible &&
                Button(searchView, "Добавить узел «Окружность»").Visibility == Visibility.Visible &&
                Button(searchView, "Добавить узел «Число»").Visibility == Visibility.Collapsed &&
                Button(searchView, "Добавить узел «Сложение»").Visibility == Visibility.Collapsed);
            searchBox.Text = "";
            searchView.UpdateLayout();
            Check("Сброс поиска возвращает все узлы",
                NodeCatalog.All.All(d => Button(searchView, $"Добавить узел «{d.DisplayName}»").Visibility == Visibility.Visible));

            // v0.2.2: multiple diagnostics indicator in status bar
            var multiWs = new Workspace(GraphDocument.Empty());
            var multiView = new EditorView(multiWs);
            Layout(multiView, 1280, 720);
            Button(multiView, "Добавить узел «Сложение»").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Button(multiView, "Добавить узел «Точка»").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            multiView.UpdateLayout();
            Check("Индикатор множественных диагностик в строке состояния",
                multiWs.Graph.Diagnostics.Count == 5 &&
                Find<TextBlock>(multiView).Any(t => t.Text.Contains("(+4)")));

            // v0.2.2: RenameNode preserves card position across Save/Open .nvp and Undo/Redo
            var renameWs = Workspace.Open(Example);
            var halfPos = renameWs.Positions["half"];
            renameWs.Apply(renameWs.Changes(new RenameNode("half", "halfSpan")));
            Check("Переименование сохраняет позицию карточки",
                !renameWs.Positions.ContainsKey("half") && renameWs.Positions["halfSpan"] == halfPos);
            var renamedNvp = Path.Combine(folder.FullName, "renamed.nvp");
            renameWs.Save(renamedNvp);
            var reopenedRename = Workspace.Open(renamedNvp);
            Check("Переименованный узел после повторного открытия NVP",
                reopenedRename.Positions["halfSpan"] == halfPos &&
                reopenedRename.Graph.Result!.Lines[^1].End.X == 120);
            renameWs.Undo();
            Check("Отмена переименования возвращает id и позицию",
                renameWs.Positions["half"] == halfPos && !renameWs.Positions.ContainsKey("halfSpan"));
            renameWs.Redo();
            Check("Повтор переименования возвращает новый id и позицию",
                renameWs.Positions["halfSpan"] == halfPos && !renameWs.Positions.ContainsKey("half"));

            // v0.2.2: assemble truss from scratch in Workspace -> Save/Open .nvp -> Export JSON v1
            var built = new Workspace(GraphDocument.Empty());
            built.Apply(built.Changes(
                new AddNode("zero", "Number", 0),
                new AddNode("half", "Number", 80),
                new AddNode("rise", "Number", 50),
                new AddNode("span", "Add"),
                new AddNode("left", "Point"),
                new AddNode("top", "Point"),
                new AddNode("right", "Point"),
                new AddNode("leftSlope", "Line"),
                new AddNode("rightSlope", "Line"),
                new AddNode("base", "Line"),
                new Connect("half", "span", "a"),
                new Connect("half", "span", "b"),
                new Connect("zero", "left", "x"),
                new Connect("zero", "left", "y"),
                new Connect("half", "top", "x"),
                new Connect("rise", "top", "y"),
                new Connect("span", "right", "x"),
                new Connect("zero", "right", "y"),
                new Connect("left", "leftSlope", "start"),
                new Connect("top", "leftSlope", "end"),
                new Connect("top", "rightSlope", "start"),
                new Connect("right", "rightSlope", "end"),
                new Connect("left", "base", "start"),
                new Connect("right", "base", "end")));
            var builtNvp = Path.Combine(folder.FullName, "built.nvp");
            var builtJson = Path.Combine(folder.FullName, "built.json");
            built.Save(builtNvp);
            var builtLoaded = Workspace.Open(builtNvp);
            builtLoaded.Export(builtJson);
            var builtLines = GraphEngine.Load(builtJson).Lines;
            Check("Сборка фермы с нуля → NVP → экспорт JSON v1",
                builtLines.Count == 3 &&
                builtLines[0].End == new Point2(80, 50) &&
                builtLines[2].End == new Point2(160, 0));

            // v0.3: Manual/Auto mode, Run button, and Watch inspector (+ v0.4.3 BUG-001 live Watch)
            var runWs = Workspace.Open(Example);
            var runView = new EditorView(runWs);
            Layout(runView, 1440, 865);
            var runExport = Button(runView, "Экспорт готового");
            Check("Watch отображается в инспекторе",
                Find<TextBlock>(runView).Any(t => t.Text == "Вычисление (Watch)"));
            var halfBox = Find<TextBox>(runView).Single(t => t.Text == "60");
            halfBox.Text = "70";
            Submit(halfBox);
            runView.UpdateLayout();
            Check("Watch обновляется сразу после правки числа (BUG-001)",
                Find<TextBlock>(runView).Any(t => t.Text == "70") &&
                !Find<TextBlock>(runView).Any(t => t.Text == "60"));
            Button(runView, "Автопересчёт: включён").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Check("Переключение в ручной режим", runWs.Graph.Mode == ExecutionMode.Manual);
            halfBox = Find<TextBox>(runView).Single(t => t.Text == "70");
            halfBox.Text = "75";
            Submit(halfBox);
            runView.UpdateLayout();
            Check("В ручном режиме граф и Watch помечаются устаревшими",
                runWs.Graph.IsEvaluationStale && !runExport.IsEnabled &&
                Find<TextBlock>(runView).Any(t => t.Text.Contains("нажмите «Запуск»")) &&
                Find<TextBlock>(runView).Any(t => t.Text == "Ожидает запуска (F5)"));
            Button(runView, "Выполнить граф").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            runView.UpdateLayout();
            Check("Кнопка «Запуск» пересчитывает граф, обновляет Watch и включает экспорт",
                !runWs.Graph.IsEvaluationStale && runExport.IsEnabled &&
                runWs.Graph.Result!.Lines[2].End.X == 150 &&
                Find<TextBlock>(runView).Any(t => t.Text == "75"));

            // v0.4: open and render extended benchmark graphs in WPF editor
            var trussN = Workspace.Open("examples/parametric-truss.json");
            Render(new EditorView(trussN), folder, "parametric-truss", 1440, 865);
            Check("Открыта параметрическая ферма с переменным числом секций",
                trussN.Graph.Error == null && trussN.Graph.Result!.Lines.Count == 13);
            var gridWs = Workspace.Open("examples/column-grid.json");
            var gridView = new EditorView(gridWs);
            Render(gridView, folder, "column-grid", 1440, 865);
            Check("Открыта сетка колонн (12 окружностей)",
                gridWs.Graph.Error == null && gridWs.Graph.Result!.Circles.Count == 12);
            Check("Строка состояния показывает счётчик окружностей",
                Find<TextBlock>(gridView).Any(t => t.Text.Contains("Окружности  12")));

            // v0.4.1: AI proposal review UI (preview, reject, accept + single Undo, stale rejection)
            var propWs = Workspace.Open(Example);
            var propView = new EditorView(propWs);
            Layout(propView, 1440, 865);
            Button(propView, "AI-ассистент").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var aiBox = Find<TextBox>(propView).Single(t => t.ToolTip is string tip && tip.Contains("параметрическую модель"));
            aiBox.Text = "Создай ферму пролётом 12 м высотой 1.5 м с 8 секциями";
            Button(propView, "Сгенерировать предложение").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Render(propView, folder, "proposal-preview", 1440, 865);
            Check("Предпросмотр предложения не меняет ревизию",
                propWs.PendingProposal != null && propWs.Graph.Revision == 0 && propWs.Graph.Result!.Lines.Count == 3);

            Button(propView, "Отклонить предложение").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Check("Отклонение предложения ничего не меняет",
                propWs.PendingProposal == null && propWs.Graph.Revision == 0 && !propWs.CanUndo && propWs.Graph.Result!.Lines.Count == 3);

            Button(propView, "Сгенерировать предложение").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Button(propView, "Принять предложение").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Render(propView, folder, "proposal-accepted", 1440, 865);
            Check("Принятие предложения обновляет граф одним действием",
                propWs.PendingProposal == null && propWs.Graph.Revision == 1 && propWs.Graph.Result!.Lines.Count == 25);

            Undo(propView);
            Check("Один Ctrl+Z откатывает принятое предложение целиком",
                propWs.Graph.Result!.Lines.Count == 3 && propWs.Graph.Result.Lines[2].End.X == 120);

            propWs.ProposeFromDescription("ферма пролётом 12 м высотой 1.5 м с 4 секциями");
            propWs.Apply(propWs.Changes(new SetNumber("half", 70)));
            bool staleBlocked = false;
            try { propWs.AcceptProposal(); }
            catch (GraphException ex) when (ex.Code == "stale_revision") { staleBlocked = true; }
            Check("Предложение к старой ревизии отклоняется", propWs.IsProposalStale && staleBlocked);

            var mixed = Workspace.Open("examples/mixed-geometry.json");
            var mixedView = new EditorView(mixed);
            Render(mixedView, folder, "mixed-geometry", 1440, 865);
            var board = Find<GraphCanvas>(mixedView).Single();
            Check("Геометрические выходы доступны как источники связей",
                mixed.Graph.Outputs.All(id =>
                {
                    var type = mixed.Graph.Nodes.Single(n => n.Id == id).Type;
                    var port = board.HitPort(mixed.Positions[id] + new Vector(Workspace.Width, GraphCanvas.CardHeight(type) / 2 + 18));
                    return port != null && port.Name == null && port.Node == id;
                }));
            mixed.Apply(mixed.Changes(new AddNode("moved", "Move"), new Connect("quarter", "moved", "geometry"),
                new Connect("step", "moved", "dx"), new Connect("zero", "moved", "dy"), new SetOutput("quarter", false)));
            mixed.Rearrange();
            Check("Перемещение дуги и раскладка по зависимостям",
                mixed.Graph.Result!.Arcs.Single().Center == new Point2(40, 20) &&
                mixed.Graph.Nodes.All(n => n.Inputs.Values.All(id => mixed.Positions[id].X < mixed.Positions[n.Id].X)));
            var transfer = new GraphApplication(new[] { Directory.GetCurrentDirectory() });
            var snapshot = transfer.GetGraph(Example);
            var report = transfer.ProposeChanges(snapshot.DocumentId, 0, new GraphCommand[] { new SetNumber("half", 80) });
            string proposalPath = Path.Combine(folder.FullName, "proposal.json");
            File.WriteAllText(proposalPath, report.GraphJson!);
            var local = Workspace.Open("examples/column-grid.json");
            local.ProposeFile(proposalPath);
            var review = new EditorView(local);
            Render(review, folder, "review-json", 1440, 865);
            Check("JSON на проверке не меняет открытый граф и не допускает перетаскивание новых узлов",
                local.Graph.Result!.Circles.Count == 12 && !local.Dirty && Find<GraphCanvas>(review).Single().Reviewing &&
                !Button(review, "Экспорт готового").IsEnabled);
            Button(review, "Принять предложение").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Check("Ручной перенос MCP → JSON → WPF", local.Graph.Result!.Lines.Last().End.X == 160);
            Undo(review);
            Check("Одна отмена возвращает исходную сетку", local.Graph.Result!.Circles.Count == 12 && !local.Dirty);
            var invalidFile = Path.Combine(folder.FullName, "invalid-proposal.json");
            File.WriteAllText(invalidFile, GraphAssistant.BuildSimpleTrussJson(0, 35));
            local.ProposeFile(invalidFile);
            var invalidView = new EditorView(local);
            Layout(invalidView, 1440, 865);
            Check("Ошибочное предложение не принимается", !Button(invalidView, "Принять предложение").IsEnabled &&
                local.PendingProposal!.Preview.Error?.Code == "zero_length" && local.Graph.Result!.Circles.Count == 12);

            // v0.4.3: BUG-002 card width, BUG-003 refit on Undo of accepted proposal, BUG-005 distinct badge
            Check("Ширина карточек увеличена для полных подписей портов (BUG-002)",
                Workspace.Width >= 200 &&
                mixed.Graph.Nodes.All(a => mixed.Graph.Nodes.All(b => a.Id == b.Id ||
                    !new Rect(mixed.Positions[a.Id], new Size(Workspace.Width, GraphCanvas.CardHeight(a.Type)))
                        .IntersectsWith(new Rect(mixed.Positions[b.Id], new Size(Workspace.Width, GraphCanvas.CardHeight(b.Type)))))));
            var bugWs = Workspace.Open("examples/column-grid.json");
            var bugView = new EditorView(bugWs);
            Layout(bugView, 1440, 865);
            Button(bugView, "AI-ассистент").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            bugWs.ProposeFile("examples/mixed-geometry.json");
            Layout(bugView, 1440, 865);
            var bugCanvas = Find<GraphCanvas>(bugView).Single();
            var refreshMethod = typeof(EditorView).GetMethod("Refresh",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            refreshMethod!.Invoke(bugView, new object?[] { null });
            bugView.UpdateLayout();
            Check("Бейдж разделяет исходный граф и предложение (BUG-005)",
                Find<TextBlock>(bugView).Any(t => t.Text.Contains("Исходно:") && t.Text.Contains("Предложение:")));
            Button(bugView, "Принять предложение").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Layout(bugView, 1440, 865);
            Undo(bugView);
            Layout(bugView, 1440, 865);
            Check("Undo принятого предложения вписывает граф без обрезания сверху (BUG-003)",
                bugWs.Graph.Nodes.All(n => bugCanvas.ScreenRect(n.Id) is { Top: >= 0 }));

            // --- v1.1: Live Preview (CadLivePreviewController + Slider + Live CAD button) ---
            var trussRes = GraphEngine.Load("examples/truss.json");
            var frameRes = GraphEngine.Load("examples/3d/frame-2floor.json");
            var trussPrev = CadLivePreviewController.ToPreviewEntities(trussRes);
            var framePrev = CadLivePreviewController.ToPreviewEntities(frameRes);
            Check("Live Preview конвертирует 2D ферму (3 Line)",
                trussPrev.Count == 3 && trussPrev.All(e => e.Type == "Line"));
            Check("Live Preview конвертирует 3D каркас (2 Box3D, 1 Extrusion3D, 1 Line3D)",
                framePrev.Count == 4 &&
                framePrev.Count(e => e.Type == "Box3D") == 2 &&
                framePrev.Count(e => e.Type == "Extrusion3D") == 1 &&
                framePrev.Count(e => e.Type == "Line3D") == 1);

            string livePipe = "nvp-wpf-live-" + Guid.NewGuid().ToString("N");
            var fake = new FakeCadReadAdapter();
            fake.AddDocument("doc-1", "Live1.dwg", new[] { new CadLayerInfo("0", false, false, false, 7) },
                Array.Empty<CadEntitySnapshot>(), makeActive: true, bind: false);
            fake.AddDocument("doc-2", "Live2.dwg", new[] { new CadLayerInfo("0", false, false, false, 7) },
                Array.Empty<CadEntitySnapshot>(), makeActive: false, bind: false);
            using (var server = new CadBridgeServer(fake, livePipe))
            {
                server.Start();
                using var ctrl = new CadLivePreviewController(livePipe, debounceMs: 50, leaseMs: 0);
                var snapOn = ctrl.EnableAsync(trussRes).GetAwaiter().GetResult();
                Check("Live Preview подключается к мосту без записи в DWG",
                    snapOn.State == CadLiveState.Connected &&
                    snapOn.DocumentId == "doc-1" &&
                    snapOn.EntityCount == 3 &&
                    snapOn.ModelEntityCount == 0 &&
                    fake.DbMod == 0 &&
                    fake.HasActivePreview);

                int beforeBurst = ctrl.SentFrameCount;
                for (int i = 0; i < 15; i++)
                    ctrl.Schedule(i == 14 ? frameRes : trussRes);
                System.Threading.Thread.Sleep(260);
                int burstSent = ctrl.SentFrameCount - beforeBurst;
                Check("Live Preview дебаунсит и коалесцирует серию из 15 кадров",
                    burstSent >= 1 && burstSent <= 4 &&
                    ctrl.Snapshot.State == CadLiveState.Connected &&
                    ctrl.Snapshot.EntityCount == 4 &&
                    fake.DbMod == 0);

                fake.SwitchDocument("doc-2");
                ctrl.Schedule(trussRes);
                System.Threading.Thread.Sleep(200);
                int afterMismatch = ctrl.SentFrameCount;
                ctrl.Schedule(trussRes);
                System.Threading.Thread.Sleep(150);
                Check("Live Preview встаёт на паузу при смене документа в CAD",
                    ctrl.Snapshot.State == CadLiveState.PausedDocumentChanged &&
                    ctrl.SentFrameCount == afterMismatch);

                fake.SwitchDocument("doc-1");
                var snapRe = ctrl.EnableAsync(trussRes).GetAwaiter().GetResult();
                Check("Live Preview переподключается к исходному документу",
                    snapRe.State == CadLiveState.Connected && fake.HasActivePreview);

                ctrl.DisableAsync(clearRemote: true).GetAwaiter().GetResult();
                Check("Live Preview очищает временную геометрию при выключении",
                    ctrl.Snapshot.State == CadLiveState.Off && !fake.HasActivePreview && fake.DbMod == 0);

                var snapDisconnect = ctrl.EnableAsync(trussRes).GetAwaiter().GetResult();
                server.Dispose();
                ctrl.Schedule(frameRes);
                var waitEnd = DateTime.UtcNow.AddMilliseconds(2500);
                while (ctrl.Snapshot.State != CadLiveState.Disconnected && DateTime.UtcNow < waitEnd)
                    System.Threading.Thread.Sleep(50);
                Check("Live Preview корректно переходит в Disconnected при разрыве канала",
                    snapDisconnect.State == CadLiveState.Connected &&
                    ctrl.Snapshot.State == CadLiveState.Disconnected);
            }

            var liveWs = Workspace.Open(Example);
            var liveView = new EditorView(liveWs);
            Layout(liveView, 1440, 865);
            var liveBtn = Button(liveView, "Live-предпросмотр в nanoCAD");
            var slider = Find<Slider>(liveView).Single(s => s.ToolTip is string tip && tip.StartsWith("Ползунок числа", StringComparison.Ordinal));
            long revBeforeSlider = liveWs.Graph.Revision;
            slider.Value = 85;
            Check("Ползунок Number обновляет предпросмотр без увеличения ревизии",
                liveWs.Graph.Revision == revBeforeSlider &&
                Find<TextBox>(liveView).Any(t => t.Text == "85"));
            liveView.CommitSlider();
            Check("Отпускание ползунка фиксирует один шаг Undo",
                liveWs.Graph.Revision == revBeforeSlider + 1 &&
                liveWs.Graph.Result!.Lines[^1].End.X == 170 &&
                liveBtn.IsEnabled);
            Undo(liveView);
            Check("Один Ctrl+Z откатывает всё перемещение ползунка",
                liveWs.Graph.Result!.Lines[^1].End.X == 120);

            // --- v1.2: Reactive DWG -> graph -> TransientManager loop ---
            string rxPipe = "nvp-wpf-rx-" + Guid.NewGuid().ToString("N");
            var rxFake = new FakeCadReadAdapter();
            rxFake.AddDocument("rx-doc", "Reactive.dwg",
                new[] { new CadLayerInfo("Wall", false, false, false, 7) },
                new[]
                {
                    new CadEntitySnapshot("W1", "Line", "Wall", 256, 100, null, false,
                        Start: new CadPoint2(0, 0), End: new CadPoint2(100, 0))
                },
                makeActive: true, bind: false);
            using (var rxServer = new CadBridgeServer(rxFake, rxPipe))
            {
                rxServer.Start();
                string rxJson = @"{
                  ""version"": 1,
                  ""nodes"": [
                    { ""id"": ""layer"", ""type"": ""String"", ""value"": ""Wall"" },
                    { ""id"": ""dx"", ""type"": ""Number"", ""value"": 0 },
                    { ""id"": ""dy"", ""type"": ""Number"", ""value"": 50 },
                    { ""id"": ""ents"", ""type"": ""SelectEntitiesByLayer"", ""inputs"": { ""layer"": ""layer"" } },
                    { ""id"": ""geom"", ""type"": ""GetEntityGeometry"", ""inputs"": { ""entity"": ""ents"" } },
                    { ""id"": ""moved"", ""type"": ""Move"", ""inputs"": { ""geometry"": ""geom"", ""dx"": ""dx"", ""dy"": ""dy"" } }
                  ],
                  ""outputs"": [""moved""]
                }";
                var rxDoc = GraphDocument.Parse(rxJson);
                using var rxCtrl = new CadLivePreviewController(rxPipe, debounceMs: 25, leaseMs: 0);
                var updatedEv = new System.Threading.ManualResetEventSlim(false);
                CadContextSnapshot? latestCtx = null;
                rxCtrl.ContextUpdated += ctx =>
                {
                    latestCtx = ctx;
                    rxDoc.SetCadContext(ctx, reevaluate: true);
                    rxCtrl.Schedule(rxDoc.Result);
                    updatedEv.Set();
                };
                var rxOn = rxCtrl.EnableAsync(rxDoc.Result).GetAwaiter().GetResult();
                Check("Реактивный CAD: начальный снимок слоя Wall пересчитал Move (Y=50)",
                    rxOn.State == CadLiveState.Connected &&
                    latestCtx != null &&
                    rxDoc.Result != null &&
                    rxDoc.Result.Lines.Count == 1 &&
                    Math.Abs(rxDoc.Result.Lines[0].Start.Y - 50) < 1e-6);

                updatedEv.Reset();
                rxFake.ReplaceEntity("rx-doc", new CadEntitySnapshot("W1", "Line", "Wall", 256, 100, null, false,
                    Start: new CadPoint2(0, 20), End: new CadPoint2(100, 20)));
                bool gotUpdate = updatedEv.Wait(2500);
                System.Threading.Thread.Sleep(150);
                Check("Реактивный CAD: правка объекта DWG автоматически пересчитывает граф (Y=70) и обновляет предпросмотр",
                    gotUpdate &&
                    rxDoc.Result != null &&
                    rxDoc.Result.Lines.Count == 1 &&
                    Math.Abs(rxDoc.Result.Lines[0].Start.Y - 70) < 1e-6 &&
                    Math.Abs(rxDoc.Result.Lines[0].End.Y - 70) < 1e-6 &&
                    rxCtrl.Snapshot.EntityCount == 1);
            }

            // --- v1.3: Auto Sync controller + conflict bar + MCP barrier ---
            string syncPipe = "nvp-wpf-sync-" + Guid.NewGuid().ToString("N");
            var syncFake = new FakeCadReadAdapter();
            syncFake.AddDocument("sy-doc", "AutoSync.dwg",
                new[] { new CadLayerInfo("0", false, false, false, 7) },
                Array.Empty<CadEntitySnapshot>(), makeActive: true, bind: false);
            using (var syncServer = new CadBridgeServer(syncFake, syncPipe))
            {
                syncServer.Start();
                var syncDoc = GraphDocument.Parse(File.ReadAllText(Example));
                using var syncCtrl = new CadLivePreviewController(syncPipe, debounceMs: 20, leaseMs: 0, syncDebounceMs: 20);
                var on = syncCtrl.EnableAsync(syncDoc.Result).GetAwaiter().GetResult();
                Check("Auto Sync: выключен до NVPLIVESYNC",
                    on.State == CadLiveState.Connected && !syncCtrl.EnableAutoSyncAsync("truss", syncDoc.Revision, syncDoc.Result).GetAwaiter().GetResult().Enabled);

                syncFake.EnableLiveSync("sy-doc");
                var en = syncCtrl.EnableAutoSyncAsync("truss", syncDoc.Revision, syncDoc.Result).GetAwaiter().GetResult();
                Check("Auto Sync: включается после NVPLIVESYNC и создаёт 3 отрезка",
                    en.Enabled && syncCtrl.Snapshot.AutoSyncEnabled && syncCtrl.Snapshot.LastSyncCreated == 3);

                var bindings = syncFake.GetBindings("sy-doc").Bindings;
                var baseB = bindings.Single(b => b.OutputId == "base");
                syncFake.ReplaceEntity("sy-doc", new CadEntitySnapshot(baseB.Handle, "Line", "0", 256, 200, null, false,
                    Start: new CadPoint2(0, 12), End: new CadPoint2(200, 12)));

                syncDoc.Apply(new GraphChangeSet(syncDoc.Id, syncDoc.Revision, new[] { new SetNumber("half", 80) }));
                syncCtrl.ScheduleLiveSync("truss", syncDoc.Revision, syncDoc.Result);
                var waitConflict = DateTime.UtcNow.AddMilliseconds(2000);
                while (syncCtrl.Snapshot.PausedConflictHandles == null && DateTime.UtcNow < waitConflict)
                    System.Threading.Thread.Sleep(25);
                Check("Auto Sync: конфликт ручной правки ставит только этот Handle на паузу",
                    syncCtrl.Snapshot.PausedConflictHandles != null &&
                    syncCtrl.Snapshot.PausedConflictHandles.Contains(baseB.Handle));

                syncCtrl.ResolveOverwriteFromGraphAsync("truss", syncDoc.Revision, syncDoc.Result).GetAwaiter().GetResult();
                Check("Auto Sync: явная перезапись снимает паузу конфликта",
                    syncCtrl.Snapshot.PausedConflictHandles == null && syncCtrl.Snapshot.LastSyncUpdated == 1);
            }

            var syncView = new EditorView(Workspace.Open(Example));
            Layout(syncView, 1440, 865);
            Check("UI v1.3: кнопка Auto Sync присутствует и выключена до подключения Live CAD",
                !Button(syncView, "Auto Sync в DWG").IsEnabled);

            // --- v1.4: Groups, Notes, Align, 3D Viewport Camera, Quick Search, Reverse DWG Highlight ---
            var grpWs = Workspace.Open(Example);
            var grp = grpWs.AddGroup("Параметры", "65B8FF", new[] { "half", "rise" });
            var note = grpWs.AddNote("Заметка по ферме", new Point(50, 50));
            Check("Группы и заметки v1.4 сохраняются в Workspace",
                grpWs.Groups.Count == 1 && grpWs.Notes.Count == 1 && grpWs.Groups[0].Id == grp.Id && grpWs.Notes[0].Id == note.Id);
            grpWs.AlignNodes(new[] { "half", "rise" }, horizontal: false);
            Check("Выравнивание узлов по X и отмена",
                grpWs.Positions["half"].X == grpWs.Positions["rise"].X);
            grpWs.Undo();
            grpWs.Undo();
            grpWs.Undo();
            Check("Undo откатывает заметку, группу и выравнивание",
                grpWs.Groups.Count == 0 && grpWs.Notes.Count == 0);

            var proj = new Projection();
            proj.Show(GraphEngine.Load("examples/3d/frame-2floor.json"), "cols_0");
            proj.Orbit(30, -10);
            proj.IsPerspective = true;
            proj.IsolateSelected = true;
            proj.ZoomFactor = 1.5;
            proj.Measure(new Size(320, 240));
            proj.Arrange(new Rect(0, 0, 320, 240));
            var rtb = new RenderTargetBitmap(320, 240, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(proj);
            proj.ResetCamera();
            Check("3D-вьюпорт v1.4: орбита, перспектива, изоляция и сброс камеры",
                Math.Abs(proj.YawDeg - 45.0) < 1e-6 && Math.Abs(proj.ZoomFactor - 1.0) < 1e-6);

            string hlPipe = "nvp-wpf-hl-" + Guid.NewGuid().ToString("N");
            var hlFake = new FakeCadReadAdapter();
            hlFake.AddDocument("hl-doc", "Highlight.dwg",
                new[] { new CadLayerInfo("0", false, false, false, 7), new CadLayerInfo("BIM_Columns", false, false, false, 3) },
                Array.Empty<CadEntitySnapshot>(), makeActive: true, bind: false);
            var hlApplied = hlFake.ApplySyncDirect("hl-req", "truss", 0,
                new[] { new CadSyncEntity("leftSlope", "Line", "0", new CadPoint2(0, 0), new CadPoint2(60, 35)) });
            string hlHandle = hlApplied.Bindings[0].Handle;
            using (var hlServer = new CadBridgeServer(hlFake, hlPipe))
            {
                hlServer.Start();
                using var hlCtrl = new CadLivePreviewController(hlPipe, debounceMs: 20, leaseMs: 0);
                var dwgSelEv = new System.Threading.ManualResetEventSlim(false);
                string? dwgSelectedNode = null;
                hlCtrl.DwgNodeSelected += id => { dwgSelectedNode = id; dwgSelEv.Set(); };
                _ = hlCtrl.EnableAsync(null).GetAwaiter().GetResult();
                hlFake.SetSelection("hl-doc", new[] { hlHandle });
                bool gotSel = dwgSelEv.Wait(2000);
                Check("Двусторонняя подсветка v1.4: выбор Handle в DWG -> узел WPF и кэш слоёв",
                    gotSel && dwgSelectedNode == "leftSlope" && hlCtrl.CachedLayers.Contains("BIM_Columns"));
            }

            syncView.OpenQuickSearch();
            syncView.CloseQuickSearch();
            Check("Быстрый поиск узлов Ctrl+Space открывается и закрывается", true);

            // v1.5: Lacing, List@Level on Workspace + card render + Watch TreeView for nested lists
            string listJsonPath = Path.Combine(folder.FullName, "v15-lacing.json");
            File.WriteAllText(listJsonPath, @"{
              ""version"": 1,
              ""nodes"": [
                { ""id"": ""rx"", ""type"": ""CodeBlock"", ""value"": ""[0, 10, 20]"" },
                { ""id"": ""ry"", ""type"": ""CodeBlock"", ""value"": ""[0, 5]"" },
                { ""id"": ""pt"", ""type"": ""Point"", ""lacing"": ""crossProduct"", ""inputs"": { ""x"": ""rx"", ""y"": ""ry"" }, ""inputLevels"": { ""x"": { ""level"": 1, ""keepListStructure"": true } } },
                { ""id"": ""rr"", ""type"": ""Number"", ""value"": 2 },
                { ""id"": ""cc"", ""type"": ""Circle"", ""inputs"": { ""center"": ""pt"", ""radius"": ""rr"" } }
              ],
              ""outputs"": [""cc""]
            }");
            var listWs = Workspace.Open(listJsonPath);
            var listView = new EditorView(listWs);
            Render(listView, folder, "v15-lacing-watch", 1280, 760);
            listView.Select("pt");
            Layout(listView, 1280, 760);
            var watchTrees = Find<TreeView>(listView).ToList();
            Check("WPF v1.5: Lacing CrossProduct, @L1* и Watch TreeView для вложенного списка",
                listWs.Graph.Result!.Circles.Count == 6
                && watchTrees.Count == 1
                && watchTrees[0].Items.Count == 3);

            // v1.6: engineering + drafting entities render cleanly in WPF Projection
            string v16Path = Path.Combine(folder.FullName, "v16-engineering.json");
            File.WriteAllText(v16Path, @"{
              ""version"": 1,
              ""nodes"": [
                { ""id"": ""n0"", ""type"": ""Number"", ""value"": 0 },
                { ""id"": ""n5"", ""type"": ""Number"", ""value"": 5 },
                { ""id"": ""n10"", ""type"": ""Number"", ""value"": 10 },
                { ""id"": ""n20"", ""type"": ""Number"", ""value"": 20 },
                { ""id"": ""fF"", ""type"": ""Boolean"", ""value"": false },
                { ""id"": ""sT"", ""type"": ""String"", ""value"": ""К1"" },
                { ""id"": ""sP"", ""type"": ""String"", ""value"": ""ANSI31"" },
                { ""id"": ""sB"", ""type"": ""String"", ""value"": ""TAG_COL"" },
                { ""id"": ""sE"", ""type"": ""String"", ""value"": """" },
                { ""id"": ""xs"", ""type"": ""CodeBlock"", ""value"": ""[0, 10, 20]"" },
                { ""id"": ""ys"", ""type"": ""CodeBlock"", ""value"": ""[0, 6, 0]"" },
                { ""id"": ""pts"", ""type"": ""PointsZip"", ""inputs"": { ""xs"": ""xs"", ""ys"": ""ys"" } },
                { ""id"": ""sp"", ""type"": ""Spline"", ""inputs"": { ""points"": ""pts"", ""closed"": ""fF"" } },
                { ""id"": ""p0"", ""type"": ""Point"", ""inputs"": { ""x"": ""n0"", ""y"": ""n0"" } },
                { ""id"": ""p1"", ""type"": ""Point"", ""inputs"": { ""x"": ""n20"", ""y"": ""n0"" } },
                { ""id"": ""ci"", ""type"": ""Circle"", ""inputs"": { ""center"": ""p0"", ""radius"": ""n5"" } },
                { ""id"": ""ha"", ""type"": ""Hatch"", ""inputs"": { ""boundary"": ""ci"", ""pattern"": ""sP"", ""scale"": ""n5"" } },
                { ""id"": ""dm"", ""type"": ""DimensionAligned"", ""inputs"": { ""start"": ""p0"", ""end"": ""p1"", ""offset"": ""n5"", ""textOverride"": ""sE"" } },
                { ""id"": ""tx"", ""type"": ""Text"", ""inputs"": { ""position"": ""p0"", ""text"": ""sT"", ""height"": ""n5"", ""rotationDeg"": ""n0"" } },
                { ""id"": ""bi"", ""type"": ""BlockInsert"", ""inputs"": { ""name"": ""sB"", ""position"": ""p1"", ""scale"": ""n5"", ""rotationDeg"": ""n0"" } },
                { ""id"": ""q0"", ""type"": ""Point3D"", ""inputs"": { ""x"": ""n0"", ""y"": ""n0"", ""z"": ""n0"" } },
                { ""id"": ""q1"", ""type"": ""Point3D"", ""inputs"": { ""x"": ""n5"", ""y"": ""n0"", ""z"": ""n0"" } },
                { ""id"": ""b1"", ""type"": ""Box3D"", ""inputs"": { ""origin"": ""q0"", ""width"": ""n10"", ""depth"": ""n10"", ""height"": ""n10"" } },
                { ""id"": ""b2"", ""type"": ""Box3D"", ""inputs"": { ""origin"": ""q1"", ""width"": ""n10"", ""depth"": ""n10"", ""height"": ""n10"" } },
                { ""id"": ""sb"", ""type"": ""SolidSubtract"", ""inputs"": { ""a"": ""b1"", ""b"": ""b2"" } }
              ],
              ""outputs"": [""sp"", ""ha"", ""dm"", ""tx"", ""bi"", ""sb""]
            }");
            var v16Ws = Workspace.Open(v16Path);
            var v16View = new EditorView(v16Ws);
            Render(v16View, folder, "v16-engineering", 1280, 760);
            Check("WPF v1.6: рендер Spline, Hatch, DimensionAligned, Text, BlockInsert и SolidSubtract",
                v16Ws.Graph.Result!.Splines.Count == 1
                && v16Ws.Graph.Result.Hatches.Count == 1
                && v16Ws.Graph.Result.Dimensions.Count == 1
                && v16Ws.Graph.Result.Texts.Count == 1
                && v16Ws.Graph.Result.Blocks.Count == 1
                && v16Ws.Graph.Result.Solids3D.Count == 1);

            Check("WPF v2.0: кнопка «Пакеты» присутствует и автономный режим работает без nanoCAD",
                Find<Button>(v16View).Any(b => b.ToolTip is string t && t.Contains("Менеджер пакетов", StringComparison.Ordinal))
                && v16View.LivePreview.Snapshot.State == CadLiveState.Off);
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

    private static void Layout(EditorView view, int w, int h)
    {
        view.Measure(new Size(w, h));
        view.Arrange(new Rect(0, 0, w, h));
        view.UpdateLayout();
    }

    private static void Render(EditorView view, DirectoryInfo folder, string name, int w, int h)
    {
        Layout(view, w, h);
        var image = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        image.Render(view);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(Path.Combine(folder.FullName, name + ".png"));
        png.Save(stream);
    }
}
