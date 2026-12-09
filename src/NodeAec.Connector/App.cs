using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
#if NET8_0_OR_GREATER
using System.Runtime.Loader;
#endif
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Autodesk.Revit.UI;
using Autodesk.Windows;
using NodeAec.Connector.Client;
using NodeAec.Connector.Commands;
using NodeAec.Connector.Plugins;
using NodeAec.Connector.Storage;
using NodeAec.Connector.UI;

namespace NodeAec.Connector;

/// <summary>
/// Plugin entry point for the Node.aec Connector for Autodesk Revit.
/// Sets up the canonical 'Node.aec' tab, the 'Node.aec' panel (single "Connector" button),
/// tab deduplication and panel order via AdWindows, and background heartbeat.
/// </summary>
public class App : IExternalApplication
{
    public const string TabName = "Node.aec";
    public const string PanelName = "Node.aec";

    /// <summary>Internal name of the Connector button; its prefix keeps the Connector first in the Node.aec group.</summary>
    public const string ButtonId = "NodeAec_ManageConnector";

    static App()
    {
#if NET8_0_OR_GREATER
        AssemblyLoadContext.Default.Resolving += (context, name) =>
            LoadFromAddInFolder(name);
#endif
        AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            LoadFromAddInFolder(new AssemblyName(args.Name));
    }

    private static Assembly? LoadFromAddInFolder(AssemblyName name)
    {
        try
        {
            string dir = Path.GetDirectoryName(typeof(App).Assembly.Location)
                ?? AppDomain.CurrentDomain.BaseDirectory;
            string candidate = Path.Combine(dir, $"{name.Name}.dll");
            return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
        }
        catch
        {
            return null;
        }
    }

    public Result OnStartup(UIControlledApplication application)
    {
        // M3: top-level add-in guard. An exception escaping OnStartup makes Revit
        // report "failed to load the add-in" with a half-built ribbon and no recorded
        // cause; here the failure becomes a clean Result.Failed, with the exception type
        // (never the message content — it may contain paths/PII) in the local log.
        try
        {
            return Initialize(application);
        }
        catch (Exception ex)
        {
            Diagnostics.ConnectorLog.Write("ERROR", $"Falha ao montar a ribbon Node.aec: {ex.GetType().Name}.");
            return Result.Failed;
        }
    }

    /// <summary>
    /// Body of <see cref="OnStartup"/>: canonical tab, deduplication, "Node.aec" panel,
    /// buttons, AdWindows hooks, and heartbeat. Any unhandled exception propagates to the
    /// <c>OnStartup</c> top-level guard, which converts it into <c>Result.Failed</c>.
    /// </summary>
    private static Result Initialize(UIControlledApplication application)
    {
        // 1. Creates the canonical "Node.aec" tab if missing. Only the "name already in
        //    use"/invalid-name exception is treated as expected state (add-in reload); any
        //    other failure propagates to the top-level guard. An unfiltered catch — as before —
        //    masked any real error and the cause resurfaced later, untraced, as a
        //    CreateRibbonPanel ArgumentException.
        try
        {
            application.CreateRibbonTab(TabName);
        }
        catch (Exception ex) when (
            ex is Autodesk.Revit.Exceptions.ArgumentException || ex is ArgumentException)
        {
            Diagnostics.ConnectorLog.Write("INFO", $"Aba '{TabName}' já existia ou nome rejeitado: {ex.GetType().Name}.");
        }

        // 2. Cleans up stray elements and removes duplicate tabs
        CleanRogueRibbonElements();
        DeduplicateRibbonTabs(TabName);

        string assemblyPath = typeof(App).Assembly.Location;
        string addInDir = Path.GetDirectoryName(assemblyPath) ?? AppDomain.CurrentDomain.BaseDirectory;

        // 3. Gets or creates the "Node.aec" governance panel
        Autodesk.Revit.UI.RibbonPanel connectorPanel = GetOrCreatePanel(application, TabName, PanelName);

        // 4. Primary button: "Connector"
        var btnManageData = new PushButtonData(
            ButtonId,
            "Connector",
            assemblyPath,
            typeof(ManageConnectorCommand).FullName ?? string.Empty)
        {
            ToolTip = "Gerencie sua conta Node.aec, plugins, catálogo e atualizações."
        };
        LoadButtonIcons(btnManageData, addInDir);
        AddButtonIfMissing(connectorPanel, btnManageData);

        // 5. Defensive Revit ribbon lifecycle hooks. Named static handlers with "-="
        // before "+=": if the add-in reloads in the same process (Add-In Manager),
        // delegates do not accumulate (L10).
        try
        {
            application.ControlledApplication.ApplicationInitialized -= OnApplicationInitialized;
            application.ControlledApplication.ApplicationInitialized += OnApplicationInitialized;

            ComponentManager.UIElementActivated -= OnUiElementActivated;
            ComponentManager.UIElementActivated += OnUiElementActivated;

            RibbonPanelOrdering.Attach(TabName, PanelName, ButtonId);
        }
        catch
        {
        }

        // 8. Periodic background sync & heartbeat (non-blocking): fires immediately on startup
        // (running a once-per-session master sync when the session is valid so new licenses arrive
        // automatically) and renews the lease every 6 h. Failure/offline simply waits for the next
        // firing with the previous lease preserved. Atomic swaps avoid stacked timers on add-in reload.
        SessionSyncState.Reset();
        var coordinator = new BackgroundSyncCoordinator();
        Interlocked.Exchange(ref _syncCoordinator, coordinator);
        var heartbeatTimer = new Timer(_ => RunBackgroundSync(coordinator), null, TimeSpan.Zero, HeartbeatPeriod);
        Interlocked.Exchange(ref _heartbeatTimer, heartbeatTimer)?.Dispose();

        // 9. Retries the uninstalls postponed by a previous session (bundles Revit kept locked):
        //    this is a new process, so their files are usually free now. Off the UI thread,
        //    before any window opens; local folders only — no network, no lease/session storage.
        ReplayPendingUninstalls();

        return Result.Succeeded;
    }

    /// <summary>
    /// Guards the one-shot startup replay against a duplicated <c>OnStartup</c> (add-in reload or
    /// Add-In Manager): a second call returns instead of replaying the same queue concurrently.
    /// </summary>
    private static int _pendingReplayStarted;

    /// <summary>
    /// Fires one background replay of <c>pending-uninstalls.json</c> (fire-and-forget). The
    /// folders were postponed by a previous session because Revit held their files; a bundle
    /// still locked here stays in the file and is retried on the next start. Any exception
    /// becomes a WARN with the error type (never the raw message).
    /// </summary>
    private static void ReplayPendingUninstalls()
    {
        if (Interlocked.Exchange(ref _pendingReplayStarted, 1) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                PluginUninstaller.ReplayPending(
                    InstalledBundleScanner.DefaultRoots(),
                    PendingUninstallStore.DefaultFilePath());
            }
            catch (Exception ex)
            {
                // ReplayPending is noexcept; this guard keeps a future change from escaping
                // into Revit's thread pool, where an unhandled exception ends the host process.
                Diagnostics.ConnectorLog.Write(
                    "WARN",
                    $"Reprocessamento de desinstalações pendentes interrompido: {ex.GetType().Name}.");
            }
        });
    }

    /// <summary>Lease heartbeat cadence (4 firings/day — negligible traffic).</summary>
    private static readonly TimeSpan HeartbeatPeriod = TimeSpan.FromHours(6);

    private static Timer? _heartbeatTimer;
    private static BackgroundSyncCoordinator? _syncCoordinator;

    /// <summary>
    /// Fires one background sync/heartbeat round (fire-and-forget). Only reads local storage
    /// and talks to the API — no Revit API on the thread pool.
    /// </summary>
    private static void RunBackgroundSync(BackgroundSyncCoordinator coordinator)
    {
        _ = Task.Run(() => coordinator.RunOnceAsync());
    }

    /// <summary>
    /// Reaction to the <c>ApplicationInitialized</c> event (every add-in has loaded):
    /// deduplicates the tab, removes ghost panels, and puts the panels in order.
    /// </summary>
    private static void OnApplicationInitialized(object? sender, EventArgs e)
    {
        DeduplicateRibbonTabs(TabName);
        CleanRogueRibbonElements();
        RibbonPanelOrdering.Attach(TabName, PanelName, ButtonId);
    }

    /// <summary>Reaction to any ribbon element activation: keeps the tab unique and ordered.</summary>
    private static void OnUiElementActivated(object? sender, EventArgs e)
    {
        DeduplicateRibbonTabs(TabName);
        RibbonPanelOrdering.Attach(TabName, PanelName, ButtonId);
    }

    public Result OnShutdown(UIControlledApplication application)
    {
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
        return Result.Succeeded;
    }

    private static void LoadButtonIcons(PushButtonData button, string addInDir)
    {
        try
        {
            string icon32Path = Path.Combine(addInDir, "Resources", "nodeaec-32.png");
            if (!File.Exists(icon32Path)) icon32Path = Path.Combine(addInDir, "nodeaec-32.png");

            if (File.Exists(icon32Path))
            {
                var bmp32 = new BitmapImage();
                bmp32.BeginInit();
                bmp32.UriSource = new Uri(icon32Path, UriKind.Absolute);
                bmp32.CacheOption = BitmapCacheOption.OnLoad;
                bmp32.EndInit();
                bmp32.Freeze();
                button.LargeImage = bmp32;
            }

            string icon16Path = Path.Combine(addInDir, "Resources", "nodeaec-16.png");
            if (!File.Exists(icon16Path)) icon16Path = Path.Combine(addInDir, "nodeaec-16.png");

            if (File.Exists(icon16Path))
            {
                var bmp16 = new BitmapImage();
                bmp16.BeginInit();
                bmp16.UriSource = new Uri(icon16Path, UriKind.Absolute);
                bmp16.CacheOption = BitmapCacheOption.OnLoad;
                bmp16.EndInit();
                bmp16.Freeze();
                button.Image = bmp16;
            }
        }
        catch
        {
        }
    }

    private static Autodesk.Revit.UI.RibbonPanel GetOrCreatePanel(UIControlledApplication app, string tab, string panelName)
    {
        try
        {
            List<Autodesk.Revit.UI.RibbonPanel> existing = app.GetRibbonPanels(tab);
            var found = existing.FirstOrDefault(p => string.Equals(p.Name, panelName, StringComparison.OrdinalIgnoreCase));
            if (found != null) return found;
        }
        catch
        {
        }

        return app.CreateRibbonPanel(tab, panelName);
    }

    private static PushButton? AddButtonIfMissing(Autodesk.Revit.UI.RibbonPanel panel, PushButtonData buttonData)
    {
        try
        {
            var items = panel.GetItems().ToList();
            if (RibbonDecisions.ContainsName(items.Select(i => i.Name), buttonData.Name))
            {
                return items.FirstOrDefault(i => string.Equals(i.Name, buttonData.Name, StringComparison.OrdinalIgnoreCase)) as PushButton;
            }
            return panel.AddItem(buttonData) as PushButton;
        }
        catch
        {
            return null;
        }
    }

    public static void DeduplicateRibbonTabs(string targetTitle)
    {
        try
        {
            Autodesk.Windows.RibbonControl ribbon = ComponentManager.Ribbon;
            if (ribbon == null) return;

            var matchingTabs = ribbon.Tabs
                .Where(t => string.Equals(t.Title, targetTitle, StringComparison.OrdinalIgnoreCase)
                         || string.Equals(t.Id, targetTitle, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matchingTabs.Count > 1)
            {
                var primaryTab = matchingTabs[0];

                for (int i = 1; i < matchingTabs.Count; i++)
                {
                    var duplicateTab = matchingTabs[i];

                    foreach (var panel in duplicateTab.Panels.ToList())
                    {
                        duplicateTab.Panels.Remove(panel);
                        // Only the same panel id is a leftover copy. A panel that merely shares the
                        // title is another plugin of the same company: keep it, and
                        // RibbonPanelOrdering merges the two into one group.
                        bool alreadyInPrimary = primaryTab.Panels.Any(p =>
                            string.Equals(p.Source?.Id, panel.Source?.Id, StringComparison.OrdinalIgnoreCase));

                        if (!alreadyInPrimary)
                        {
                            primaryTab.Panels.Add(panel);
                        }
                    }

                    duplicateTab.IsVisible = false;
                    ribbon.Tabs.Remove(duplicateTab);
                }
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Removes legacy ribbon elements: the "License"/"Licensing" tabs and retired buttons
    /// ("Conectar Conta", "Meus Plugins", "Explorar Catálogo").
    /// </summary>
    public static void CleanRogueRibbonElements()
    {
        try
        {
            var ribbon = ComponentManager.Ribbon;
            if (ribbon == null) return;

            var rogueTabs = ribbon.Tabs.Where(t =>
            {
                string title = t.Title?.Trim() ?? string.Empty;
                string id = t.Id?.Trim() ?? string.Empty;
                return string.Equals(title, "License", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(title, "Licensing", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(id, "License", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(id, "Licensing", StringComparison.OrdinalIgnoreCase);
            }).ToList();

            foreach (var rogueTab in rogueTabs)
            {
                try
                {
                    rogueTab.IsVisible = false;
                    ribbon.Tabs.Remove(rogueTab);
                }
                catch { }
            }

            // Removes legacy buttons wherever they persist.
            foreach (var tab in ribbon.Tabs)
            {
                foreach (var panel in tab.Panels)
                {
                    try
                    {
                        var items = panel.Source?.Items;
                        if (items == null) continue;

                        var legacyItems = items
                            .Where(item => string.Equals(item.Id, "NodeAec_LoginConnector", StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(item.Id, "NodeAec_ManagePlugins", StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(item.Id, "NodeAec_ExploreCatalog", StringComparison.OrdinalIgnoreCase))
                            .ToList();

                        foreach (var legacy in legacyItems)
                        {
                            items.Remove(legacy);
                        }
                    }
                    catch { }
                }
            }
        }
        catch
        {
        }
    }
}
