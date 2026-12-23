using System;
using System.ComponentModel.Design;
using System.Runtime.InteropServices;
using System.Threading;
using EnvDTE;
using Microsoft.VisualStudio.CommandBars;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Didyma.Ssms.Catalog;
using Didyma.Ssms.History;
using Didyma.Ssms.Options;
using Task = System.Threading.Tasks.Task;

namespace Didyma.Ssms;

/// <summary>
/// Hosts the menu commands, the Query History window and the history recorder. Completion
/// itself is a set of MEF parts (see Completion/) that SSMS composes on its own.
/// </summary>
[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[InstalledProductRegistration(PackageIds.DisplayName, PackageIds.Description, BuildInfo.Version)]
// Increase the version whenever the .vsct changes, or SSMS may keep the cached menus.
[ProvideMenuResource("Menus.ctmenu", 19)]
// Lets SSMS find Didyma.Core.dll next to this assembly when MEF loads the completion parts.
[ProvideBindingPath]
// Loads in the background at startup so the history records from the first query on.
[ProvideAutoLoad(UIContextGuids80.NoSolution, PackageAutoLoadFlags.BackgroundLoad)]
// Opens as a document tab of its own: a grid of runs wants the room.
[ProvideToolWindow(typeof(QueryHistoryWindow), Style = VsDockStyle.MDI)]
[ProvideToolWindow(typeof(Search.SqlSearchWindow), Style = VsDockStyle.MDI)]
[ProvideToolWindow(typeof(Navigation.OutlineWindow), Style = VsDockStyle.Linked, Orientation = ToolWindowOrientation.Right, Window = "{34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3}")]
// A tall chat panel right of the query windows, the whole height of the editor area.
[ProvideToolWindow(typeof(Assistant.AssistantWindow), Style = VsDockStyle.Linked, Orientation = ToolWindowOrientation.Right, Window = Microsoft.VisualStudio.VSConstants.WellKnownWindowReferences.DocumentWell, DockedWidth = 420)]
// A tab beside the Output window, under the query windows it describes.
[ProvideToolWindow(typeof(Insights.InsightsWindow), Style = VsDockStyle.Tabbed, Window = "{34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3}")]
// Tools > Options > Didyma > General; the page keeps its settings in its own file (see UserSettings).
[ProvideOptionPage(typeof(Options.OptionsPage), PackageIds.DisplayName, "General", 0, 0, false)]
[Guid(PackageIds.PackageGuidString)]
public sealed class DidymaPackage : AsyncPackage
{
    protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
    {
        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

        // SQL Search indexing that started on connect stops when SSMS closes.
        DisposalToken.Register(Search.CodeIndexStore.Stop);

        Register("results grid", () => ResultsGrid.ResultsGridIntegration.Start(this));

        // Before the history recorder: both listen to Query.Execute, and a cancelled run must not be recorded.
        Register("execution warnings", () =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (GetGlobalService(typeof(DTE)) is DTE dte) Safety.ExecutionGuard.Start(dte);
        });

        Register("history recorder", () =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (GetGlobalService(typeof(DTE)) is DTE dte) HistoryRecorder.Start(dte);
        });

        Register("catalog refresh after DDL", () =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (GetGlobalService(typeof(DTE)) is DTE dte) Catalog.CatalogRefresher.Start(dte);
        });

        Register("session autosave", () =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (GetGlobalService(typeof(DTE)) is DTE dte) Sessions.SessionKeeper.Start(dte, JoinableTaskFactory);
        });

        Register("updates", () =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (GetGlobalService(typeof(DTE)) is DTE dte) Update.Updater.Start(dte, JoinableTaskFactory, DisposalToken);
        });

        if (await GetServiceAsync(typeof(IMenuCommandService)) is not OleMenuCommandService commands)
        {
            Log.Error("The menu command service is not available; Didyma commands are off.");
            return;
        }

        Register("Reload Catalog", () => commands.AddCommand(new MenuCommand((_, _) =>
        {
            CatalogStore.Clear();
            Log.Info("Catalog cleared; it reloads on the next completion.");
        }, new CommandID(PackageIds.CommandSet, PackageIds.RefreshCatalogCommandId))));

        Register("Open Snippets Folder", () => commands.AddCommand(new MenuCommand((_, _) => Register("open snippets folder", () =>
        {
            SnippetStore.EnsureFolder();
            System.Diagnostics.Process.Start("explorer.exe", "\"" + SnippetStore.Folder + "\"");
        }), new CommandID(PackageIds.CommandSet, PackageIds.OpenSnippetsCommandId))));

        Register("Settings", () => commands.AddCommand(new MenuCommand((_, _) => Options.SettingsWindow.ShowSingle(),
            new CommandID(PackageIds.CommandSet, PackageIds.OptionsCommandId))));

        Register("Unwrap sp_executesql", () => commands.AddCommand(new MenuCommand((_, _) => Refactoring.UnwrapCommand.Run(),
            new CommandID(PackageIds.CommandSet, PackageIds.UnwrapExecuteSqlCommandId))));

        Register("Format Current Statement", () => commands.AddCommand(new MenuCommand((_, _) => Refactoring.ScriptCommands.FormatStatement(),
            new CommandID(PackageIds.CommandSet, PackageIds.FormatStatementCommandId))));

        Register("Expand All Wildcards", () => commands.AddCommand(new MenuCommand((_, _) => Refactoring.ScriptCommands.ExpandWildcards(),
            new CommandID(PackageIds.CommandSet, PackageIds.ExpandWildcardsCommandId))));

        Register("Add Missing Semicolons", () => commands.AddCommand(new MenuCommand((_, _) => Refactoring.ScriptCommands.AddSemicolons(),
            new CommandID(PackageIds.CommandSet, PackageIds.AddSemicolonsCommandId))));

        Register("Go to Definition", () => commands.AddCommand(new MenuCommand((_, _) => Navigation.GoToDefinitionCommand.Run(JoinableTaskFactory),
            new CommandID(PackageIds.CommandSet, PackageIds.GoToDefinitionCommandId))));

        Register("clipboard watcher", Pocket.ClipboardRing.Start);

        Register("Pocket", () => commands.AddCommand(new MenuCommand((_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Pocket.EditorTracker.LastFocused is { } view) Pocket.PocketWindow.Toggle(view);
            else Log.Info("Open a query window first; the Pocket inserts at its caret.");
        }, new CommandID(PackageIds.CommandSet, PackageIds.PocketCommandId))));

        Register("Pick Columns", () => commands.AddCommand(new MenuCommand((_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Pocket.EditorTracker.LastFocused is { } view) Editor.ColumnPickerWindow.Open(view);
            else Log.Info("Open a query window first; Pick Columns inserts at its caret.");
        }, new CommandID(PackageIds.CommandSet, PackageIds.PickColumnsCommandId))));

        Register("Query History", () => commands.AddCommand(new MenuCommand((_, _) =>
            _ = JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await ShowToolWindowAsync(typeof(QueryHistoryWindow), 0, true, DisposalToken);
                }
                catch (Exception ex)
                {
                    Log.Error("The Query History window could not be opened.", ex);
                }
            }), new CommandID(PackageIds.CommandSet, PackageIds.QueryHistoryCommandId))));

        Register("Document Outline", () => commands.AddCommand(new MenuCommand((_, _) =>
            _ = JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await ShowToolWindowAsync(typeof(Navigation.OutlineWindow), 0, true, DisposalToken);
                }
                catch (Exception ex)
                {
                    Log.Error("The Document Outline window could not be opened.", ex);
                }
            }), new CommandID(PackageIds.CommandSet, PackageIds.DocumentOutlineCommandId))));

        Register("Query Insights", () =>
        {
            Insights.AnalyzePlanCommand.Initialize(this);
            commands.AddCommand(new MenuCommand((_, _) => Insights.AnalyzePlanCommand.ShowWindow(),
                new CommandID(PackageIds.CommandSet, PackageIds.QueryInsightsCommandId)));
            commands.AddCommand(new MenuCommand((_, _) => Insights.AnalyzePlanCommand.Run(),
                new CommandID(PackageIds.CommandSet, PackageIds.AnalyzePlanCommandId)));
        });

        Register("Assistant", () =>
        {
            commands.AddCommand(new MenuCommand((_, _) => Assistant.AssistantWindow.Show(this, talk: false),
                new CommandID(PackageIds.CommandSet, PackageIds.AssistantCommandId)));
            commands.AddCommand(new MenuCommand((_, _) => Assistant.AssistantWindow.Show(this, talk: true),
                new CommandID(PackageIds.CommandSet, PackageIds.AssistantTalkCommandId)));
        });

        Register("SQL Search", () =>
        {
            commands.AddCommand(new MenuCommand((_, _) => Search.SqlSearchWindow.Show(this, find: false),
                new CommandID(PackageIds.CommandSet, PackageIds.SqlSearchCommandId)));
            commands.AddCommand(new MenuCommand((_, _) => Search.SqlSearchWindow.Show(this, find: true),
                new CommandID(PackageIds.CommandSet, PackageIds.FindInSqlSearchCommandId)));
        });

        Register("Didyma toolbar", ShowToolbarOnce);

        Register("closed tab recorder", () =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (GetGlobalService(typeof(DTE)) is DTE dte) ClosedTabRecorder.Start(dte);
        });

        Register("Reopen Closed Tab", () => commands.AddCommand(new MenuCommand((_, _) => ClosedTabRecorder.Reopen(),
            new CommandID(PackageIds.CommandSet, PackageIds.ReopenClosedTabCommandId))));

        Register("Recently Closed", () => commands.AddCommand(new MenuCommand((_, _) => ClosedTabsWindow.ShowList(),
            new CommandID(PackageIds.CommandSet, PackageIds.RecentlyClosedCommandId))));

        Register("Restore Last Session", () => commands.AddCommand(new MenuCommand((_, _) => Sessions.SessionKeeper.RestoreLastSession(),
            new CommandID(PackageIds.CommandSet, PackageIds.RestoreLastSessionCommandId))));

        Register("Close Unmodified Query Windows", () => commands.AddCommand(new MenuCommand((_, _) => Sessions.CloseUnmodifiedCommand.Run(),
            new CommandID(PackageIds.CommandSet, PackageIds.CloseUnmodifiedCommandId))));

        Register("run watcher", () =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (GetGlobalService(typeof(DTE)) is DTE dte) Execution.RunWatcher.Start(dte);
        });
    }

    /// <summary>
    /// Shows the Didyma toolbar on the first start, which VSCT cannot do; after that it stays as the user leaves it.
    /// SSMS restores its saved toolbar layout while it starts, which hid a bar shown during load, so the bar is shown
    /// once the shell is up and idle, and again 5 seconds later if the layout hid it meanwhile. Tried again on the
    /// next start if SSMS has not built the toolbar yet.
    /// </summary>
    private void ShowToolbarOnce()
    {
        if (UserSettings.Current.ToolbarShown) return;
        KnownUIContexts.ShellInitializedContext.WhenActivated(() => _ = JoinableTaskFactory.StartOnIdle(async () =>
        {
            try
            {
                if (!ShowToolbar()) return;
                await Task.Delay(TimeSpan.FromSeconds(5), DisposalToken);
                await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
                if (!ShowToolbar()) return;
                var settings = UserSettings.Current.Clone();
                settings.ToolbarShown = true;
                UserSettings.Save(settings);
            }
            catch (OperationCanceledException)
            {
                // SSMS is closing.
            }
            catch (Exception ex)
            {
                Log.Error("The Didyma toolbar could not be shown.", ex);
            }
        }));
    }

    /// <summary>Makes the Didyma toolbar visible; false when SSMS has not built it.</summary>
    private static bool ShowToolbar()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (GetGlobalService(typeof(DTE)) is not DTE dte) return false;
        // By type as well as name: the Didyma menu is a command bar of that name too.
        foreach (CommandBar bar in (CommandBars)dte.CommandBars)
        {
            if (bar.Type != MsoBarType.msoBarTypeNormal || bar.Name != "Didyma") continue;
            if (!bar.Visible) bar.Visible = true;
            return true;
        }

        return false;
    }

    /// <summary>Each feature starts on its own, so one failure does not take the others down.</summary>
    private static void Register(string feature, Action register)
    {
        try
        {
            register();
        }
        catch (Exception ex)
        {
            Log.Error($"{feature} failed.", ex);
        }
    }
}
