using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Graph.Core;
using Graph.Editing;
using Microsoft.Win32;
using static Graph.Editor.Wpf.Ui;

namespace Graph.Editor.Wpf;

internal sealed partial class EditorView
{
    private EditorNode? Current => Document.Nodes.FirstOrDefault(n => n.Id == selected);
    private Window Host => Window.GetWindow(this);
    private bool changing;

    private void LoadDocument(Workspace next)
    {
        StopSessionServer();
        cadLive.DisableAndClearSync();
        workspace.ExternalProposalReceived -= OnExternalProposal;
        workspace.ExternalStateChanged -= OnExternalStateChanged;
        workspace = next;
        workspace.ExternalProposalReceived += OnExternalProposal;
        workspace.ExternalStateChanged += OnExternalStateChanged;
        Select(Document.Nodes.FirstOrDefault(n => n.Type == "Number" && n.Value != 0)?.Id
            ?? Document.Nodes.FirstOrDefault()?.Id);
        canvas.Fit();
    }

    private void OnExternalProposal()
    {
        Refresh();
        canvas.Fit();
    }

    private void OnExternalStateChanged() => Refresh();

    private void ToggleSession()
    {
        if (workspace.SessionAccessGranted)
        {
            StopSessionServer();
            Message("Доступ MCP к графу отозван", false);
        }
        else
        {
            string pipeName = Environment.GetEnvironmentVariable("NVP_SESSION_PIPE")
                ?? GraphSessionConstants.DefaultPipeName;
            workspace.GrantSessionAccess();
            sessionServer = new GraphSessionServer(workspace, pipeName, (action, _) =>
            {
                var tcs = new System.Threading.Tasks.TaskCompletionSource<object?>(
                    System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try { tcs.SetResult(action()); }
                    catch (Exception ex) { tcs.SetException(ex); }
                }));
                return tcs.Task;
            });
            sessionServer.Start();
            Message($"Общая сессия MCP открыта · канал {pipeName}", false);
        }
        Refresh();
    }

    internal void StopSessionServer()
    {
        workspace.RevokeSessionAccess();
        sessionServer?.Dispose();
        sessionServer = null;
        if (sessionButton != null)
        {
            sessionButton.Opacity = 0.65;
            sessionButton.ToolTip = "Общая сессия MCP: доступ закрыт";
            System.Windows.Automation.AutomationProperties.SetName(sessionButton, (string)sessionButton.ToolTip);
        }
    }

    internal void StartLiveCadOnLaunch()
    {
        if (cadLive.Snapshot.State is CadLiveState.Off or CadLiveState.Disconnected)
            _ = ToggleLiveCadOnAsync(Document.Result);
    }

    internal void OpenPackageManager()
    {
        string storeDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NanoCadVisualProgramming", "packages");
        var repo = new PackageRepository(storeDir);

        var list = new ListBox
        {
            Background = Board,
            Foreground = Text,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 8, 0, 8),
            MinHeight = 160
        };
        var msg = Label("", 12, Muted);
        void Reload()
        {
            list.Items.Clear();
            foreach (var p in repo.ListInstalled())
            {
                list.Items.Add(new ListBoxItem
                {
                    Content = $"{p.Id}  {p.Version}  ·  {(p.Enabled ? "включён" : "отключён")}  ·  {p.Name}",
                    Tag = p,
                    Foreground = p.Enabled ? Text : Muted
                });
            }
            if (list.Items.Count == 0) msg.Text = "Установленные пакеты отсутствуют.";
        }
        Reload();

        var installBtn = Tool("plus", "Установить пакет из каталога с nvp-package.json", () =>
        {
            var dlg = new OpenFileDialog { Filter = "Манифест пакета (nvp-package.json)|nvp-package.json" };
            if (dlg.ShowDialog(Host) != true) return;
            try
            {
                var rec = repo.Install(Path.GetDirectoryName(dlg.FileName)!, trustedSource: true);
                _ = repo.LoadEnabledModules();
                RebuildLibraryList();
                Reload();
                msg.Text = $"Установлен {rec.Id} {rec.Version}";
            }
            catch (Exception ex) { msg.Text = ex.Message; }
        }, "Установить", Green);

        var toggleBtn = Tool("auto", "Включить или отключить выбранный пакет", () =>
        {
            if (list.SelectedItem is not ListBoxItem { Tag: InstalledPackageRecord rec }) return;
            repo.SetEnabled(rec.Id, !rec.Enabled);
            Reload();
            msg.Text = $"{rec.Id}: {(rec.Enabled ? "отключён" : "включён")} (перезапустите редактор для выгрузки).";
        }, "Вкл/Выкл", Gold);

        var verifyBtn = Tool("check", "Проверить SHA-256 целостность выбранного пакета", () =>
        {
            if (list.SelectedItem is not ListBoxItem { Tag: InstalledPackageRecord rec }) return;
            try
            {
                repo.VerifyIntegrity(rec.Id);
                msg.Text = $"SHA-256 OK: {rec.Id} {rec.Version}";
            }
            catch (Exception ex) { msg.Text = ex.Message; }
        }, "Проверить", Blue);

        var uninstallBtn = Tool("trash", "Удалить выбранный пакет", () =>
        {
            if (list.SelectedItem is not ListBoxItem { Tag: InstalledPackageRecord rec }) return;
            try
            {
                repo.Uninstall(rec.Id);
                Reload();
                msg.Text = $"Удалён пакет {rec.Id}";
            }
            catch (Exception ex) { msg.Text = ex.Message; }
        }, "Удалить", Red);

        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(Label("Менеджер пакетов расширений NVP", 15, Text, true));
        panel.Children.Add(Label($"Хранилище: {storeDir}", 11, Muted));
        panel.Children.Add(list);
        panel.Children.Add(Row(installBtn, toggleBtn, verifyBtn, uninstallBtn));
        msg.Margin = new Thickness(0, 8, 0, 0);
        panel.Children.Add(msg);

        var win = new Window
        {
            Title = "Пакеты расширений NVP",
            Content = panel,
            Background = Ui.Panel,
            Owner = Host,
            Width = 540,
            Height = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        win.ShowDialog();
    }

    private void ToggleLiveCad()
    {
        var activePreview = workspace.PendingProposal != null && !workspace.IsProposalStale
            ? workspace.PendingProposal.Preview
            : null;
        var currentResult = activePreview == null ? Document.Result : activePreview.Result;
        if (cadLive.Snapshot.State == CadLiveState.Connected || cadLive.Snapshot.State == CadLiveState.Connecting)
        {
            _ = ToggleLiveCadOffAsync();
        }
        else
        {
            _ = ToggleLiveCadOnAsync(currentResult);
        }
    }

    private async System.Threading.Tasks.Task ToggleLiveCadOnAsync(GraphResult? initialResult)
    {
        var snap = await cadLive.EnableAsync(initialResult).ConfigureAwait(false);
        if (!Dispatcher.HasShutdownStarted)
        {
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (snap.State == CadLiveState.Connected)
                    Message($"Live CAD включён · {snap.DocumentName} ({snap.EntityCount} об., {snap.LastLatencyMs:0.#} мс)", false);
                else if (snap.ErrorMessage != null)
                    Message(snap.ErrorMessage, true);
            }));
        }
    }

    private async System.Threading.Tasks.Task ToggleLiveCadOffAsync()
    {
        await cadLive.DisableAsync(clearRemote: true).ConfigureAwait(false);
        if (!Dispatcher.HasShutdownStarted)
            _ = Dispatcher.BeginInvoke(new Action(() => Message("Live-предпросмотр в nanoCAD выключен", false)));
    }

    private void OnCadLiveStateChanged(CadLiveSnapshot snap)
    {
        if (Dispatcher.HasShutdownStarted) return;
        if (Dispatcher.CheckAccess()) ApplyCadLiveUi(snap);
        else _ = Dispatcher.BeginInvoke(new Action(() => ApplyCadLiveUi(snap)));
    }

    private void OnCadContextUpdated(CadContextSnapshot ctx)
    {
        if (Dispatcher.HasShutdownStarted) return;
        void Apply()
        {
            Document.SetCadContext(ctx, Document.Mode == ExecutionMode.Auto);
            Refresh();
        }
        if (Dispatcher.CheckAccess()) Apply();
        else _ = Dispatcher.BeginInvoke(new Action(Apply));
    }

    private void OnDwgNodeSelected(string nodeId)
    {
        if (Dispatcher.HasShutdownStarted) return;
        void Apply()
        {
            var ids = new HashSet<string>(Document.Nodes.Select(n => n.Id), StringComparer.Ordinal);
            if (PreviewVisibility.Owner(nodeId,ids) is string owner)
                Select(owner, reveal: true);
        }
        if (Dispatcher.CheckAccess()) Apply();
        else _ = Dispatcher.BeginInvoke(new Action(Apply));
    }

    internal void OpenQuickSearch()
    {
        quickSearchOverlay.Visibility = Visibility.Visible;
        quickSearchBox.Text = "";
        UpdateQuickSearchResults();
        quickSearchBox.Focus();
    }

    internal void CloseQuickSearch()
    {
        quickSearchOverlay.Visibility = Visibility.Collapsed;
        canvas.Focus();
    }

    private void UpdateQuickSearchResults()
    {
        if (quickSearchList == null || quickSearchBox == null) return;
        var items = NodeCatalog.Search(quickSearchBox.Text).Take(16).ToList();
        quickSearchList.Items.Clear();
        foreach (var d in items)
        {
            var item = new ListBoxItem
            {
                Content = $"{d.DisplayName}  ({d.Type})  ·  {d.Category}",
                Tag = d.Type,
                Foreground = Text,
                Padding = new Thickness(6, 4, 6, 4)
            };
            quickSearchList.Items.Add(item);
        }
        if (quickSearchList.Items.Count > 0) quickSearchList.SelectedIndex = 0;
    }

    private void QuickSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { CloseQuickSearch(); e.Handled = true; }
        else if (e.Key == Key.Enter) { CommitQuickSearch(); e.Handled = true; }
        else if (e.Key == Key.Down && quickSearchList.Items.Count > 0)
        {
            quickSearchList.SelectedIndex = Math.Min(quickSearchList.Items.Count - 1, quickSearchList.SelectedIndex + 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && quickSearchList.Items.Count > 0)
        {
            quickSearchList.SelectedIndex = Math.Max(0, quickSearchList.SelectedIndex - 1);
            e.Handled = true;
        }
    }

    private void CommitQuickSearch()
    {
        if (quickSearchList.SelectedItem is ListBoxItem { Tag: string type })
        {
            CloseQuickSearch();
            Add(type);
        }
    }

    private void AddGroupFromSelection()
    {
        var ids = canvas.SelectedNodes.Count > 0
            ? canvas.SelectedNodes.ToArray()
            : selected != null ? new[] { selected } : Array.Empty<string>();
        if (ids.Length == 0)
        {
            Message("Выберите один или несколько узлов (Ctrl+клик) для создания группы.", true);
            return;
        }
        workspace.AddGroup($"Группа {workspace.Groups.Count + 1}", "65B8FF", ids);
        Refresh();
        Message($"Создана группа ({ids.Length} узлов)", false);
    }

    private void AddNoteOnCanvas()
    {
        var pos = canvas.FreePosition("String");
        workspace.AddNote($"Заметка {workspace.Notes.Count + 1}", pos);
        Refresh();
        Message("Добавлена заметка на канву", false);
    }

    private void AlignSelection()
    {
        if (canvas.SelectedNodes.Count < 2)
        {
            Message("Выберите 2+ узлов (Ctrl+клик) для выравнивания.", true);
            return;
        }
        workspace.AlignNodes(canvas.SelectedNodes, horizontal: false);
        Refresh();
        Message($"Выровнено {canvas.SelectedNodes.Count} узлов по левому краю", false);
    }

    private string CurrentGraphKey() =>
        string.IsNullOrWhiteSpace(workspace.Source)
            ? "graph"
            : Path.GetFileNameWithoutExtension(workspace.Source);

    private void ToggleAutoSync()
    {
        if (cadLive.Snapshot.AutoSyncEnabled)
        {
            cadLive.DisableAutoSync();
            Message("Auto Sync в DWG выключен (Live Preview остаётся активным)", false);
        }
        else
        {
            _ = EnableAutoSyncUiAsync();
        }
    }

    private async System.Threading.Tasks.Task EnableAutoSyncUiAsync()
    {
        var (ok, msg) = await cadLive.EnableAutoSyncAsync(CurrentGraphKey(), Document.Revision, Document.Result).ConfigureAwait(false);
        if (!Dispatcher.HasShutdownStarted)
        {
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ok) Message("Auto Sync включён для человека (HumanLocal). Агенты MCP требуют NVPAPPLY.", false);
                else if (msg != null) Message(msg, true);
            }));
        }
    }

    private async System.Threading.Tasks.Task OverwriteConflictsFromGraphAsync()
    {
        await cadLive.ResolveOverwriteFromGraphAsync(CurrentGraphKey(), Document.Revision, Document.Result).ConfigureAwait(false);
    }

    private void ApplyCadLiveUi(CadLiveSnapshot snap)
    {
        if (liveCadButton == null) return;
        if (autoSyncButton != null)
        {
            autoSyncButton.IsEnabled = snap.State == CadLiveState.Connected;
            autoSyncButton.Opacity = snap.AutoSyncEnabled ? 1.0 : 0.55;
            autoSyncButton.ToolTip = snap.AutoSyncEnabled
                ? "Auto Sync в DWG: включён (только HumanLocal)"
                : "Auto Sync в DWG (только HumanLocal, требует NVPLIVESYNC в nanoCAD): выключен";
            System.Windows.Automation.AutomationProperties.SetName(autoSyncButton, (string)autoSyncButton.ToolTip);
        }
        if (conflictBar != null)
        {
            if (snap.PausedConflictHandles is { Count: > 0 } handles)
            {
                conflictText.Text = $"Конфликт ручной правки DWG (на паузе): Handle {string.Join(", ", handles)}";
                conflictBar.Visibility = Visibility.Visible;
            }
            else
            {
                conflictBar.Visibility = Visibility.Collapsed;
            }
        }
        switch (snap.State)
        {
            case CadLiveState.Connected:
                liveCadButton.Opacity = 1.0;
                liveCadButton.ToolTip = snap.ErrorMessage ?? $"Live-предпросмотр в nanoCAD: {snap.DocumentName} ({snap.EntityCount} об., {snap.LastLatencyMs:0.#} мс)";
                string syncTag = snap.AutoSyncEnabled ? " · AutoSync" : "";
                cadLiveBadge.Text = $"CAD Live: {snap.DocumentName} · {snap.EntityCount} об. · {snap.LastLatencyMs:0.#} мс{syncTag}";
                if (!string.IsNullOrWhiteSpace(snap.ErrorMessage)) cadLiveBadge.Text += " · проверка";
                cadLiveBadge.Foreground = string.IsNullOrWhiteSpace(snap.ErrorMessage) ? Green : Gold;
                cadLiveBadge.ToolTip = snap.ErrorMessage;
                cadLiveBadge.Visibility = Visibility.Visible;
                break;
            case CadLiveState.Connecting:
                liveCadButton.Opacity = 0.8;
                liveCadButton.ToolTip = "Live-предпросмотр в nanoCAD: подключение...";
                cadLiveBadge.Text = "CAD: подключение...";
                cadLiveBadge.Foreground = Blue;
                cadLiveBadge.Visibility = Visibility.Visible;
                break;
            case CadLiveState.PausedDocumentChanged:
                liveCadButton.Opacity = 0.75;
                liveCadButton.ToolTip = snap.ErrorMessage ?? "Документ в nanoCAD сменился (пауза)";
                cadLiveBadge.Text = "CAD: документ сменился (пауза)";
                cadLiveBadge.Foreground = Gold;
                cadLiveBadge.Visibility = Visibility.Visible;
                break;
            case CadLiveState.Disconnected:
                liveCadButton.Opacity = 0.6;
                liveCadButton.ToolTip = snap.ErrorMessage ?? "Мост nanoCAD недоступен";
                cadLiveBadge.Text = string.IsNullOrWhiteSpace(snap.ErrorMessage) ? "CAD: мост недоступен" : "CAD: " + snap.ErrorMessage;
                cadLiveBadge.ToolTip = snap.ErrorMessage;
                cadLiveBadge.Foreground = Red;
                cadLiveBadge.Visibility = Visibility.Visible;
                break;
            default:
                liveCadButton.Opacity = 0.6;
                liveCadButton.ToolTip = "Live-предпросмотр в nanoCAD: выключен";
                cadLiveBadge.Text = "";
                cadLiveBadge.Visibility = Visibility.Collapsed;
                break;
        }
        System.Windows.Automation.AutomationProperties.SetName(liveCadButton, (string)liveCadButton.ToolTip);
    }

    private void Refresh(GraphPreview? preview = null)
    {
        var activePreview = preview ?? (workspace.PendingProposal != null && !workspace.IsProposalStale
            ? workspace.PendingProposal.Preview
            : null);
        var result = activePreview == null ? Document.Result : activePreview.Result;
        var diags = activePreview == null ? Document.Diagnostics : activePreview.Diagnostics;
        canvas.Update(workspace, selected, activePreview);
        projection.Show(PreviewVisibility.Visible(result, workspace.HiddenPreviewNodes), selected);
        if (showShaded) shaded.Show(result, selected, workspace.HiddenPreviewNodes);
        cadLive.Schedule(result);
        if (preview == null && Document.Result != null && workspace.PendingProposal == null)
            cadLive.ScheduleLiveSync(CurrentGraphKey(), Document.Revision, Document.Result);
        fileName.Text = workspace.Title;
        undo.IsEnabled = workspace.CanUndo || activePreview != null;
        redo.IsEnabled = workspace.CanRedo && activePreview == null;
        export.IsEnabled = result != null && workspace.PendingProposal == null;
        autoButton.Opacity = Document.Mode == ExecutionMode.Auto ? 1.0 : 0.55;
        autoButton.ToolTip = Document.Mode == ExecutionMode.Auto
            ? "Автопересчёт: включён"
            : "Автопересчёт: вручную";
        System.Windows.Automation.AutomationProperties.SetName(autoButton, (string)autoButton.ToolTip);
        bool shared = workspace.SessionAccessGranted && sessionServer?.IsRunning == true;
        sessionButton.Opacity = shared ? 1.0 : 0.6;
        sessionButton.ToolTip = shared
            ? "Общая сессия MCP: открыт для текущего графа"
            : "Общая сессия MCP: доступ закрыт";
        System.Windows.Automation.AutomationProperties.SetName(sessionButton, (string)sessionButton.ToolTip);
        stopButton.IsEnabled = isRunning;
        runButton.IsEnabled = !isRunning;
        var shown = activePreview?.Nodes ?? Document.Nodes;
        bool previewingProposal = workspace.PendingProposal != null && !workspace.IsProposalStale
            && activePreview == workspace.PendingProposal.Preview;
        if (previewingProposal)
        {
            nodeCount.Text = $"Исходно: {Document.Nodes.Count} / {Document.Nodes.Sum(n => n.Inputs.Count)}   ·   " +
                $"Предложение: Узлы  {shown.Count}   Связи  {shown.Sum(n => n.Inputs.Count)}";
            nodeCount.Foreground = Purple;
        }
        else
        {
            nodeCount.Text = $"Узлы  {shown.Count}     Связи  {shown.Sum(n => n.Inputs.Count)}";
            nodeCount.Foreground = Muted;
        }
        summary.Text = $"{FormatGeometrySummary(result)}      •      Ревизия  {Document.Revision}";
        UpdateWatch(activePreview);
        UpdateProposalUi();
        if (workspace.PendingProposal != null)
        {
            if (workspace.IsProposalStale)
                Message("Предложение устарело — граф был изменён", true);
            else if (workspace.PendingProposal.Preview.Error is { } error)
                Message(error.Message, true);
            else
                Message("Предпросмотр предложения · «Принять» или «Отклонить»", false);
        }
        else if (Document.Nodes.Count == 0) Message("Новый граф", false);
        else if (diags.Count > 0)
        {
            string text = diags.Count == 1 ? diags[0].Message : $"{diags[0].Message}  (+{diags.Count - 1})";
            Message(text, true, string.Join(Environment.NewLine, diags.Select(d => d.Message)));
        }
        else if (preview == null && Document.IsEvaluationStale)
        {
            status.Text = "Граф изменён  ·  нажмите «Запуск» (F5)";
            status.ToolTip = status.Text;
            statusLight.Background = Gold;
            status.Foreground = Gold;
        }
        else if (result?.IsPartial == true) Message("Частичный расчёт · Freeze: экспорт геометрии и DWG недоступны", false);
        else Message(preview == null ? "Граф вычислен" : "Предпросмотр   ·   Enter для применения", false);
    }

    private static string FormatGeometrySummary(GraphResult? result)
    {
        if (result == null) return "Отрезки  0";
        var parts = new System.Collections.Generic.List<string>();
        if (result.IsPartial) parts.Add($"Freeze  {result.FrozenNodes.Count} · блокировано {result.BlockedNodes.Count} · выходов скрыто {result.SuppressedOutputs.Count}");
        if (result.Lines.Count > 0) parts.Add($"Отрезки  {result.Lines.Count}");
        if (result.Circles.Count > 0) parts.Add($"Окружности  {result.Circles.Count}");
        if (result.Arcs.Count > 0) parts.Add($"Дуги  {result.Arcs.Count}");
        if (result.Polylines.Count > 0) parts.Add($"Полилинии  {result.Polylines.Count}");
        if (result.Lines3D.Count > 0) parts.Add($"Линии 3D  {result.Lines3D.Count}");
        if (result.Polylines3D.Count > 0) parts.Add($"Полилинии 3D  {result.Polylines3D.Count}");
        int solids = result.Boxes3D.Count + result.Extrusions3D.Count;
        if (result.GeometryRecipes.Count > 0) parts.Add($"B-Rep рецепты  {result.GeometryRecipes.Count}");
        if (result.GeometryMeshes.Count > 0) parts.Add($"Mesh  {result.GeometryMeshes.Count}");
        if (result.Solids3D.Count > 0) parts.Add($"Приближённые тела  {result.Solids3D.Count}");
        if (solids > 0) parts.Add($"Твёрдые 3D  {solids}");
        if (result.TotalVolume > 0) parts.Add($"Объём Basic  {Number(result.TotalVolume)}" + (result.Solids3D.Count > 0 ? " (оценка)" : ""));
        return parts.Count > 0 ? string.Join("  ·  ", parts) : "Отрезки  0";
    }

    private void UpdateProposalUi()
    {
        bool reviewing = canvas.Reviewing;
        library.IsEnabled = arrange.IsEnabled = !reviewing;
        properties.Visibility = reviewing ? Visibility.Collapsed : Visibility.Visible;
        reviewDetails.Visibility = reviewing ? Visibility.Visible : Visibility.Collapsed;
        reviewDetails.Children.Clear();
        if (workspace.PendingProposal is not { } p)
        {
            proposalCard.Visibility = Visibility.Collapsed;
            return;
        }
        assistantBar.Visibility = Visibility.Visible;
        proposalCard.Visibility = Visibility.Visible;
        bool stale = workspace.IsProposalStale;
        proposalCard.BorderBrush = stale ? Red : Purple;
        acceptProposalButton.IsEnabled = !stale && p.Preview.Error == null;
        string nodeDiff = $"+{p.Diff.AddedNodes.Count} / -{p.Diff.RemovedNodes.Count} / ~{p.Diff.ModifiedNodes.Count} узлов" +
            $"  ·  +{p.Diff.AddedLinks.Count} / -{p.Diff.RemovedLinks.Count} связей";
        string geomDiff = $"{p.Geometry.Before.Total} → {p.Geometry.After.Total} объектов/рецептов";
        if (p.Geometry.BoundsAfter is { } b)
            geomDiff += $" ({Number(b.Width)} × {Number(b.Height)})";
        proposalSummary.Foreground = stale ? Red : Text;
        proposalSummary.Text = stale
            ? $"Устарело (базовая ревизия {p.BaseRevision}, текущая {Document.Revision}). Отклоните или создайте заново."
            : $"{p.Description}  ·  {nodeDiff}  ·  {geomDiff}";
        if (!reviewing) return;
        reviewDetails.Children.Add(Heading("Проверка изменений"));
        void Detail(string title, string value)
        {
            if (value.Length == 0) return;
            reviewDetails.Children.Add(Label(title, 12, Muted));
            var line = Label(value, 13, Text);
            line.TextWrapping = TextWrapping.Wrap;
            line.Margin = new Thickness(0, 3, 0, 12);
            reviewDetails.Children.Add(line);
        }
        Detail("Исходный результат", FormatGeometrySummary(Document.Result));
        Detail("После принятия", p.Preview.Error?.Message ?? FormatGeometrySummary(p.Preview.Result));
        static string Value(EditorNode node) => node.Type switch
        {
            "Number" => Number(node.Value),
            "Boolean" => node.BoolValue.ToString(),
            "String" => node.StringValue,
            _ => node.Type
        };
        Detail("Изменены узлы", string.Join(Environment.NewLine, p.Diff.ModifiedNodes.Select(id =>
            $"{id} · {Value(Document.Nodes.First(n => n.Id == id))} → {Value(p.Preview.Nodes.First(n => n.Id == id))}")));
        Detail("Добавлены узлы", string.Join(", ", p.Diff.AddedNodes));
        Detail("Удалены узлы", string.Join(", ", p.Diff.RemovedNodes));
        Detail("Выходы предложения", string.Join(", ", p.Preview.Outputs));
        Detail("Добавлены связи", string.Join(Environment.NewLine, p.Diff.AddedLinks));
        Detail("Удалены связи", string.Join(Environment.NewLine, p.Diff.RemovedLinks));
    }

    private void OpenSubgraphCopy(string type, string json)
    {
        try
        {
            // Loaded definitions are immutable and may be used by other open
            // documents. Edit a detached copy; register a new version explicitly.
            var child = new EditorView(new Workspace(GraphDocument.Parse(json)), geometryKernel);
            var window = new Window
            {
                Owner = Host, Content = child, Title = workspace.Title + "  /  " + type + "  /  копия",
                Width = 1200, Height = 760, Background = Ui.Panel,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            window.Closing += (_, e) => e.Cancel = !child.MayClose();
            window.Show();
        }
        catch (Exception ex) when (Program.FileError(ex)) { Message(ex.Message, true); }
    }

    private void OpenPlayer()
    {
        if (!CommitNumber() || !CommitRename()) return;
        try
        {
            var player = new PlayerWindow(Document, geometryKernel) { Owner = Host };
            player.Show();
        }
        catch (Exception ex) when (Program.FileError(ex)) { Message(ex.Message, true); }
    }

    private void ToggleAssistant()
    {
        if (workspace.PendingProposal != null) { aiPrompt.Focus(); return; }
        assistantBar.Visibility = assistantBar.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
        if (assistantBar.Visibility == Visibility.Visible) aiPrompt.Focus();
    }

    private void ReviewJson()
    {
        var dialog = new OpenFileDialog { Filter = "Граф JSON v1 (*.json)|*.json" };
        if (dialog.ShowDialog(Host) == true)
            FileOperation(() => { workspace.ProposeFile(dialog.FileName); Refresh(); canvas.Fit(); });
    }

    private void GenerateProposalFromPrompt()
    {
        try
        {
            string prompt = aiPrompt.Text.Trim();
            if (prompt.Length == 0)
            {
                Message("Введите описание модели.", true);
                return;
            }
            workspace.ProposeFromDescription(prompt);
            Refresh();
            canvas.Fit();
        }
        catch (GraphException ex) { Message(ex.Message, true); }
    }

    private void AcceptPendingProposal()
    {
        try
        {
            workspace.AcceptProposal();
            Select(Document.Nodes.FirstOrDefault()?.Id);
            canvas.Fit();
        }
        catch (GraphException ex)
        {
            Message(ex.Message, true);
            Refresh();
        }
    }

    private void RejectPendingProposal()
    {
        workspace.RejectProposal();
        Refresh();
        canvas.Fit();
    }

    private void RunGraph()
    {
        if (isRunning) return;
        runCts?.Dispose();
        runCts = new CancellationTokenSource();
        isRunning = true;
        Refresh();
        try
        {
            Document.Evaluate(runCts.Token);
        }
        catch (OperationCanceledException)
        {
            isRunning = false;
            runCts.Dispose();
            runCts = null;
            Select(selected);
            status.Text = "Вычисление остановлено";
            status.ToolTip = status.Text;
            statusLight.Background = Gold;
            status.Foreground = Gold;
            return;
        }
        finally
        {
            isRunning = false;
            runCts?.Dispose();
            runCts = null;
        }
        Select(selected);
    }

    private void ToggleAutoRun()
    {
        var next = Document.Mode == ExecutionMode.Auto ? ExecutionMode.Manual : ExecutionMode.Auto;
        Document.SetExecutionMode(next);
        Select(selected);
    }

    private void StopRun() => runCts?.Cancel();

    private void Message(string message, bool error, string? tooltip = null)
    {
        status.Text = message;
        status.ToolTip = tooltip ?? message;
        statusLight.Background = error ? Red : Green;
        status.Foreground = error ? Red : Text;
    }

    internal void Select(string? id, bool reveal = false)
    {
        number = null;
        numberSlider = null;
        sliderMinLabel = null;
        sliderMaxLabel = null;
        sliderDirty = false;
        idInput = null;
        selected = id;
        properties.Children.Clear();
        var heading = new DockPanel();
        if (Current != null)
        {
            var remove = Tool("trash", "Удалить узел и его связи  Del", Delete);
            remove.Margin = new Thickness(0, -5, 0, 9);
            DockItem(heading, remove, Dock.Right);
        }
        heading.Children.Add(Heading("Свойства"));
        properties.Children.Add(heading);
        Refresh();
        if (Current is not { } node)
        {
            var hint = Label("Выберите узел на поле, чтобы увидеть его параметры.", 13, Muted);
            hint.TextWrapping = TextWrapping.Wrap;
            properties.Children.Add(hint);
            return;
        }
        if (reveal) canvas.Reveal(node.Id);
        var desc = NodeCatalog.Describe(node.Type);
        var title = Label(node.Id, 16, Text, true);
        title.MaxWidth = 145;
        title.ToolTip = node.Id;
        title.Margin = new Thickness(10, 0, 0, 0);
        var header = Row(Icon(node.Type, Accent(node.Type), 20), title);
        properties.Children.Add(header);
        var type = Label($"{desc.DisplayName}  /  {desc.Type}  ·  {desc.Category}", 12, Muted);
        type.TextWrapping = TextWrapping.Wrap;
        type.Margin = new Thickness(30, 2, 0, 4);
        properties.Children.Add(type);
        var description = Label(desc.Description, 11.5, Muted);
        description.TextWrapping = TextWrapping.Wrap;
        description.Margin = new Thickness(30, 0, 0, 10);
        properties.Children.Add(description);
        NameField(node.Id);
        if (Subgraphs.TryGetBodyJson(node.Type, out string? bodyJson))
        {
            var editSub = Tool("subgraph", "Открыть независимую копию подграфа; сохранение только как новый файл/определение",
                () => OpenSubgraphCopy(node.Type, bodyJson!), "Подграф → копия", Blue);
            properties.Children.Add(editSub);
        }
        var freeze = new CheckBox
        {
            Content = "Freeze · остановить ветку", Foreground = Text,
            IsChecked = node.Frozen, Margin = new Thickness(0,2,0,9),
            ToolTip = "Останавливает вычисление узла и зависимых узлов. Частичный результат нельзя передать в DWG или экспортировать как геометрию."
        };
        freeze.Click += (_, _) => Apply(new SetFrozen(node.Id,freeze.IsChecked==true));
        properties.Children.Add(freeze);
        if (desc.IsOutputCandidate)
        {
            var visible = new CheckBox
            {
                Content = "Предпросмотр узла", Foreground = Text,
                IsChecked = !workspace.HiddenPreviewNodes.Contains(node.Id),
                ToolTip = "Только локальная видимость. Не меняет результаты расчёта, JSON, MCP или DWG.",
                Margin = new Thickness(0, 2, 0, 9)
            };
            visible.Click += (_, _) =>
            {
                workspace.SetPreviewVisible(node.Id, visible.IsChecked == true);
                Refresh();
            };
            properties.Children.Add(visible);
        }
        if (desc.HasNumericValue) NumberField(node.Value, isInteger: node.Type == "IntegerSlider");
        else if (desc.HasBooleanValue)
        {
            Subheading("Значение");
            var toggle = new CheckBox
            {
                Content = node.BoolValue ? "Вкл (true)" : "Выкл (false)",
                IsChecked = node.BoolValue,
                Foreground = Text,
                Margin = new Thickness(0, 2, 0, 10),
                FontSize = 13
            };
            toggle.Click += (_, _) => Apply(new SetBoolean(node.Id, !node.BoolValue));
            properties.Children.Add(toggle);
        }
        else if (node.Type is "LayerPicker" or "Dropdown")
        {
            Subheading(node.Type == "LayerPicker" ? "Слой DWG" : "Значение из списка");
            var combo = new ComboBox
            {
                IsEditable = true,
                Text = node.StringValue,
                Margin = new Thickness(0, 2, 0, 10),
                FontSize = 13
            };
            var choices = node.Type == "LayerPicker"
                ? (cadLive.CachedLayers.Count > 0 ? cadLive.CachedLayers : new[] { "0", "BIM_Columns", "BIM_Slabs", "BIM_Braces", "Wall" })
                : new[] { "Concrete B25", "Concrete B30", "Steel S245", "Steel S345", "Column", "Slab", "Brace", "Wall" };
            foreach (string ch in choices) combo.Items.Add(ch);
            combo.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { Apply(new SetString(node.Id, combo.Text)); e.Handled = true; }
            };
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is string s && s != node.StringValue)
                    Apply(new SetString(node.Id, s));
            };
            combo.LostKeyboardFocus += (_, _) =>
            {
                if (Current?.Id == node.Id && combo.Text != node.StringValue)
                    Apply(new SetString(node.Id, combo.Text));
            };
            properties.Children.Add(combo);
        }
        else if (node.Type == "CodeBlock")
        {
            Subheading("Выражение (Code Block)");
            var hint = Label("0..100..10, sqrt(3^2+4^2), pi * 12^2", 10.5, Muted);
            hint.Margin = new Thickness(0, -4, 0, 4);
            properties.Children.Add(hint);
            var textBox = Input();
            textBox.FontFamily = Mono;
            textBox.AcceptsReturn = true;
            textBox.TextWrapping = TextWrapping.Wrap;
            textBox.MinHeight = 56;
            textBox.Text = node.StringValue;
            textBox.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                {
                    Apply(new SetString(node.Id, textBox.Text));
                    e.Handled = true;
                }
            };
            textBox.LostKeyboardFocus += (_, _) =>
            {
                if (Current?.Id == node.Id && textBox.Text != node.StringValue)
                    Apply(new SetString(node.Id, textBox.Text));
            };
            var box = Box(textBox, Board, 6, 3);
            box.BorderBrush = Purple;
            box.BorderThickness = new Thickness(1);
            box.Margin = new Thickness(0, 0, 0, 10);
            properties.Children.Add(box);
        }
        else if (desc.HasStringValue)
        {
            Subheading("Текст");
            var textBox = Input();
            textBox.Text = node.StringValue;
            textBox.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { Apply(new SetString(node.Id, textBox.Text)); e.Handled = true; }
            };
            textBox.LostKeyboardFocus += (_, _) =>
            {
                if (Current?.Id == node.Id && textBox.Text != node.StringValue)
                    Apply(new SetString(node.Id, textBox.Text));
            };
            var box = Box(textBox, Board, 6, 3);
            box.BorderBrush = Line;
            box.BorderThickness = new Thickness(1);
            box.Margin = new Thickness(0, 0, 0, 10);
            properties.Children.Add(box);
        }
        else if (ManualNodeSettings.IsManual(node.Type))
        {
            ManualNodeInspector(node);
        }
        else
        {
            Subheading("Входы");
            foreach (var port in desc.Inputs)
            {
                var name = Label(port.DisplayName, 12, Muted);
                name.Width = 66;
                name.FontFamily = Mono;
                var row = new DockPanel
                {
                    Margin = new Thickness(0, 2, 0, 2),
                    ToolTip = $"{port.Description} ({port.Type})"
                };
                DockItem(row, name, Dock.Left);

                var levelBox = new ComboBox
                {
                    Width = 54,
                    FontSize = 10.5,
                    Margin = new Thickness(2, 0, 2, 0),
                    ToolTip = $"Уровень списка (@L) для входа {port.Name} (* = сохранить структуру)"
                };
                var levelOptions = new (string Label, InputLevelSpec? Spec)[]
                {
                    ("—", null),
                    ("@L1", new InputLevelSpec(1, false)),
                    ("@L2", new InputLevelSpec(2, false)),
                    ("@L3", new InputLevelSpec(3, false)),
                    ("@L1*", new InputLevelSpec(1, true)),
                    ("@L2*", new InputLevelSpec(2, true)),
                    ("@L3*", new InputLevelSpec(3, true))
                };
                int selLvlIdx = 0;
                InputLevelSpec? curSpec = node.InputLevels != null && node.InputLevels.TryGetValue(port.Name, out var s) ? s : null;
                for (int k = 0; k < levelOptions.Length; k++)
                {
                    levelBox.Items.Add(levelOptions[k].Label);
                    if (Equals(levelOptions[k].Spec, curSpec)) selLvlIdx = k;
                }
                levelBox.SelectedIndex = selLvlIdx;
                string capturedPort = port.Name;
                levelBox.SelectionChanged += (_, _) =>
                {
                    if (levelBox.SelectedIndex >= 0 && levelBox.SelectedIndex < levelOptions.Length)
                    {
                        var nextSpec = levelOptions[levelBox.SelectedIndex].Spec;
                        if (!Equals(nextSpec, curSpec))
                            Apply(new SetInputLevel(node.Id, capturedPort, nextSpec));
                    }
                };
                DockItem(row, levelBox, Dock.Right);

                if (node.Inputs.TryGetValue(port.Name, out var source))
                {
                    DockItem(row, Tool("close", "Разорвать связь", () => Apply(new Disconnect(node.Id, port.Name))), Dock.Right);
                    row.Children.Add(Link(source, source));
                }
                else row.Children.Add(Label("Нет связи", 12, Red));
                properties.Children.Add(row);
            }

            if (desc.Inputs.Count > 0)
            {
                Subheading("Сопоставление (Lacing)");
                var lacingBox = new ComboBox
                {
                    Margin = new Thickness(0, 2, 0, 8),
                    FontSize = 12,
                    ToolTip = "Режим сопоставления списков (Auto / Shortest / Longest / CrossProduct)"
                };
                var modes = new[]
                {
                    (LacingMode.Auto, "Auto (Авто)"),
                    (LacingMode.Shortest, "Shortest (Кратчайший)"),
                    (LacingMode.Longest, "Longest (Длиннейший)"),
                    (LacingMode.CrossProduct, "CrossProduct (Декартово)")
                };
                int selModeIdx = 0;
                for (int k = 0; k < modes.Length; k++)
                {
                    lacingBox.Items.Add(modes[k].Item2);
                    if (modes[k].Item1 == node.Lacing) selModeIdx = k;
                }
                lacingBox.SelectedIndex = selModeIdx;
                lacingBox.SelectionChanged += (_, _) =>
                {
                    if (lacingBox.SelectedIndex >= 0 && lacingBox.SelectedIndex < modes.Length)
                    {
                        var nextMode = modes[lacingBox.SelectedIndex].Item1;
                        if (nextMode != node.Lacing)
                            Apply(new SetLacing(node.Id, nextMode));
                    }
                };
                properties.Children.Add(lacingBox);
            }
        }
        if (desc.IsOutputCandidate)
        {
            bool enabled = Document.Outputs.Contains(node.Id);
            var output = new CheckBox
            {
                Content = "Включить в результат", IsChecked = enabled, Foreground = Text,
                Margin = new Thickness(0, 16, 0, 8), FontSize = 13, VerticalContentAlignment = VerticalAlignment.Center
            };
            output.Click += (_, _) => Apply(new SetOutput(node.Id, !enabled));
            properties.Children.Add(output);
        }
        else
        {
            Subheading("Связи");
            int count = 0;
            foreach (var target in Document.Nodes)
                foreach (var (port, source) in target.Inputs.Where(i => i.Value == node.Id))
                {
                    properties.Children.Add(Link(target.Id, target.Id + "  ·  " + port));
                    ++count;
                }
            if (count == 0) properties.Children.Add(Label("Нет исходящих связей", 12, Muted));
        }
        properties.Children.Add(watchPanel);
        UpdateWatch(null);
    }

    private void UpdateWatch(GraphPreview? activePreview)
    {
        watchPanel.Children.Clear();
        if (Current is not { } node) return;
        var header = Label("Вычисление (Watch)", 13, Muted, true);
        header.Margin = new Thickness(0, 8, 0, 6);
        watchPanel.Children.Add(header);
        if (activePreview == null && Document.IsEvaluationStale)
        {
            watchPanel.Children.Add(Label("Ожидает запуска (F5)", 12, Gold));
            return;
        }
        var shownResult = activePreview?.Result ?? Document.Result;
        if (node.Frozen || shownResult?.FrozenNodes.Contains(node.Id) == true || shownResult?.BlockedNodes.Contains(node.Id) == true)
        {
            watchPanel.Children.Add(Label(node.Frozen ? "Freeze · расчёт остановлен" : "Блокирован замороженной веткой",12,Gold));
            return;
        }
        var watch = activePreview?.Watch ?? Document.Watch;
        if (watch.TryGetValue(node.Id, out var eval))
        {
            var valueLabel = Label(eval.Label, 13, Gold, true);
            valueLabel.FontFamily = Mono;
            valueLabel.TextWrapping = TextWrapping.Wrap;
            watchPanel.Children.Add(valueLabel);
            string cacheTag = eval.FromCache ? " (кэш)" : "";
            var meta = Label($"{eval.ValueType}  ·  {eval.DurationMs:0.###} мс{cacheTag}", 11.5, Muted);
            meta.Margin = new Thickness(0, 2, 0, 4);
            watchPanel.Children.Add(meta);
            if (ListEngine.IsList(eval.Value))
            {
                var tree = new TreeView
                {
                    MaxHeight = 200,
                    Background = Board,
                    BorderBrush = Line,
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(0, 4, 0, 4),
                    FontFamily = Mono,
                    FontSize = 11.5
                };
                foreach (var child in BuildWatchTreeNodes(eval.Value!, depth: 0))
                    tree.Items.Add(child);
                watchPanel.Children.Add(tree);
            }
        }
        else
        {
            watchPanel.Children.Add(Label("Нет значения", 12, Muted));
        }
    }

    private static System.Collections.Generic.List<TreeViewItem> BuildWatchTreeNodes(object value, int depth)
    {
        const int maxPerLevel = 64;
        var items = new System.Collections.Generic.List<TreeViewItem>();
        if (!ListEngine.IsList(value) || depth >= ListEngine.MaxNestingDepth) return items;
        var list = ListEngine.AsObjectList(value);
        int limit = Math.Min(list.Count, maxPerLevel);
        for (int i = 0; i < limit; i++)
        {
            object elem = list[i];
            var item = new TreeViewItem
            {
                Foreground = ListEngine.IsList(elem) ? Gold : Text,
                Header = $"[{i}] {ListEngine.FormatLabel(elem)}",
                IsExpanded = depth < 1 && limit <= 12
            };
            if (ListEngine.IsList(elem))
            {
                foreach (var sub in BuildWatchTreeNodes(elem, depth + 1))
                    item.Items.Add(sub);
            }
            items.Add(item);
        }
        if (list.Count > maxPerLevel)
        {
            items.Add(new TreeViewItem
            {
                Foreground = Muted,
                Header = $"... (+{list.Count - maxPerLevel})"
            });
        }
        return items;
    }

    private Button Link(string id, string text)
    {
        var target = Document.Nodes.First(n => n.Id == id);
        var name = Label(text);
        name.Margin = new Thickness(7, 0, 0, 0);
        name.MaxWidth = 104;
        var button = Action(Row(Icon(target.Type, Accent(target.Type), 14), name),
            "Перейти к " + id, () => Select(id, true));
        button.HorizontalContentAlignment = HorizontalAlignment.Left;
        return button;
    }

    private void Subheading(string title)
    {
        var header = Label(title, 13, Muted, true);
        header.Margin = new Thickness(0, 8, 0, 6);
        properties.Children.Add(header);
    }

    private void NameField(string id)
    {
        Subheading("Имя");
        var input = Input();
        idInput = input;
        input.Text = id;
        input.FontFamily = Mono;
        input.FontSize = 13;
        input.IsUndoEnabled = false;
        input.ToolTip = "Имя узла: Enter — переименовать, Esc — отменить";
        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && CommitRename()) { canvas.Focus(); e.Handled = true; }
            else if (e.Key == Key.Escape) { input.Text = Current?.Id ?? ""; canvas.Focus(); e.Handled = true; }
        };
        input.LostKeyboardFocus += (_, _) => { if (input == idInput) CommitRename(); };
        var box = Box(input, Board, 6, 3);
        box.BorderBrush = Line;
        box.BorderThickness = new Thickness(1);
        box.Margin = new Thickness(0, 0, 0, 8);
        properties.Children.Add(box);
    }

    private bool CommitRename()
    {
        if (idInput == null || Current == null) return true;
        string next = idInput.Text.Trim();
        if (next == Current.Id) return true;
        try
        {
            workspace.Apply(workspace.Changes(new RenameNode(Current.Id, next)));
            Select(next, true);
            return true;
        }
        catch (GraphException e)
        {
            Message(e.Message, true);
            return false;
        }
    }

    private void NumberField(double value, bool isInteger = false)
    {
        Subheading("Значение");
        var panel = new DockPanel();
        var input = Input();
        number = input;
        input.Text = value.ToString("R", CultureInfo.InvariantCulture);
        input.FontFamily = Mono;
        input.FontSize = 17;
        input.TextAlignment = TextAlignment.Center;
        input.IsUndoEnabled = false;
        input.ToolTip = "Enter — применить, Esc — вернуть значение";
        input.TextChanged += (_, _) =>
        {
            if (changing || input != number || selected == null) return;
            if (ReadNumber(out double d))
            {
                if (d == Current?.Value) Refresh();
                else Refresh(Document.Preview(workspace.Changes(new SetNumber(selected, d))));
            }
            else
            {
                Message("Введите конечное число или нажмите Esc.", true);
                export.IsEnabled = false;
            }
        };
        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && CommitNumber()) { canvas.Focus(); e.Handled = true; }
            else if (e.Key == Key.Escape) { ResetNumber(); canvas.Focus(); e.Handled = true; }
        };
        input.LostKeyboardFocus += (_, _) => { if (input == number) CommitNumber(); };
        DockItem(panel, Tool("minus", "Уменьшить на 1", () => StepNumber(-1)), Dock.Left);
        DockItem(panel, Tool("plus", "Увеличить на 1", () => StepNumber(1)), Dock.Right);
        panel.Children.Add(input);
        var box = Box(panel, Board, 6, 3);
        box.BorderBrush = Line;
        box.BorderThickness = new Thickness(1);
        box.Margin = new Thickness(0, 0, 0, 6);
        properties.Children.Add(box);

        var (minVal, maxVal) = ComputeSliderRange(value);
        var slider = new Slider
        {
            Minimum = minVal,
            Maximum = maxVal,
            Value = value,
            SmallChange = 1,
            LargeChange = 10,
            TickFrequency = 1,
            IsSnapToTickEnabled = isInteger,
            IsMoveToPointEnabled = true,
            Margin = new Thickness(0, 2, 0, 2),
            ToolTip = "Ползунок числа: мгновенный предпросмотр, один шаг Undo при отпускании"
        };
        numberSlider = slider;
        var minLbl = Label(Number(minVal), 11, Muted);
        var maxLbl = Label(Number(maxVal), 11, Muted);
        sliderMinLabel = minLbl;
        sliderMaxLabel = maxLbl;
        var rangeRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockItem(rangeRow, minLbl, Dock.Left);
        DockItem(rangeRow, maxLbl, Dock.Right);

        slider.ValueChanged += (_, e) =>
        {
            if (changing || slider != numberSlider || selected == null) return;
            double rounded = Math.Round(e.NewValue, 2);
            sliderDirty = true;
            changing = true;
            if (number != null) number.Text = rounded.ToString("R", CultureInfo.InvariantCulture);
            changing = false;
            if (rounded == Current?.Value) Refresh();
            else Refresh(Document.Preview(workspace.Changes(new SetNumber(selected, rounded))));
        };
        slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => CommitSlider()));
        slider.PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (sliderDirty) CommitSlider();
        };
        slider.KeyUp += (_, e) =>
        {
            if (sliderDirty && e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
                CommitSlider();
        };
        properties.Children.Add(slider);
        properties.Children.Add(rangeRow);
    }

    private static (double Min, double Max) ComputeSliderRange(double value)
    {
        if (Math.Abs(value) < 1e-9) return (-100, 100);
        if (value > 0) return (0, Math.Max(100, Math.Ceiling(value * 3.0 / 10.0) * 10.0));
        double abs = Math.Ceiling(Math.Abs(value) * 3.0 / 10.0) * 10.0;
        return (-abs, abs);
    }

    internal void CommitSlider()
    {
        if (!sliderDirty || numberSlider == null || Current == null) return;
        double rounded = Math.Round(numberSlider.Value, 2);
        sliderDirty = false;
        if (Current.Value != rounded)
            workspace.Apply(workspace.Changes(new SetNumber(Current.Id, rounded)));
        ResetNumber();
    }

    private void FocusNumber()
    {
        number?.Focus();
        number?.SelectAll();
    }

    private bool ReadNumber(out double d) =>
        double.TryParse(number?.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out d)
        && double.IsFinite(d);

    private void ResetNumber()
    {
        if (number == null || Current == null) return;
        changing = true;
        number.Text = Current.Value.ToString("R", CultureInfo.InvariantCulture);
        if (numberSlider != null)
        {
            if (Current.Value < numberSlider.Minimum || Current.Value > numberSlider.Maximum)
            {
                var (minVal, maxVal) = ComputeSliderRange(Current.Value);
                numberSlider.Minimum = Math.Min(minVal, Current.Value);
                numberSlider.Maximum = Math.Max(maxVal, Current.Value);
                if (sliderMinLabel != null) sliderMinLabel.Text = Number(numberSlider.Minimum);
                if (sliderMaxLabel != null) sliderMaxLabel.Text = Number(numberSlider.Maximum);
            }
            numberSlider.Value = Current.Value;
        }
        sliderDirty = false;
        changing = false;
        Refresh();
    }

    private void StepNumber(int step)
    {
        if (Current == null) return;
        workspace.Apply(workspace.Changes(new SetNumber(Current.Id, Current.Value + step)));
        ResetNumber();
    }

    private bool CommitNumber()
    {
        if (number == null || Current == null) return true;
        if (!ReadNumber(out double d)) { Message("Введите число или нажмите Esc.", true); return false; }
        if (Current.Value != d) workspace.Apply(workspace.Changes(new SetNumber(Current.Id, d)));
        ResetNumber();
        return true;
    }

    private void Add(string type)
    {
        var ids = Document.Nodes.Select(n => n.Id).ToHashSet();
        int index = 1;
        while (ids.Contains(type + index)) ++index;
        string id = type + index;
        Apply(new AddNode(id, type), canvas.FreePosition(type));
    }

    private void Delete()
    {
        if (!canvas.Reviewing && selected != null) Apply(new RemoveNode(selected));
    }

    private void Apply(GraphCommand command, Point? position = null)
    {
        canvas.CancelDrag();
        try
        {
            workspace.Apply(workspace.Changes(command), position);
            if (command is AddNode add) Select(add.Id, true);
            else if (command is RenameNode rename) Select(rename.NewId, true);
            else if (command is RemoveNode) Select(null);
            else Select(selected);
        }
        catch (GraphException e) { Message(e.Message, true); }
    }

    private void Travel(bool forward)
    {
        canvas.CancelDrag();
        if (forward && workspace.PendingProposal != null) return;
        if (!forward && workspace.PendingProposal != null)
        {
            RejectPendingProposal();
            return;
        }
        var beforeIds = Document.Nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        if (forward) workspace.Redo();
        else workspace.Undo();
        Select(Current?.Id);
        if (!beforeIds.SetEquals(Document.Nodes.Select(n => n.Id))) canvas.Fit();
    }

    private void Shortcut(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (e.OriginalSource is TextBox b && b != number && e.Key is Key.Z or Key.Y) return;
            switch (e.Key)
            {
                case Key.Z:
                    if (number?.IsKeyboardFocusWithin == true && (!ReadNumber(out var d) || d != Current?.Value)) ResetNumber();
                    else Travel(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                    break;
                case Key.Y: Travel(true); break;
                case Key.N: New(); break;
                case Key.O: Open(); break;
                case Key.S: Save(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)); break;
                case Key.E: Export(); break;
                case Key.Space: OpenQuickSearch(); break;
                case Key.D0: canvas.Fit(); break;
                default: return;
            }
        }
        else if (e.OriginalSource is not TextBox && e.Key == Key.Delete) Delete();
        else if (e.OriginalSource is not TextBox && e.Key == Key.F) canvas.Fit();
        else if (e.OriginalSource is not TextBox && e.Key == Key.F5) RunGraph();
        else if (e.OriginalSource is not TextBox && e.Key == Key.Escape) { canvas.CancelDrag(); Select(null); }
        else return;
        e.Handled = true;
    }

    public bool MayClose()
    {
        if (!CommitNumber() || !CommitRename()) return false;
        if (!workspace.Dirty) { StopSessionServer(); cadLive.DisableAndClearSync(); return true; }
        bool close = MessageBox.Show(Host, "Сохранить изменения графа?", "Graph Editor",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => Save(false),
            MessageBoxResult.No => true,
            _ => false
        };
        if (close) { StopSessionServer(); cadLive.DisableAndClearSync(); }
        return close;
    }

    private void New()
    {
        if (MayClose()) LoadDocument(new Workspace(GraphDocument.Empty()));
    }

    private void Open()
    {
        if (!MayClose()) return;
        var dialog = new OpenFileDialog { Filter = "Графы и проекты (*.json, *.nvp)|*.json;*.nvp" };
        if (dialog.ShowDialog(Host) == true)
            FileOperation(() => LoadDocument(Workspace.Open(dialog.FileName)));
    }

    private bool Save(bool saveAs)
    {
        if (!CommitNumber() || !CommitRename()) return false;
        string? path = saveAs ? null : workspace.Project;
        if (path == null)
        {
            var dialog = new SaveFileDialog
            {
                Filter = "Проект Graph Editor (*.nvp)|*.nvp", DefaultExt = ".nvp",
                FileName = Path.GetFileNameWithoutExtension(workspace.Source) ?? "graph"
            };
            if (dialog.ShowDialog(Host) != true) return false;
            path = dialog.FileName;
        }
        return FileOperation(() => { workspace.Save(path); Refresh(); Message("Проект сохранён", false); });
    }

    private void Export()
    {
        if (workspace.PendingProposal != null || !CommitNumber() || !CommitRename() ||
            Document.Error != null || Document.IsEvaluationStale) return;
        var dialog = new SaveFileDialog
        {
            Filter = "Граф JSON v1 (*.json)|*.json", DefaultExt = ".json",
            FileName = (Path.GetFileNameWithoutExtension(workspace.Source) ?? "graph") + "-export"
        };
        if (dialog.ShowDialog(Host) == true)
            FileOperation(() => { workspace.Export(dialog.FileName); Message("Граф экспортирован в JSON", false); });
    }

    private bool FileOperation(Action action)
    {
        try { action(); return true; }
        catch (Exception ex) when (Program.FileError(ex))
        {
            MessageBox.Show(Host, ex.Message, "Ошибка файла", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void SaveAsSubgraph()
    {
        if (workspace.PendingProposal != null || !CommitNumber() || !CommitRename()) return;
        string json;
        try { json = Document.ToJson(); }
        catch (GraphException ex) { Message(ex.Message, true); return; }

        var dialog = new SaveFileDialog
        {
            Filter = "Подграф (*.nvpsub.json)|*.nvpsub.json",
            DefaultExt = ".nvpsub.json",
            FileName = (Path.GetFileNameWithoutExtension(workspace.Source) ?? "subgraph") + ".nvpsub.json"
        };
        if (dialog.ShowDialog(Host) != true) return;
        string path = dialog.FileName;
        if (!path.EndsWith(".nvpsub.json", StringComparison.OrdinalIgnoreCase))
            path += ".nvpsub.json";
        string rawName = Path.GetFileName(path);
        string idBase = rawName.EndsWith(".nvpsub.json", StringComparison.OrdinalIgnoreCase)
            ? rawName.Substring(0, rawName.Length - ".nvpsub.json".Length)
            : Path.GetFileNameWithoutExtension(path);
        string subId = new string(idBase.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
        if (subId.Length == 0) subId = "Subgraph";
        if (subId.Length > 32) subId = subId.Substring(0, 32);

        FileOperation(() =>
        {
            Subgraphs.Save(path, subId, idBase, json);
            var desc = Subgraphs.LoadFile(path);
            RebuildLibraryList();
            Message($"Подграф «{desc.DisplayName}» ({desc.Type}) добавлен в библиотеку", false);
        });
    }

    private void ImportSubgraph()
    {
        var dialog = new OpenFileDialog { Filter = "Подграфы (*.nvpsub.json)|*.nvpsub.json" };
        if (dialog.ShowDialog(Host) != true) return;
        FileOperation(() =>
        {
            var desc = Subgraphs.LoadFile(dialog.FileName);
            RebuildLibraryList();
            Message($"Импортирован подграф «{desc.DisplayName}» ({desc.Type})", false);
        });
    }

    private void LoadNodeModule()
    {
        var dialog = new OpenFileDialog { Filter = "Библиотеки узлов (*.dll)|*.dll" };
        if (dialog.ShowDialog(Host) != true) return;
        FileOperation(() =>
        {
            var loaded = NodeModuleLoader.LoadAssembly(dialog.FileName);
            RebuildLibraryList();
            Message($"Загружен модуль «{loaded.ModuleId}» v{loaded.Version} ({loaded.NodeTypes.Count} узлов)", false);
        });
    }

    private void ManualNodeInspector(EditorNode node)
    {
        var manual = node.Manual ?? new ManualNodeSettings();
        bool running = runningManualNodes.Contains(node.Id);
        bool hasPin = manual.PinnedValue != null;
        bool stale = hasPin && manual.IsStale(node.Type);

        Subheading("Ручной запуск (без автовыполнения)");
        string badgeText = running ? "Выполняется…"
            : !hasPin ? "Не зафиксирован · требуется ручной запуск"
            : stale ? "Устарел · используется прошлый ответ"
            : "Зафиксирован";
        var badgeColor = running || stale ? Gold : hasPin ? Green : Red;
        var badge = Label(badgeText, 12, badgeColor, true);
        badge.TextWrapping = TextWrapping.Wrap;
        badge.Margin = new Thickness(0, 0, 0, 4);
        properties.Children.Add(badge);
        if (hasPin && manual.PinnedAt is { } at)
        {
            var meta = Label($"{manual.Source} · {at.ToUniversalTime():yyyy-MM-dd HH:mm:ss} UTC", 11, Muted);
            meta.TextWrapping = TextWrapping.Wrap;
            meta.Margin = new Thickness(0, 0, 0, 8);
            properties.Children.Add(meta);
        }

        TextBox AddField(string title, string initial, Action<string> onCommit, bool multiline = false)
        {
            Subheading(title);
            var boxInput = Input();
            boxInput.Text = initial;
            boxInput.FontFamily = Mono;
            boxInput.FontSize = 12;
            if (multiline)
            {
                boxInput.AcceptsReturn = true;
                boxInput.TextWrapping = TextWrapping.Wrap;
                boxInput.MinHeight = 54;
                boxInput.VerticalContentAlignment = VerticalAlignment.Top;
            }
            boxInput.KeyDown += (_, e) =>
            {
                if (!multiline && e.Key == Key.Enter)
                {
                    onCommit(boxInput.Text);
                    e.Handled = true;
                }
            };
            boxInput.LostKeyboardFocus += (_, _) =>
            {
                if (Current?.Id == node.Id && boxInput.Text != initial)
                    onCommit(boxInput.Text);
            };
            var box = Box(boxInput, Board, 6, 3);
            box.BorderBrush = Line;
            box.BorderThickness = new Thickness(1);
            box.Margin = new Thickness(0, 0, 0, 6);
            properties.Children.Add(box);
            return boxInput;
        }

        void CommitManual(Func<ManualNodeSettings, ManualNodeSettings> update)
        {
            var latest = Document.Nodes.FirstOrDefault(n => n.Id == node.Id);
            if (latest == null) return;
            var currentManual = latest.Manual ?? new ManualNodeSettings();
            var next = update(currentManual);
            if (next == currentManual) return;
            Apply(new SetManualSettings(node.Id, next));
        }

        if (node.Type == "AiPromptNode")
        {
            AddField("Запрос (Prompt)", manual.Prompt, text => CommitManual(m => m with { Prompt = text }), multiline: true);
        }
        else
        {
            AddField("Сервер MCP (serverId)", manual.ServerId, text => CommitManual(m => m with { ServerId = text.Trim() }));
            AddField("Инструмент (toolName)", manual.ToolName, text => CommitManual(m => m with { ToolName = text.Trim() }));
            AddField("Аргументы JSON", manual.ArgumentsJson, text => CommitManual(m => m with { ArgumentsJson = text }), multiline: true);
        }

        AddField("Тайм-аут, мс", manual.TimeoutMs.ToString(CultureInfo.InvariantCulture), text =>
        {
            if (int.TryParse(text.Trim(), out int ms)) CommitManual(m => m with { TimeoutMs = ms });
            else Message("Тайм-аут должен быть целым числом (1..120000 мс).", true);
        });

        var actions = new StackPanel { Margin = new Thickness(0, 8, 0, 4) };
        var runBtn = Tool("play", "Выполнить внешний запрос вручную и зафиксировать ответ",
            () => _ = RunManualNodeAsync(node.Id), "Обновить вручную", Green, Ink("1E2B2A"));
        runBtn.IsEnabled = !running && !node.Frozen && Document.Result?.BlockedNodes.Contains(node.Id) != true;
        runBtn.Margin = new Thickness(0, 0, 0, 6);
        actions.Children.Add(runBtn);

        var unpinBtn = Tool("close", "Сбросить зафиксированный ответ",
            () => CommitManual(m => m.Unpin()), "Сбросить фиксацию", Muted, Field);
        unpinBtn.IsEnabled = !running && hasPin;
        actions.Children.Add(unpinBtn);
        properties.Children.Add(actions);
    }

    private async System.Threading.Tasks.Task RunManualNodeAsync(string nodeId)
    {
        if (runningManualNodes.Contains(nodeId)) return;
        var target = Document.Nodes.FirstOrDefault(n => n.Id == nodeId);
        if (target == null || !ManualNodeSettings.IsManual(target.Type)) return;
        if (target.Frozen || Document.Result?.BlockedNodes.Contains(nodeId) == true)
        { Message("Нельзя запускать замороженный узел.", true); return; }
        Guid docId = Document.Id;
        long baseRev = Document.Revision;
        var settings = target.Manual ?? new ManualNodeSettings();
        var model = workspace.ModelAdapter;
        var tools = workspace.AllowedMcpTools;

        runningManualNodes.Add(nodeId);
        if (selected == nodeId) Select(nodeId);
        try
        {
            var pinned = await ManualNodeRunner.RunAsync(target.Type, nodeId, settings, model, tools, CancellationToken.None);
            if (Document.Id == docId && Document.Revision == baseRev)
            {
                runningManualNodes.Remove(nodeId);
                workspace.Apply(workspace.Changes(new SetManualSettings(nodeId, pinned)));
                Select(nodeId);
                Message($"Ответ узла «{nodeId}» обновлён и зафиксирован", false);
            }
            else
            {
                Message($"Ответ узла «{nodeId}» отброшен: граф был изменён", true);
            }
        }
        catch (GraphException ex)
        {
            Message($"{ex.Message} Предыдущий ответ сохранён.", true);
        }
        finally
        {
            if (runningManualNodes.Remove(nodeId) && selected == nodeId)
                Select(nodeId);
        }
    }
}
