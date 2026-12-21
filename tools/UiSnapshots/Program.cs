using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WeldPointChecker.App;
using WeldPointChecker.Core.Analysis;
using WeldPointChecker.Core.Workflow;

namespace UiSnapshots;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--existing")
            return RunExistingLedger(args[1], args[2]);
        if (args.Length >= 2 && args[0] == "--editor")
            return RunWorkflowEditorSnapshot(args[1]);
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: UiSnapshots <inputProject> <outputDir> <statePath> <snapshotDir> [runs]");
            return 2;
        }
        string input = Path.GetFullPath(args[0]);
        string output = Path.GetFullPath(args[1]);
        string statePath = Path.GetFullPath(args[2]);
        string snapshotDir = Path.GetFullPath(args[3]);
        int runs = args.Length >= 5 && int.TryParse(args[4], out int n) ? n : 1;
        string? lineName = args.Length >= 6 ? (args[5] == "auto" ? null : args[5]) : "机舱PLC18";
        Directory.CreateDirectory(snapshotDir);

        var app = new App();
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

        var launchArgs = new List<string> { "--output", output, "--state", statePath };
        if (!string.IsNullOrWhiteSpace(lineName)) { launchArgs.Add("--line-name"); launchArgs.Add(lineName); }
        var launch = LaunchOptions.Parse(launchArgs.ToArray());
        var window = new MainWindow(launch)
        {
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            Width = 1920,
            Height = 1080
        };
        window.Show();
        Pump(250);
        var defaultMainVariable = (TextBox)window.FindName("MainProgramVariableBox");
        var defaultConfigVariable = (TextBox)window.FindName("ConfigVariableBox");
        if (defaultMainVariable.Text != "I001" || defaultConfigVariable.Text != "I003")
            throw new InvalidOperationException("default JBI variable names are not I001 / I003");
        AssertWorkflow(window, "待命", $"0 / {WorkflowStepIds.All.Length}");
        SaveSnapshot(window, Path.Combine(snapshotDir, "idle.png"));

        // 1) Exercise the real WPF DragOver -> Drop routed-event chain. DragEventArgs has an
        // internal constructor; reflection lets the test raise the same event the OS drag source
        // raises without moving the user's mouse.
        var data = new DataObject();
        data.SetData(DataFormats.FileDrop, new[] { input });
        DragEventArgs overArgs = CreateDragEventArgs(data, window);
        overArgs.RoutedEvent = DragDrop.DragOverEvent;
        window.RaiseEvent(overArgs);
        Pump(120);
        SaveSnapshot(window, Path.Combine(snapshotDir, "dragging.png"));
        var overlay = (FrameworkElement)window.FindName("DragOverlay");
        if (overlay.Visibility != Visibility.Visible) throw new InvalidOperationException("drag overlay was not shown");
        if (overArgs.Effects != DragDropEffects.Copy) throw new InvalidOperationException("WPF DragOver did not accept Copy: " + overArgs.Effects);

        DragEventArgs dropArgs = CreateDragEventArgs(data, window);
        dropArgs.RoutedEvent = DragDrop.DropEvent;
        window.RaiseEvent(dropArgs);
        WaitForBusyCycle(window, 180000);
        var panels = (FrameworkElement)window.FindName("ResultPanel");
        if (panels.Visibility != Visibility.Visible)
        {
            // v1.6.0: Config is never preset. The first import lands on the manual scope editor.
            var idle = (FrameworkElement)window.FindName("IdlePanel");
            if (idle.Visibility != Visibility.Visible)
                throw new InvalidOperationException("first import did not open the manual Config setup view");
            var setupPanel = (StackPanel)window.FindName("ScopeModelsPanel");
            int configSwitches = FindVisualChildren<CheckBox>(setupPanel)
                .Count(c => c.Tag?.ToString()?.Contains('\u001F') ?? false);
            if (configSwitches != 0)
                throw new InvalidOperationException("Config switches were preset on first import");
            var notice = (TextBlock)window.FindName("ScopeNoticeText");
            if (!notice.Text.Contains("尚未", StringComparison.Ordinal))
                throw new InvalidOperationException("manual Config setup guidance was not shown");
            Console.WriteLine("first import: Config list is empty, manual setup view shown");
            SaveSnapshot(window, Path.Combine(snapshotDir, "scope_setup_empty.png"));
            AddAllObservedConfigsViaUi(window, input);
            SaveSnapshot(window, Path.Combine(snapshotDir, "scope_configs_manual.png"));
            var runScope = (Button)window.FindName("ScopeRunButton");
            runScope.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            WaitForBusyCycle(window, 180000);
            if (panels.Visibility != Visibility.Visible)
                throw new InvalidOperationException("re-run after manually adding Configs did not produce the result panel");
        }
        AssertWorkflow(window, "已完成", $"{WorkflowStepIds.All.Length} / {WorkflowStepIds.All.Length}");
        SaveSnapshot(window, Path.Combine(snapshotDir, "result.png"));

        // 2) Raise a second full WPF DragOver -> Drop while the ResultPanel is visible. This is
        // the regression test for "must close and reopen the application before the next import".
        // The second run deliberately does not call RunCheckAsync directly.
        if (runs >= 2)
        {
            DragEventArgs overAgain = CreateDragEventArgs(data, window);
            overAgain.RoutedEvent = DragDrop.DragOverEvent;
            window.RaiseEvent(overAgain);
            Pump(120);
            if (overAgain.Effects != DragDropEffects.Copy)
                throw new InvalidOperationException("second WPF DragOver on ResultPanel was rejected: " + overAgain.Effects);
            if (((FrameworkElement)window.FindName("DragOverlay")).Visibility != Visibility.Visible)
                throw new InvalidOperationException("second WPF DragOver on ResultPanel did not show overlay");

            DragEventArgs dropAgain = CreateDragEventArgs(data, window);
            dropAgain.RoutedEvent = DragDrop.DropEvent;
            window.RaiseEvent(dropAgain);
            WaitForBusyCycle(window, 180000);
            if (((FrameworkElement)window.FindName("ResultPanel")).Visibility != Visibility.Visible)
                throw new InvalidOperationException("second WPF Drop on ResultPanel did not produce the result panel");
            AssertWorkflow(window, "已完成", $"{WorkflowStepIds.All.Length} / {WorkflowStepIds.All.Length}");
            SaveSnapshot(window, Path.Combine(snapshotDir, "result.png"));
        }

        // 3) Exercise the independent Win32 WM_DROPFILES fallback as a third import. It is sent as
        // an HDROP memory block to the real HWND, so both the WPF route and the fallback route
        // are verified without system-wide mouse automation.
        if (runs >= 3)
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            IntPtr hDrop = CreateDropFilesHandle(input);
            int beforeWorkbooks = Directory.GetFiles(output, "*.xlsx").Length;
            if (!PostMessage(hwnd, 0x0233, hDrop, IntPtr.Zero))
                throw new InvalidOperationException("PostMessage(WM_DROPFILES) failed: " + Marshal.GetLastWin32Error());
            WaitForNewOutputAndIdle(window, output, beforeWorkbooks, 180000);
            if (((FrameworkElement)window.FindName("ResultPanel")).Visibility != Visibility.Visible)
                throw new InvalidOperationException("WM_DROPFILES fallback did not produce the result panel");
            AssertWorkflow(window, "已完成", $"{WorkflowStepIds.All.Length} / {WorkflowStepIds.All.Length}");
            SaveSnapshot(window, Path.Combine(snapshotDir, "result.png"));
        }

        // A tiny private reflection bridge keeps the production UI free of test-only entry points.
        MethodInfo method = typeof(MainWindow).GetMethod("RunCheckAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException("MainWindow.RunCheckAsync");
        for (int i = 3; i < runs; i++)
        {
            // MainWindow owns its own CheckService; the override directory/state come from the
            // persisted state file and the CLI launch options. Direct service invocation here would
            // not show the result panel, so invoke the real window pipeline through reflection.
            var task = (Task)method.Invoke(window, [input])!;
            while (!task.IsCompleted)
            {
                Pump(30);
            }
            task.GetAwaiter().GetResult();
            Pump(150);
        }
        if (runs > 3) SaveSnapshot(window, Path.Combine(snapshotDir, "result.png"));

        // Also exercise the friendly error panel with an unsupported Excel file.
        string dummyXlsx = Path.Combine(snapshotDir, "_not_a_project.xlsx");
        File.WriteAllText(dummyXlsx, "not-an-excel-file");
        var errorTask = (Task)method.Invoke(window, [dummyXlsx])!;
        while (!errorTask.IsCompleted) Pump(30);
        errorTask.GetAwaiter().GetResult();
        Pump(150);
        AssertWorkflow(window, "失败", $"0 / {WorkflowStepIds.All.Length} · 中断");
        SaveSnapshot(window, Path.Combine(snapshotDir, "error.png"));
        try { File.Delete(dummyXlsx); } catch { }

        window.Close();
        Dispatcher.CurrentDispatcher.InvokeShutdown();
        Console.WriteLine("snapshots written to " + snapshotDir);
        return 0;
    }

    private static int RunExistingLedger(string statePathArg, string snapshotDirArg)
    {
        string statePath = Path.GetFullPath(statePathArg);
        string snapshotDir = Path.GetFullPath(snapshotDirArg);
        Directory.CreateDirectory(snapshotDir);

        var app = new App();
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        LaunchOptions launch = LaunchOptions.Parse(["--state", statePath]);
        var window = new MainWindow(launch)
        {
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            Width = 1920,
            Height = 1080
        };
        window.Show();
        Pump(500);
        AssertWorkflow(window, "待命", $"0 / {WorkflowStepIds.All.Length}");

        var result = (FrameworkElement)window.FindName("ResultPanel");
        if (result.Visibility != Visibility.Visible)
        {
            // After the v5 migration old auto-preset Config lists are intentionally empty.
            // Seed them through the real manual editor, then re-run if there is no ledger yet.
            var idle = (FrameworkElement)window.FindName("IdlePanel");
            if (idle.Visibility != Visibility.Visible)
                throw new InvalidOperationException("reopened state neither shows its ledger nor the Config setup view");
            SaveSnapshot(window, Path.Combine(snapshotDir, "ledger_scope_empty.png"));
            FieldInfo selectedField = typeof(MainWindow).GetField("_selectedProject", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingFieldException("MainWindow._selectedProject");
            var selected = selectedField.GetValue(window) as WeldPointChecker.Core.Ledger.ProjectLedger
                ?? throw new InvalidOperationException("no project selected for manual Config setup");
            if (string.IsNullOrWhiteSpace(selected.SourcePath) || !Directory.Exists(selected.SourcePath))
                throw new InvalidOperationException("pending project source is unavailable: " + selected.SourcePath);
            Console.WriteLine($"reopened ledger needs manual Configs: project={selected.LineName} source={selected.SourcePath}");
            AddAllObservedConfigsViaUi(window, selected.SourcePath!);
            if (result.Visibility != Visibility.Visible)
            {
                var runScope = (Button)window.FindName("ScopeRunButton");
                runScope.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                WaitForBusyCycle(window, 180000);
            }
            if (result.Visibility != Visibility.Visible)
                throw new InvalidOperationException("saved/pending ledger was not shown after adding Configs");
            SaveSnapshot(window, Path.Combine(snapshotDir, "ledger_scope_configs_after_migration.png"));
        }
        var scopeAtOpen = (StackPanel)window.FindName("ScopeModelsPanel");
        var initialModelSwitches = FindVisualChildren<CheckBox>(scopeAtOpen)
            .Where(c => !(c.Tag?.ToString()?.Contains('\u001F') ?? false)).ToList();
        Console.WriteLine($"scope at open: models={initialModelSwitches.Count} allOn={initialModelSwitches.All(c => c.IsChecked == true)}");
        if (initialModelSwitches.Count != 6 || initialModelSwitches.Any(c => c.IsChecked != true))
            throw new InvalidOperationException("scope switches must show all 6 main models, all enabled by default");
        SaveSnapshot(window, Path.Combine(snapshotDir, "ledger_reopened.png"));
        var projectTabs = (Panel)window.FindName("ProjectTabsPanel");
        var stationTabs = (Panel)window.FindName("StationTabsPanel");
        var grid = (DataGrid)window.FindName("PreviewGrid");
        Console.WriteLine($"reopened ledger: projects={projectTabs.Children.Count} stations={stationTabs.Children.Count} rows={grid.Items.Count} columns={grid.Columns.Count}");
        if (grid.Columns.Count < 4 || grid.Items.Count == 0)
            throw new InvalidOperationException("persisted ledger is empty in the reopened window");

        // The two JBI variable names are visible and editable, and persist per project.
        var mainVariableBox = (TextBox)window.FindName("MainProgramVariableBox");
        var configVariableBox = (TextBox)window.FindName("ConfigVariableBox");
        if (mainVariableBox.Text != "I001" || configVariableBox.Text != "I003" ||
            !mainVariableBox.IsEnabled || !configVariableBox.IsEnabled)
            throw new InvalidOperationException("JBI variable-name editors do not show the default I001 / I003");
        CommitScopeVariableViaUi(window, mainVariableBox, "D100");
        CommitScopeVariableViaUi(window, configVariableBox, "D200");
        var customVariableState = new WeldPointChecker.Core.Ledger.LedgerStore(statePath).Load();
        var customScope = customVariableState.Projects.First(p => p.Models.Any(m => m.MainCase == "4")).Scope;
        if (customScope.MainProgramVariable != "D100" || customScope.ConfigVariable != "D200")
            throw new InvalidOperationException("custom JBI variable names were not persisted");
        if (mainVariableBox.Text != "D100" || configVariableBox.Text != "D200")
            throw new InvalidOperationException("custom JBI variable names are not reflected in the UI");
        SaveSnapshot(window, Path.Combine(snapshotDir, "scope_variable_names_custom.png"));
        CommitScopeVariableViaUi(window, mainVariableBox, "I001");
        CommitScopeVariableViaUi(window, configVariableBox, "I003");
        var restoredVariableState = new WeldPointChecker.Core.Ledger.LedgerStore(statePath).Load();
        var restoredScope = restoredVariableState.Projects.First(p => p.Models.Any(m => m.MainCase == "4")).Scope;
        if (restoredScope.MainProgramVariable != "I001" || restoredScope.ConfigVariable != "I003")
            throw new InvalidOperationException("default JBI variable names were not restored");
        Console.WriteLine("variable-name editors: default I001/I003, custom D100/D200 persisted, defaults restored");

        // Click another saved project if available, then switch worksheet, entirely by mouse-style button click.
        if (projectTabs.Children.Count > 1 && projectTabs.Children[1] is Button projectButton)
        {
            projectButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump(350);
            SaveSnapshot(window, Path.Combine(snapshotDir, "ledger_other_project.png"));
            Console.WriteLine($"project-switch rows={grid.Items.Count} columns={grid.Columns.Count}");
        }
        stationTabs = (Panel)window.FindName("StationTabsPanel");
        if (stationTabs.Children.Count > 1 && stationTabs.Children[1] is Button stationButton)
        {
            stationButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump(350);
            SaveSnapshot(window, Path.Combine(snapshotDir, "ledger_other_station.png"));
            Console.WriteLine($"station-switch rows={grid.Items.Count} columns={grid.Columns.Count}");
        }

        // Select the first station so the tests below operate on a station with real rows.
        stationTabs = (Panel)window.FindName("StationTabsPanel");
        if (stationTabs.Children.Count > 0 && stationTabs.Children[0] is Button firstStation)
        {
            firstStation.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump(300);
        }

        // Engineer switches main program 4 off, checks the ledger filters, then switches it on.
        int beforeModel = grid.Items.Count;
        var togglePanel = (StackPanel)window.FindName("ScopeModelsPanel");
        CheckBox? model4Switch = FindVisualChildren<CheckBox>(togglePanel).FirstOrDefault(c =>
            c.Tag?.ToString() == "4");
        if (model4Switch is null) throw new InvalidOperationException("missing scope model switch 4");
        model4Switch.IsChecked = false;
        model4Switch.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump(280);
        Console.WriteLine($"model switch 4 off: rows {beforeModel} -> {grid.Items.Count}");
        if (grid.Items.Count >= beforeModel)
            throw new InvalidOperationException("disabling model 4 did not filter ledger rows");
        SaveSnapshot(window, Path.Combine(snapshotDir, "ledger_scope_models_off.png"));
        togglePanel = (StackPanel)window.FindName("ScopeModelsPanel");
        model4Switch = FindVisualChildren<CheckBox>(togglePanel).FirstOrDefault(c => c.Tag?.ToString() == "4");
        if (model4Switch is null) throw new InvalidOperationException("model 4 switch disappeared while off");
        model4Switch.IsChecked = true;
        model4Switch.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump(280);
        if (grid.Items.Count != beforeModel)
            throw new InvalidOperationException("re-enabling model 4 did not restore its rows");

        // Engineer switches Config 1 off; only that Config's rows disappear. "全部重新启用"
        // re-enables switches but does not recreate any deleted Config.
        var toggleConfigPanel = (StackPanel)window.FindName("ScopeModelsPanel");
        CheckBox? config1Switch = FindVisualChildren<CheckBox>(toggleConfigPanel).FirstOrDefault(c =>
            c.Tag?.ToString() == "4\u001F1");
        if (config1Switch is null) throw new InvalidOperationException("missing Config 1 switch for model 4");
        config1Switch.IsChecked = false;
        config1Switch.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump(280);
        Console.WriteLine($"Config 1 off (model 4): rows {beforeModel} -> {grid.Items.Count}");
        if (grid.Items.Count >= beforeModel)
            throw new InvalidOperationException("disabling Config 1 did not filter ledger rows");
        SaveSnapshot(window, Path.Combine(snapshotDir, "ledger_scope_config_off.png"));

        var resetScope = (Button)window.FindName("ScopeResetButton");
        resetScope.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump(300);
        Console.WriteLine($"scope reset all on: rows={grid.Items.Count}");
        if (grid.Items.Count != beforeModel)
            throw new InvalidOperationException("scope reset all did not restore rows");
        SaveSnapshot(window, Path.Combine(snapshotDir, "ledger_scope_reset.png"));

        // Engineer deletes Config 1 from the manual list, then adds it back by typing the
        // number. Deletion filters current/history display but does not destroy saved runs.
        int beforeDelete = grid.Items.Count;
        var deletePanel = (StackPanel)window.FindName("ScopeModelsPanel");
        Button? deleteConfig = FindVisualChildren<Button>(deletePanel).FirstOrDefault(b =>
            b.Tag?.ToString() == "4\u001F1" && b.Content?.ToString() == "×");
        if (deleteConfig is null) throw new InvalidOperationException("missing delete button for Config 1 of model 4");
        deleteConfig.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump(300);
        if (grid.Items.Count >= beforeDelete)
            throw new InvalidOperationException("deleting Config 1 did not filter ledger rows");
        var afterDeletePanel = (StackPanel)window.FindName("ScopeModelsPanel");
        if (FindVisualChildren<CheckBox>(afterDeletePanel).Any(c => c.Tag?.ToString() == "4\u001F1"))
            throw new InvalidOperationException("deleted Config 1 switch is still shown");
        var savedAfterDelete = new WeldPointChecker.Core.Ledger.LedgerStore(statePath).Load();
        if (savedAfterDelete.Projects.Any(p => p.Models.Any(m =>
                m.MainCase == "4" && m.Configs.Any(c => c.RawKey == "1"))))
            throw new InvalidOperationException("deleted Config 1 was not removed from persisted scope");
        Console.WriteLine($"Config 1 deleted (model 4): rows {beforeDelete} -> {grid.Items.Count}");
        SaveSnapshot(window, Path.Combine(snapshotDir, "ledger_scope_config_deleted.png"));

        var beforeAddPanel = (StackPanel)window.FindName("ScopeModelsPanel");
        TextBox? addBox = FindVisualChildren<TextBox>(beforeAddPanel).FirstOrDefault(t =>
            t.Tag?.ToString() == "4\u001Fadd");
        Button? addButton = FindVisualChildren<Button>(beforeAddPanel).FirstOrDefault(b =>
            b.Tag?.ToString() == "4\u001Fadd");
        if (addBox is null || addButton is null)
            throw new InvalidOperationException("missing manual add controls for model 4");
        addBox.Text = "1";
        addButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump(300);
        if (grid.Items.Count != beforeDelete)
            throw new InvalidOperationException("re-adding Config 1 did not restore saved history rows");
        var afterAddPanel = (StackPanel)window.FindName("ScopeModelsPanel");
        CheckBox? readded = FindVisualChildren<CheckBox>(afterAddPanel).FirstOrDefault(c =>
            c.Tag?.ToString() == "4\u001F1");
        if (readded is null || readded.IsChecked != true)
            throw new InvalidOperationException("re-added Config 1 is missing or not enabled by default");
        var savedAfterAdd = new WeldPointChecker.Core.Ledger.LedgerStore(statePath).Load();
        if (!savedAfterAdd.Projects.Any(p => p.Models.Any(m =>
                m.MainCase == "4" && m.Configs.Any(c => c.RawKey == "1"))))
            throw new InvalidOperationException("re-added Config 1 was not persisted");
        Console.WriteLine($"Config 1 added back by hand (model 4): rows restored to {grid.Items.Count}");
        SaveSnapshot(window, Path.Combine(snapshotDir, "ledger_scope_config_added.png"));

        // Engineer fills the model code for program number 4. No wrapper-derived T1E is
        // accepted automatically: blank stays "主程序 4" until this box is filled.
        var scopePanelForCode = (StackPanel)window.FindName("ScopeModelsPanel");
        TextBox? codeBox = FindVisualChildren<TextBox>(scopePanelForCode)
            .FirstOrDefault(t => t.Tag?.ToString() == "4");
        if (codeBox is null) throw new InvalidOperationException("missing editable model code box for program 4");
        if (!grid.Items.Cast<LedgerRowView>().Any(r => r.Model == "主程序 4"))
            throw new InvalidOperationException("blank model code should use neutral program number label");
        codeBox.Text = "T1E-手填";
        MethodInfo commitCode = typeof(MainWindow).GetMethod("CommitScopeModelCode",
            BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingMethodException("CommitScopeModelCode");
        commitCode.Invoke(window, [codeBox]);
        Pump(300);
        if (!grid.Items.Cast<LedgerRowView>().Any(r => r.Model == "T1E-手填"))
            throw new InvalidOperationException("engineer-entered model code did not replace the ledger label");
        var savedAfterCode = new WeldPointChecker.Core.Ledger.LedgerStore(statePath).Load();
        if (!savedAfterCode.Projects.Any(p => p.Models.Any(m => m.MainCase == "4" &&
                m.ModelCodeIsManual && m.ModelCode == "T1E-手填")))
            throw new InvalidOperationException("engineer-entered model code was not persisted");
        Console.WriteLine("model code filled for program 4: ledger labels updated and persisted");
        SaveSnapshot(window, Path.Combine(snapshotDir, "ledger_model_code_filled.png"));

        codeBox.Text = "";
        commitCode.Invoke(window, [codeBox]);
        Pump(300);
        if (!grid.Items.Cast<LedgerRowView>().Any(r => r.Model == "主程序 4") ||
            grid.Items.Cast<LedgerRowView>().Any(r => r.Model == "T1E-手填"))
            throw new InvalidOperationException("clearing manual model code did not restore neutral program label");
        Console.WriteLine("model code cleared: neutral 主程序 4 label restored");

        window.Close();
        Dispatcher.CurrentDispatcher.InvokeShutdown();
        return 0;
    }

    private static int RunWorkflowEditorSnapshot(string snapshotDirArg)
    {
        string snapshotDir = Path.GetFullPath(snapshotDirArg);
        Directory.CreateDirectory(snapshotDir);
        var app = new App();
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var window = new WorkflowEditorWindow(WorkflowDefinition.CreateDefault())
        {
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000
        };
        window.Show();
        Pump(250);
        var editorRoot = (FrameworkElement)window.Content;
        var editorFooter = (FrameworkElement)window.FindName("EditorFooter");
        var editorSave = (Button)window.FindName("SaveButton");
        Console.WriteLine($"workflow editor window={window.ActualWidth:F0}x{window.ActualHeight:F0} content={editorRoot.ActualWidth:F0}x{editorRoot.ActualHeight:F0} desired={editorRoot.DesiredSize.Width:F0}x{editorRoot.DesiredSize.Height:F0}");
        Console.WriteLine($"editor footer={editorFooter.ActualWidth:F0}x{editorFooter.ActualHeight:F0} save={editorSave.ActualWidth:F0}x{editorSave.ActualHeight:F0} saveX={editorSave.TranslatePoint(new Point(0,0), editorRoot).X:F0}");
        var rows = (StackPanel)window.FindName("RowsPanel");
        Console.WriteLine($"workflow editor rows={rows.Children.Count}");
        if (rows.Children.Count != WorkflowStepIds.All.Length)
            throw new InvalidOperationException("workflow editor did not render all editable rows");
        SaveSnapshot(window, Path.Combine(snapshotDir, "workflow_editor.png"));

        MethodInfo move = typeof(WorkflowEditorWindow).GetMethod("MoveRow",
            BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingMethodException("MoveRow");
        move.Invoke(window, [0, 1]);
        Pump(100);
        var items = (System.Collections.IEnumerable)(typeof(WorkflowEditorWindow)
            .GetField("_items", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!);
        var labels = items.Cast<object>()
            .Select(item => (string)item.GetType().GetProperty("Label")!.GetValue(item)!)
            .ToList();
        Console.WriteLine("workflow editor after move: " + string.Join(" | ", labels));
        string[] expectedLabels = WorkflowDefinition.CreateDefault().Steps.Select(s => s.Label).ToArray();
        (expectedLabels[0], expectedLabels[1]) = (expectedLabels[1], expectedLabels[0]);
        if (!expectedLabels.SequenceEqual(labels))
            throw new InvalidOperationException("workflow editor move-row did not reorder the definition");
        window.Close();
        Dispatcher.CurrentDispatcher.InvokeShutdown();
        return 0;
    }

    private static void AssertWorkflow(Window window, string expectedPhase, string expectedProgress)
    {
        var phase = (TextBlock)window.FindName("WorkflowPhaseText");
        var progress = (TextBlock)window.FindName("WorkflowProgressText");
        var detail = (TextBlock)window.FindName("WorkflowDetailText");
        var history = (TextBlock)window.FindName("WorkflowHistoryText");
        var steps = (StackPanel)window.FindName("WorkflowStepsPanel");
        Console.WriteLine($"workflow: phase={phase.Text} progress={progress.Text} steps={steps.Children.Count} history={history.Text}");
        if (phase.Text != expectedPhase) throw new InvalidOperationException($"workflow phase {phase.Text} != {expectedPhase}");
        if (progress.Text != expectedProgress) throw new InvalidOperationException($"workflow progress {progress.Text} != {expectedProgress}");
        if (steps.Children.Count != WorkflowStepIds.All.Length)
            throw new InvalidOperationException("workflow state machine did not render every step");
        if (string.IsNullOrWhiteSpace(detail.Text)) throw new InvalidOperationException("workflow detail is empty");
        if (expectedPhase == "已完成" && !history.Text.Contains("核对完成", StringComparison.Ordinal))
            throw new InvalidOperationException("completed workflow history did not include final state");
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (T nested in FindVisualChildren<T>(child)) yield return nested;
        }
    }

    private static void AddAllObservedConfigsViaUi(Window window, string projectSource)
    {
        ProjectAnalysis analysis = new ProjectAnalyzer().Analyze(projectSource);
        foreach (IGrouping<string, RawCheckRow> group in analysis.AllRows.GroupBy(r => r.ModelKey, StringComparer.Ordinal))
        {
            foreach (string raw in group.Select(r => r.RawConfigKey).Distinct(StringComparer.Ordinal)
                         .OrderBy(k => int.TryParse(k, out int n) ? n : int.MaxValue))
            {
                var panel = (StackPanel)window.FindName("ScopeModelsPanel");
                string chipTag = group.Key + "\u001F" + raw;
                if (FindVisualChildren<CheckBox>(panel).Any(c => c.Tag?.ToString() == chipTag)) continue;
                string inputTag = group.Key + "\u001Fadd";
                TextBox? box = FindVisualChildren<TextBox>(panel).FirstOrDefault(t => t.Tag?.ToString() == inputTag);
                Button? add = FindVisualChildren<Button>(panel).FirstOrDefault(b => b.Tag?.ToString() == inputTag);
                if (box is null || add is null)
                    throw new InvalidOperationException("missing manual add controls for main program " + group.Key);
                box.Text = raw;
                add.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Pump(45);
            }
        }
        Console.WriteLine($"manually added observed Configs via UI for {analysis.Robots.Count} robots");
    }

    private static void CommitScopeVariableViaUi(Window window, TextBox box, string value)
    {
        box.Text = value;
        MethodInfo commit = typeof(MainWindow).GetMethod("CommitScopeVariable",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException("MainWindow.CommitScopeVariable");
        commit.Invoke(window, [box]);
        Pump(180);
    }

    private static DragEventArgs CreateDragEventArgs(IDataObject data, Window window)
    {
        ConstructorInfo constructor = typeof(DragEventArgs)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(c => c.GetParameters().Length == 5);
        return (DragEventArgs)constructor.Invoke([
            data, DragDropKeyStates.None, DragDropEffects.Copy, window, new Point(280, 260)
        ]);
    }

    private static void WaitForBusyCycle(Window window, int timeoutMs)
    {
        FieldInfo busyField = typeof(MainWindow).GetField("_isBusy", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException("MainWindow._isBusy");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool sawBusy = false;
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            bool busy = (bool)busyField.GetValue(window)!;
            if (busy) sawBusy = true;
            if (sawBusy && !busy) { Pump(160); return; }
            // A fast check can finish before the first poll observes _isBusy=true.
            // Trust the visible terminal panels in that case instead of waiting for
            // a busy transition that has already come and gone.
            if (!busy)
            {
                var result = window.FindName("ResultPanel") as FrameworkElement;
                var error = window.FindName("ErrorPanel") as FrameworkElement;
                var notice = window.FindName("ScopeNoticeBorder") as FrameworkElement;
                if (result?.Visibility == Visibility.Visible ||
                    error?.Visibility == Visibility.Visible ||
                    notice?.Visibility == Visibility.Visible)
                {
                    Pump(160);
                    return;
                }
            }
            Pump(30);
        }
        throw new TimeoutException("window did not finish the drop-triggered check in time");
    }

    private static void WaitForNewOutputAndIdle(Window window, string outputDir, int beforeCount, int timeoutMs)
    {
        FieldInfo busyField = typeof(MainWindow).GetField("_isBusy", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException("MainWindow._isBusy");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            Pump(20);
            bool hasNewOutput = Directory.GetFiles(outputDir, "*.xlsx").Length > beforeCount;
            bool busy = (bool)busyField.GetValue(window)!;
            if (hasNewOutput && !busy) { Pump(160); return; }
        }
        throw new TimeoutException("WM_DROPFILES run did not finish in time");
    }

    private static IntPtr CreateDropFilesHandle(string path)
    {
        const uint GMEM_MOVEABLE = 0x0002;
        const uint GMEM_ZEROINIT = 0x0040;
        byte[] pathBytes = Encoding.Unicode.GetBytes(path + "\0\0");
        byte[] header = new byte[20];
        BitConverter.GetBytes((uint)20).CopyTo(header, 0);   // DROPFILES.pFiles
        BitConverter.GetBytes(1).CopyTo(header, 16);         // DROPFILES.fWide = TRUE
        IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (UIntPtr)(uint)(header.Length + pathBytes.Length));
        if (hGlobal == IntPtr.Zero) throw new InvalidOperationException("GlobalAlloc failed: " + Marshal.GetLastWin32Error());
        IntPtr pointer = GlobalLock(hGlobal);
        if (pointer == IntPtr.Zero) throw new InvalidOperationException("GlobalLock failed: " + Marshal.GetLastWin32Error());
        try
        {
            Marshal.Copy(header, 0, pointer, header.Length);
            Marshal.Copy(pathBytes, 0, IntPtr.Add(pointer, header.Length), pathBytes.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
        return hGlobal;
    }

    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(15, milliseconds))
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void SaveSnapshot(Window window, string path)
    {
        if (window.Content is not FrameworkElement root) throw new InvalidOperationException("window content missing");
        root.UpdateLayout();
        int width = Math.Max(1, (int)Math.Ceiling(root.ActualWidth));
        int height = Math.Max(1, (int)Math.Ceiling(root.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(path);
        encoder.Save(stream);
        Console.WriteLine($"snapshot {Path.GetFileName(path)} {width}x{height}");
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);
}
