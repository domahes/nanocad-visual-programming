using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using HostMgd.ApplicationServices;
using Teigha.Runtime;

[assembly: ExtensionApplication(typeof(Graph.NanoCad.NvpHostExtension))]

namespace Graph.NanoCad;

/// <summary>
/// nanoCAD Autoloader (.bundle) entry point providing Ribbon setup, lifecycle cleanup,
/// and one-command launch of Graph.Editor.Wpf in Live CAD mode (NVPEDITOR).
/// </summary>
public sealed class NvpHostExtension : IExtensionApplication
{
    private static bool _idleHooked;
    private static Process? _editorProcess;

    public void Initialize()
    {
        if (!_idleHooked)
        {
            Application.Idle += OnFirstIdle;
            _idleHooked = true;
        }
    }

    public void Terminate()
    {
        try { CadTransientPreview.Clear(); } catch { }
        try { CadReadBridge.Stop(); } catch { }
    }

    private static void OnFirstIdle(object? sender, EventArgs e)
    {
        Application.Idle -= OnFirstIdle;
        _idleHooked = false;
        try { _ = TryInstallRibbon(); } catch { }
        if (string.Equals(Environment.GetEnvironmentVariable("NVP_AUTOSTART_BRIDGE"), "1", StringComparison.Ordinal))
        {
            var doc = Application.DocumentManager.MdiActiveDocument;
            if (doc != null)
            {
                try { _ = CadReadBridge.StartOrRebind(doc); } catch { }
            }
        }
    }

    [CommandMethod("NVPRIBBON", CommandFlags.Session | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
    public void InstallRibbonCommand()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        string status = TryInstallRibbon();
        doc?.Editor.WriteMessage("\n" + status);
    }

    [CommandMethod("NVPEDITOR", CommandFlags.Session | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
    public void LaunchEditorCommand()
    {
        Document? doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        try
        {
            var (docId, _, pipe) = CadReadBridge.StartOrRebind(doc);
            if (_editorProcess != null && !_editorProcess.HasExited)
            {
                doc.Editor.WriteMessage($"\nNVPEDITOR|OK|status=already_running|pipe={pipe}|docId={docId}|pid={_editorProcess.Id}");
                return;
            }

            string? editorDll = FindEditorAssembly();
            if (editorDll == null)
            {
                doc.Editor.WriteMessage(
                    $"\nNVPEDITOR|WARN|Мост запущен (pipe={pipe}, docId={docId}), но Graph.Editor.Wpf.dll не найден рядом с плагином.");
                return;
            }

            var psi = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(editorDll)!
            };
            psi.ArgumentList.Add(editorDll);
            psi.ArgumentList.Add("--live-cad");
            psi.ArgumentList.Add("--pipe");
            psi.ArgumentList.Add(pipe);
            _editorProcess = Process.Start(psi);
            doc.Editor.WriteMessage($"\nNVPEDITOR|OK|pipe={pipe}|docId={docId}|pid={_editorProcess?.Id ?? 0}|dll={editorDll}");
        }
        catch (System.Exception ex)
        {
            doc.Editor.WriteMessage($"\nNVPEDITOR|FAIL|{ex.Message}");
        }
    }

    private static string? FindEditorAssembly()
    {
        string baseDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
        string[] candidates =
        {
            Path.Combine(baseDir, "Graph.Editor.Wpf.dll"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "Graph.Editor.Wpf.dll")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "Editor", "Graph.Editor.Wpf.dll"))
        };
        foreach (string path in candidates)
        {
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static string TryInstallRibbon()
    {
        try
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var compMgr = asm.GetType("Autodesk.Windows.ComponentManager", throwOnError: false);
                if (compMgr == null) continue;
                var ribbonProp = compMgr.GetProperty("Ribbon", BindingFlags.Public | BindingFlags.Static);
                object? ribbon = ribbonProp?.GetValue(null);
                if (ribbon == null) return "NVPRIBBON|DEFERRED|Ribbon surface not initialized yet";

                var tabsProp = ribbon.GetType().GetProperty("Tabs");
                if (tabsProp?.GetValue(ribbon) is System.Collections.IList tabs)
                {
                    foreach (object existing in tabs)
                    {
                        var idProp = existing?.GetType().GetProperty("Id");
                        if (string.Equals(idProp?.GetValue(existing) as string, "NVP_TAB", StringComparison.Ordinal))
                            return "NVPRIBBON|OK|status=already_installed";
                    }

                    var tabType = asm.GetType("Autodesk.Windows.RibbonTab", throwOnError: false);
                    var panelType = asm.GetType("Autodesk.Windows.RibbonPanel", throwOnError: false);
                    var panelSourceType = asm.GetType("Autodesk.Windows.RibbonPanelSource", throwOnError: false);
                    var buttonType = asm.GetType("Autodesk.Windows.RibbonButton", throwOnError: false);
                    if (tabType == null || panelType == null || panelSourceType == null || buttonType == null)
                        return "NVPRIBBON|UNAVAILABLE|Missing Ribbon types";

                    object tab = Activator.CreateInstance(tabType)!;
                    tabType.GetProperty("Title")?.SetValue(tab, "NVP");
                    tabType.GetProperty("Id")?.SetValue(tab, "NVP_TAB");

                    object panelSource = Activator.CreateInstance(panelSourceType)!;
                    panelSourceType.GetProperty("Title")?.SetValue(panelSource, "Visual Programming");
                    var items = panelSourceType.GetProperty("Items")?.GetValue(panelSource) as System.Collections.IList;
                    if (items != null)
                    {
                        foreach (var (text, cmd) in new[]
                        {
                            ("Редактор", "NVPEDITOR "),
                            ("Синхр.", "NVPSYNC "),
                            ("Live Sync", "NVPLIVESYNC "),
                            ("BIM Диаг.", "NVPBIMDIAG ")
                        })
                        {
                            object btn = Activator.CreateInstance(buttonType)!;
                            buttonType.GetProperty("Text")?.SetValue(btn, text);
                            buttonType.GetProperty("ShowText")?.SetValue(btn, true);
                            buttonType.GetProperty("CommandParameter")?.SetValue(btn, cmd);
                            items.Add(btn);
                        }
                    }

                    object panel = Activator.CreateInstance(panelType)!;
                    panelType.GetProperty("Source")?.SetValue(panel, panelSource);
                    (tabType.GetProperty("Panels")?.GetValue(tab) as System.Collections.IList)?.Add(panel);
                    tabs.Add(tab);
                    return "NVPRIBBON|OK|status=installed|buttons=4";
                }
            }
            return "NVPRIBBON|UNAVAILABLE|Host ribbon API not loaded (use CLI commands NVPEDITOR, NVPSYNC, NVPLIVESYNC, NVPBIMDIAG)";
        }
        catch (System.Exception ex)
        {
            return $"NVPRIBBON|FALLBACK|{ex.Message}";
        }
    }
}
