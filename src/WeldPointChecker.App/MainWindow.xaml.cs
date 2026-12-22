using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using WeldPointChecker.Core;
using WeldPointChecker.Core.Analysis;
using WeldPointChecker.Core.Excel;
using WeldPointChecker.Core.Ledger;
using WeldPointChecker.Core.Pipeline;
using WeldPointChecker.Core.Text;
using WeldPointChecker.Core.Workflow;
using WeldPointChecker.Core.Workspace;

namespace WeldPointChecker.App;

public partial class MainWindow : Window
{
    private readonly LaunchOptions _launch;
    private readonly CheckService _service = new();
    private LedgerStore _store;
    private WorkflowStore _workflowStore;
    private FactoryWorkspace? _workspace;
    private readonly WorkspaceLocator _workspaceLocator = new();
    private readonly WorkflowStateMachine _workflow = new();
    private WorkflowDefinition _workflowDefinition;
    private LedgerState _state;
    private string _outputDirectory;
    private CheckOutcome? _lastOutcome;
    private ProjectLedger? _selectedProject;
    private string? _selectedStation;
    private List<LedgerSheetView> _ledgerSheets = [];
    private bool _isBusy;
    private DateTime _lastDragOverLogUtc = DateTime.MinValue;
    private TextBlock? _analysisRulesStatusText;
    private const int WmDropFiles = 0x0233;

    public MainWindow(LaunchOptions launch) : this(launch, workspace: null) { }

    public MainWindow(LaunchOptions launch, FactoryWorkspace? workspace)
    {
        InitializeComponent();
        Title = $"{AppInfo.ProductName} v{AppInfo.Version} · {AppInfo.ProductNameEnglish}";
        _launch = launch;
        _workspace = workspace;
        bool unbound = workspace is null && string.IsNullOrWhiteSpace(launch.StatePath);
        string statePath = unbound
            ? Path.Combine(Path.GetTempPath(), "weld-point-unbound-" + Guid.NewGuid().ToString("N") + ".json")
            : launch.StatePath ?? workspace!.StatePath;
        _store = new LedgerStore(statePath, workspace?.RootPath);
        _workflowStore = new WorkflowStore(unbound
            ? Path.Combine(Path.GetTempPath(), "weld-point-unbound-" + Guid.NewGuid().ToString("N") + ".json")
            : WorkspaceWorkflowPath(statePath, workspace));
        _workflowDefinition = _workflowStore.Load();
        if (!unbound && !File.Exists(_workflowStore.WorkflowPath))
        {
            try { _workflowStore.Save(_workflowDefinition); } catch { /* optional presentation preference */ }
        }
        _state = unbound ? new LedgerState() : _store.Load();
        _outputDirectory = Path.GetFullPath(
            launch.OutputDirectory
            ?? _state.OutputDirectory
            ?? _workspace?.OutputDirectory
            ?? CheckService.DefaultOutputDirectory);

        // Register on the window with handledEventsToo=true. Some inner WPF controls
        // (DataGrid, ScrollViewer, TextBox-like templates) mark drag events handled, which
        // used to make a drop over their area silently disappear.
        AddHandler(DragDrop.DragEnterEvent, new DragEventHandler(Window_DragOver), true);
        AddHandler(DragDrop.DragOverEvent, new DragEventHandler(Window_DragOver), true);
        AddHandler(DragDrop.DragLeaveEvent, new DragEventHandler(Window_DragLeave), true);
        AddHandler(DragDrop.DropEvent, new DragEventHandler(Window_Drop), true);

        UpdateOutputBar();
        RefreshFileMenu();
        RefreshRecentButton();
        RenderWorkflowPanel();
        RenderScopePanel();
    }

    private static string WorkspaceWorkflowPath(string statePath, FactoryWorkspace? workspace) =>
        workspace is not null ? workspace.WorkflowPath : WorkflowStore.PathForState(statePath);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
            // Independent Explorer drop fallback. This is separate from WPF's OLE drop
            // target and still works if WPF routes a drop over an inner control away.
            DragAcceptFiles(source.Handle, true);
            DarkTitleBar.Apply(source.Handle);
            LogDrag($"OnSourceInitialized hwnd=0x{source.Handle.ToInt64():X}; DragAcceptFiles=true");
        }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        EnableDropOnVisualTree(this);
        LogDrag("Loaded: AllowDrop enabled on the full visual tree");
        if (!string.IsNullOrWhiteSpace(_launch.InputPath))
        {
            await RunCheckAsync(_launch.InputPath);
        }
        else
        {
            HydrateScopeCatalogs();
            ShowMostRecentLedger();
        }
    }

    /// <summary>
    /// Existing ledgers created before v1.4 only stored models that had welding rows. Refresh
    /// the choice catalogue from the real MAIN/I001 branches so disabled-but-present models
    /// are visible as switches. This never changes the engineer's disabled/enabled selection.
    /// </summary>
    private void HydrateScopeCatalogs()
    {
        bool changed = false;
        foreach (ProjectLedger project in _state.Projects.Where(p => p.Runs.Count > 0))
        {
            string source = project.Runs[^1].SourcePath;
            if (!Directory.Exists(source)) continue;
            try
            {
                project.Scope ??= new ProjectScopeSettings();
                project.Scope.Normalize();
                string sourcePath = Path.GetFullPath(source);
                if (!string.Equals(project.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase))
                {
                    project.SourcePath = sourcePath;
                    changed = true;
                }
                if (project.Scope.MainProgramsManual) continue;
                foreach (ScopeModelCandidate candidate in ProjectAnalyzer.DiscoverModelCatalog(
                             source, project.Scope.MainProgramVariable,
                             project.Scope.AnalysisRules.CloneNormalized()))
                {
                    ModelGroupLedger? group = project.Models.FirstOrDefault(m =>
                        string.Equals(m.Key, candidate.ModelKey, StringComparison.Ordinal));
                    if (group is null)
                    {
                        group = new ModelGroupLedger
                        {
                            Key = candidate.ModelKey,
                            MainCase = candidate.MainCase,
                            Name = candidate.ModelName
                        };
                        project.Models.Add(group);
                        changed = true;
                    }
                    group.NormalizeLabel();
                }
            }
            catch { /* source archive/moved: keep the already persisted choices */ }
        }
        if (changed)
        {
            try { _store.Save(_state); } catch { /* choices can be refreshed by the next check */ }
        }
    }

    private void ShowIdle()
    {
        _workflow.ResetToIdle();
        RenderWorkflowPanel();
        IdlePanel.Visibility = Visibility.Visible;
        BusyPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        DropTitle.Text = "把机器人工程拖到这里";
        ScopeNoticeBorder.Visibility = Visibility.Collapsed;
        ScopeNoticeText.Text = "";
        ScopeRunButton.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// The project has been analysed (main programs are known) but the current Config list
    /// and switch selection yields no ledger rows.
    /// Keep the scope editor reachable and offer an explicit re-run instead of a dead end.
    /// </summary>
    private void ShowScopeSetup(ProjectLedger project, string? notice = null)
    {
        _selectedProject = project;
        IdlePanel.Visibility = Visibility.Visible;
        BusyPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        DropTitle.Text = "请检查 Config 核对范围";
        ScopeNoticeText.Text = notice ?? (project.Models.All(m => m.Configs.Count == 0)
            ? "Config 列表为空。请点「恢复默认范围」或「按工程自动填充」，然后点击「按当前范围核对」。"
            : project.Runs.Count == 0
                ? "尚未生成核对表。请在右侧检查范围后，点击「按当前范围核对」。"
                : "当前范围下没有可显示的台账行。请检查范围，或点「按工程自动填充」后重新核对；历史轮次不会被删除。");
        ScopeNoticeBorder.Visibility = Visibility.Visible;
        ScopeRunButton.Visibility = !_isBusy && !string.IsNullOrWhiteSpace(project.SourcePath)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ScopeRunButton.IsEnabled = !_isBusy && !string.IsNullOrWhiteSpace(project.SourcePath);
        RenderScopePanel();
        RefreshRecentButton();
    }

    private async void ScopeRunButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedProject is null) return;
        string? source = _selectedProject.SourcePath;
        if (string.IsNullOrWhiteSpace(source))
        {
            ShowError("当前工程缺少可重新核对的原工程路径。请重新选择工程文件夹或压缩包。");
            return;
        }
        await RunCheckAsync(source);
    }

    private void ShowBusy(string inputPath)
    {
        IdlePanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        BusyPanel.Visibility = Visibility.Visible;
        string displayName = InputDisplayName(inputPath);
        BusyTitle.Text = "正在核对「" + displayName + "」…";
        BusyDetail.Text = "正在读取机器人工程 …";
    }

    private static string InputDisplayName(string inputPath)
    {
        string displayName = inputPath;
        try { displayName = Path.GetFileName(Path.TrimEndingDirectorySeparator(inputPath)); }
        catch { /* keep the full input as display name */ }
        return string.IsNullOrWhiteSpace(displayName) ? inputPath : displayName;
    }

    private void ShowError(string message)
    {
        IdlePanel.Visibility = Visibility.Collapsed;
        BusyPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Visible;
        ErrorText.Text = message;
        ErrorBackButton.Visibility = _state.Projects.Any(p => p.Runs.Count > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ShowMostRecentLedger(ProjectLedger? preferred = null)
    {
        var projects = _state.Projects.Where(p => p.Runs.Count > 0).ToList();
        if (projects.Count == 0)
        {
            ProjectLedger? pending = preferred is { Runs.Count: 0, Models.Count: > 0 }
                ? preferred
                : _state.Projects
                    .Where(p => p.Models.Count > 0 && !string.IsNullOrWhiteSpace(p.SourcePath))
                    .OrderByDescending(p => p.CreatedAt, StringComparer.Ordinal)
                    .FirstOrDefault();
            if (pending is not null)
            {
                _workflow.ResetToIdle("等待工程师设置 Config 范围");
                RenderWorkflowPanel();
                ShowScopeSetup(pending);
                return;
            }
            _selectedProject = null;
            ShowIdle();
            RenderScopePanel();
            return;
        }

        ProjectLedger? project = preferred is { Runs.Count: > 0 } ? preferred : null;
        project ??= projects.FirstOrDefault(p => p.Runs.Any(r =>
            string.Equals(r.OutputPath, _state.LastWorkbookPath, StringComparison.OrdinalIgnoreCase)));
        project ??= projects.OrderByDescending(p => ParseRunTimestamp(p.Runs[^1].Timestamp)).First();
        _workflow.ResetToIdle("历史台账已保存，等待导入下一个工程");
        RenderWorkflowPanel();
        ShowLedger(project, null, null);
    }

    private static DateTimeOffset ParseRunTimestamp(string value) =>
        DateTimeOffset.TryParse(value, out DateTimeOffset parsed) ? parsed : DateTimeOffset.MinValue;

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static bool SameSourcePath(string? left, string right)
    {
        if (string.IsNullOrWhiteSpace(left)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void ShowLedger(ProjectLedger project, CheckOutcome? outcome, string? requestedStation)
    {
        if (outcome is not null && !project.Runs.Any(r => SamePath(r.OutputPath, outcome.WorkbookPath)))
            outcome = null;
        _selectedProject = project;
        _ledgerSheets = BuildLedgerSheets(project);
        if (_ledgerSheets.Count == 0 || project.Runs.Count == 0)
        {
            ShowScopeSetup(project, project.Runs.Count == 0 || project.Models.All(m => m.Configs.Count == 0)
                ? null
                : "当前已添加/启用的 Config 与已保存台账没有匹配行。请检查 Config 编号和开关，再点击「按当前范围核对」。");
            return;
        }

        string station = requestedStation ?? _selectedStation ?? _ledgerSheets[0].Name;
        if (_ledgerSheets.All(s => !string.Equals(s.Name, station, StringComparison.OrdinalIgnoreCase)))
            station = _ledgerSheets[0].Name;
        _selectedStation = station;

        IdlePanel.Visibility = Visibility.Collapsed;
        BusyPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Visible;

        RunLedger latestRun = project.Runs[^1];
        bool justCompleted = outcome is not null;

        IReadOnlyList<string> shownWarnings = outcome?.Warnings ?? LoadAuditWarnings(latestRun.AuditPath);
        if (shownWarnings.Count > 0)
        {
            string first = shownWarnings.FirstOrDefault(w => w.Contains("无法确认焊点数", StringComparison.Ordinal))
                           ?? shownWarnings[0];
            if (first.Length > 110) first = first[..110] + " …";
            WarningText.Text =
                $"{(justCompleted ? "解析提示" : "上次核对提示（已保存）")} {shownWarnings.Count} 条：{first}  （详细依据见核对明细 JSON）";
            WarningText.ToolTip = string.Join("\n", shownWarnings.Take(20));
            WarningBanner.Visibility = Visibility.Visible;
        }
        else
        {
            WarningBanner.Visibility = Visibility.Collapsed;
            WarningText.Text = "";
        }

        _outputDirectory = outcome?.OutputDirectory ?? _state.OutputDirectory ?? _outputDirectory;
        UpdateOutputBar();
        BuildProjectTabs(project);
        BuildStationTabs(station);
        BuildRunChips(project);
        RenderLedgerStation(station);
        RenderScopePanel();
        RefreshRecentButton();
    }

    private static IReadOnlyList<string> LoadAuditWarnings(string auditPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(auditPath) || !File.Exists(auditPath)) return [];
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(auditPath));
            if (!document.RootElement.TryGetProperty("提示", out JsonElement hints) || hints.ValueKind != JsonValueKind.Array)
                return [];
            return hints.EnumerateArray()
                .Select(item => item.TryGetProperty("信息", out JsonElement info) ? info.GetString() : null)
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .Select(text => text!)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private void BuildProjectTabs(ProjectLedger selected)
    {
        ProjectTabsPanel.Children.Clear();
        var projects = _state.Projects
            .Where(p => p.Runs.Count > 0)
            .OrderByDescending(p => ParseRunTimestamp(p.Runs[^1].Timestamp))
            .ToList();
        foreach (ProjectLedger project in projects)
        {
            bool isSelected = string.Equals(project.Signature, selected.Signature, StringComparison.OrdinalIgnoreCase);
            var button = new Button
            {
                Content = $"{project.LineName} · {project.Runs.Count} 轮",
                Style = (Style)FindResource(isSelected ? "AccentButton" : "SecondaryButton"),
                FontSize = 11.5,
                Padding = new Thickness(12, 5, 12, 5),
                Margin = new Thickness(0, 0, 6, 0),
                Tag = project,
                ToolTip = $"查看 {project.LineName} 的保存台账（{project.Runs.Count} 轮）"
            };
            button.Click += ProjectTab_Click;
            ProjectTabsPanel.Children.Add(button);
        }
    }

    private void ProjectTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ProjectLedger project }) return;
        CheckOutcome? outcome = _lastOutcome is not null &&
                                project.Runs.Count > 0 &&
                                SamePath(project.Runs[^1].OutputPath, _lastOutcome.WorkbookPath)
            ? _lastOutcome
            : null;
        _selectedStation = null;
        ShowLedger(project, outcome, null);
    }

    private void BuildStationTabs(string selectedName)
    {
        StationTabsPanel.Children.Clear();
        foreach (LedgerSheetView sheet in _ledgerSheets)
        {
            bool isSelected = string.Equals(sheet.Name, selectedName, StringComparison.OrdinalIgnoreCase);
            var button = new Button
            {
                Content = sheet.Name,
                Style = (Style)FindResource(isSelected ? "AccentButton" : "SecondaryButton"),
                FontSize = 11.5,
                Padding = new Thickness(14, 5, 14, 5),
                Margin = new Thickness(0, 0, 6, 0),
                Tag = sheet.Name,
                ToolTip = $"切换到工位 {sheet.Name}（{sheet.Rows.Count} 行）"
            };
            button.Click += StationTab_Click;
            StationTabsPanel.Children.Add(button);
        }
    }

    private void StationTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || _selectedProject is null) return;
        CheckOutcome? outcome = _lastOutcome is not null &&
                                SamePath(_selectedProject.Runs[^1].OutputPath, _lastOutcome.WorkbookPath)
            ? _lastOutcome
            : null;
        ShowLedger(_selectedProject, outcome, name);
    }

    private void BuildRunChips(ProjectLedger project)
    {
        RunChipsPanel.Children.Clear();
        for (int i = 0; i < project.Runs.Count; i++)
        {
            RunLedger run = project.Runs[i];
            bool isLatest = i == project.Runs.Count - 1;
            var button = new Button
            {
                Content = $"第 {i + 1} 轮 · {run.Label}",
                Style = (Style)FindResource(isLatest ? "AccentButton" : "SecondaryButton"),
                FontSize = 11.5,
                Padding = new Thickness(11, 5, 11, 5),
                Margin = new Thickness(0, 0, 6, 0),
                Tag = run,
                ToolTip = $"{run.Timestamp}\n{run.OutputPath}\n点击打开该轮 Excel 快照"
            };
            button.Click += RunChip_Click;
            RunChipsPanel.Children.Add(button);
        }
    }

    private void RunChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RunLedger run }) return;
        if (!File.Exists(run.OutputPath))
        {
            MessageBox.Show(this, "这一轮的快照文件已不在原位置：\n" + run.OutputPath +
                                  "\n\n台账数据仍保存在本机，可点「打开核对表」查看最新快照。",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        OpenWithShell(run.OutputPath, run.AuditPath);
    }

    private void RenderLedgerStation(string stationName)
    {
        if (_selectedProject is null) return;
        LedgerSheetView? sheet = _ledgerSheets.FirstOrDefault(s =>
            string.Equals(s.Name, stationName, StringComparison.OrdinalIgnoreCase));
        if (sheet is null) return;
        _selectedStation = sheet.Name;

        PreviewGrid.Columns.Clear();
        PreviewGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "Robot",
            Binding = new Binding(nameof(LedgerRowView.RobotText)),
            Width = new DataGridLength(155)
        });
        PreviewGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "主车型",
            Binding = new Binding(nameof(LedgerRowView.ModelText)),
            Width = new DataGridLength(175)
        });
        PreviewGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "Config",
            Binding = new Binding(nameof(LedgerRowView.Config)),
            Width = new DataGridLength(88)
        });

        for (int i = 0; i < _selectedProject.Runs.Count; i++)
        {
            RunLedger run = _selectedProject.Runs[i];
            var header = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            header.Children.Add(new TextBlock
            {
                Text = run.Label,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            header.Children.Add(new TextBlock
            {
                Text = "焊点数量",
                FontSize = 10.5,
                Opacity = 0.88,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0)
            });
            PreviewGrid.Columns.Add(new DataGridTextColumn
            {
                Header = header,
                Binding = new Binding($"Cells[{i}]"),
                Width = new DataGridLength(1, DataGridLengthUnitType.Star),
                MinWidth = 132,
                MaxWidth = 260,
                HeaderStyle = (Style)FindResource("PreviewHeaderStyle")
            });
        }

        PreviewGrid.ItemsSource = sheet.Rows;
        PreviewSummaryText.Text =
            $"工作表 {sheet.Name} · {sheet.Rows.Count} 行 · {_selectedProject.Runs.Count} 轮核对";
    }

    private static List<LedgerSheetView> BuildLedgerSheets(ProjectLedger project)
    {
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        List<RunLedger> runs = ScopeFilter.FilterRuns(project.Runs, project, scope);
        var stationNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (RunLedger run in runs)
        {
            foreach (string station in run.Stations)
                if (!string.IsNullOrWhiteSpace(station)) stationNames.Add(station);
            foreach (string cellKey in run.Counts.Keys)
            {
                string[] parts = cellKey.Split('\u001F');
                if (parts.Length == 4 && !string.IsNullOrWhiteSpace(parts[0])) stationNames.Add(parts[0]);
            }
        }

        var modelsByKey = project.Models.ToDictionary(m => m.Key, StringComparer.Ordinal);
        var result = new List<LedgerSheetView>();
        foreach (string station in stationNames.OrderBy(s => s, NaturalStringComparer.Instance))
        {
            var builders = new Dictionary<string, LedgerRowBuilder>(StringComparer.Ordinal);
            for (int runIndex = 0; runIndex < runs.Count; runIndex++)
            {
                foreach ((string cellKey, int count) in runs[runIndex].Counts)
                {
                    string[] parts = cellKey.Split('\u001F');
                    if (parts.Length != 4 ||
                        !string.Equals(parts[0], station, StringComparison.OrdinalIgnoreCase) ||
                        !int.TryParse(parts[3], out int lane))
                        continue;
                    // Model keys are the MAIN CASE value; use separators that cannot occur in it.
                    string rowKey = parts[1] + "\u001E" + parts[2] + "\u001E" + lane;
                    if (!builders.TryGetValue(rowKey, out LedgerRowBuilder? builder))
                    {
                        builder = new LedgerRowBuilder
                        {
                            Robot = parts[1],
                            ModelKey = parts[2],
                            Lane = lane,
                            Cells = new int?[runs.Count]
                        };
                        builders[rowKey] = builder;
                    }
                    builder.Cells[runIndex] = count;
                }
            }

            var ordered = builders.Values
                .OrderBy(b => b.Robot, NaturalStringComparer.Instance)
                .ThenBy(b => modelsByKey.TryGetValue(b.ModelKey, out ModelGroupLedger? model) ? model.MainCase : b.ModelKey,
                    NaturalStringComparer.Instance)
                .ThenBy(b => b.Lane)
                .ToList();
            var rows = new List<LedgerRowView>(ordered.Count);
            string previousRobot = "";
            string previousModel = "";
            foreach (LedgerRowBuilder builder in ordered)
            {
                string modelDisplay = modelsByKey.TryGetValue(builder.ModelKey, out ModelGroupLedger? modelInfo)
                    ? modelInfo.DisplayName
                    : builder.ModelKey;
                bool newRobot = !string.Equals(builder.Robot, previousRobot, StringComparison.Ordinal);
                bool newModel = newRobot || !string.Equals(builder.ModelKey, previousModel, StringComparison.Ordinal);
                rows.Add(new LedgerRowView
                {
                    Robot = builder.Robot,
                    RobotText = newRobot ? builder.Robot : "",
                    Model = modelDisplay,
                    ModelText = newModel ? modelDisplay : "",
                    Config = builder.Lane,
                    Cells = builder.Cells
                });
                previousRobot = builder.Robot;
                previousModel = builder.ModelKey;
            }
            if (rows.Count > 0)
                result.Add(new LedgerSheetView { Name = station, Rows = rows });
        }
        return result;
    }

    private sealed class LedgerRowBuilder
    {
        public string Robot { get; init; } = "";
        public string ModelKey { get; init; } = "";
        public int Lane { get; init; }
        public int?[] Cells { get; init; } = Array.Empty<int?>();
    }

    private async Task RunCheckAsync(string inputPath)
    {
        if (_isBusy) return;
        if (_workspace is null && string.IsNullOrWhiteSpace(_launch.StatePath))
        {
            MessageBox.Show(this,
                "请先打开工厂数据目录：点左上角「文件」→「新建工厂目录…」或「打开工厂目录…」。\n\n" +
                "每个工厂目录独立保存台账、流程与核对结果，之后可把整个目录压缩交给同事继续使用。",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _isBusy = true;
        RefreshRecentButton();
        HideDragOverlay();
        ShowBusy(inputPath);
        _workflow.Begin(InputDisplayName(inputPath));
        RenderWorkflowPanel();
        RenderScopePanel();
        try
        {
            var options = new CheckOptions
            {
                OutputDirectory = _outputDirectory,
                StatePath = _launch.StatePath ?? _workspace?.StatePath,
                DataDirectory = _workspace?.RootPath,
                LineName = _launch.LineName
            };
            var progress = new Progress<string>(message =>
            {
                if (_isBusy) BusyDetail.Text = message;
            });
            var stageProgress = new Progress<WorkflowSignal>(signal =>
            {
                if (!_isBusy) return;
                _workflow.Enter(signal.StepId, signal.Detail);
                RenderWorkflowPanel();
            });
            CheckOutcome outcome = await Task.Run(() => _service.Run(inputPath, options, progress, default, stageProgress));
            _lastOutcome = outcome;
            _state = _store.Load();
            _outputDirectory = outcome.OutputDirectory;
            ProjectLedger? ledgerProject = _state.Projects.FirstOrDefault(p =>
                p.Runs.Any(r => string.Equals(r.OutputPath, outcome.WorkbookPath, StringComparison.OrdinalIgnoreCase)));
            if (ledgerProject is null)
            {
                _workflow.Fail("核对表已生成，但本轮没有写入本机台账。");
                RenderWorkflowPanel();
                ShowError("核对表已生成，但本机台账中没有找到这次记录，无法显示历史台账。\n\n" + outcome.WorkbookPath);
            }
            else
            {
                _selectedStation = null;
                _workflow.Complete("本轮已写入台账；右侧已追加最新一轮列，可继续导入下一个工程。");
                ShowLedger(ledgerProject, outcome, null);
                RenderWorkflowPanel();
            }
        }
        catch (ScopeConfigurationException ex)
        {
            _workflow.ResetToIdle("等待工程师设置 Config 范围");
            RenderWorkflowPanel();
            _state = _store.Load();
            ProjectLedger? setup = _state.Projects
                .Where(p => SameSourcePath(p.SourcePath, inputPath))
                .OrderByDescending(p => p.CreatedAt, StringComparer.Ordinal)
                .FirstOrDefault();
            if (setup is not null) ShowScopeSetup(setup, ex.Message);
            else ShowError(ex.Message);
        }
        catch (WeldInputException ex)
        {
            _workflow.Fail(ex.Message);
            RenderWorkflowPanel();
            ShowError(ex.Message);
        }
        catch (Exception ex)
        {
            LogError(ex);
            _workflow.Fail(ex.Message);
            RenderWorkflowPanel();
            ShowError(
                "核对过程中出现异常：\n" + ex.Message +
                "\n\n请确认工程文件未被其他程序占用，然后重新拖入工程重试。如仍失败，可查看 %LOCALAPPDATA%\\WeldPointChecker\\logs\\error.log。");
        }
        finally
        {
            _isBusy = false;
            RefreshRecentButton();
            RenderScopePanel();
        }
    }

    private void EditWorkflow_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var editor = new WorkflowEditorWindow(_workflowDefinition) { Owner = this };
        if (editor.ShowDialog() != true || editor.Result is null) return;
        try
        {
            _workflowStore.Save(editor.Result);
            _workflowDefinition = editor.Result;
            RenderWorkflowPanel();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "工作流程配置未能保存：\n" + ex.Message, AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static SolidColorBrush WorkflowBrush(string hex) =>
        (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (T descendant in FindVisualChildren<T>(child)) yield return descendant;
        }
    }

    private void RenderScopePanel()
    {
        if (ScopeModelsPanel is null) return;
        ScopeModelsPanel.Children.Clear();
        if (_selectedProject is null || _selectedProject.Models.Count == 0)
        {
            ScopeSummaryText.Text = "尚未选择工程";
            ScopeSummaryText.Foreground = WorkflowBrush("#C9A96A");
            MainProgramVariableBox.Text = ScopeVariableNames.DefaultMainProgramVariable;
            ConfigVariableBox.Text = ScopeVariableNames.DefaultConfigVariable;
            MainProgramVariableBox.IsEnabled = false;
            ConfigVariableBox.IsEnabled = false;
            ScopeVariableStatusText.Text =
                $"默认变量：{ScopeVariableNames.DefaultMainProgramVariable} / {ScopeVariableNames.DefaultConfigVariable}；选择工程后可修改。";
            RenderStaticAnalysisRules(StaticAnalysisRules.Default, editable: false);
            ScopePresetStatusText.Text =
                "默认主程序号 1–16（byte，0–255）；每个默认 Config 为位地址 1、2、4、8、16、32、64、128。选择工程后优先按实际工程自动填充。";
            ScopeResetButton.IsEnabled = false;
            ScopeDefaultsButton.IsEnabled = false;
            ScopeAutoFillButton.IsEnabled = false;
            ScopeRerunButton.IsEnabled = false;
            ScopeModelsPanel.Children.Add(new TextBlock
            {
                Text = "未设置主程序号 / Config 时，先使用默认预设；工程分析后按实际工程发现的主程序号与 Config 值自动反向填充。工程师可继续手动增删、启用或停用，手动修改后不再自动覆盖对应列表。",
                FontSize = 12,
                Foreground = WorkflowBrush("#949DAA"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19
            });
            return;
        }

        ProjectLedger project = _selectedProject;
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        MainProgramVariableBox.Text = scope.MainProgramVariable;
        ConfigVariableBox.Text = scope.ConfigVariable;
        MainProgramVariableBox.IsEnabled = !_isBusy;
        ConfigVariableBox.IsEnabled = !_isBusy;
        bool usesDefaults =
            string.Equals(scope.MainProgramVariable, ScopeVariableNames.DefaultMainProgramVariable, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(scope.ConfigVariable, ScopeVariableNames.DefaultConfigVariable, StringComparison.OrdinalIgnoreCase);
        ScopeVariableStatusText.Text = usesDefaults
            ? $"默认变量：{ScopeVariableNames.DefaultMainProgramVariable} / {ScopeVariableNames.DefaultConfigVariable}。修改后重新核对生效。"
            : $"当前变量：{scope.MainProgramVariable} / {scope.ConfigVariable}。修改后重新核对生效。";
        RenderStaticAnalysisRules(scope.AnalysisRules, editable: !_isBusy);
        ScopeRerunButton.IsEnabled = !_isBusy && !string.IsNullOrWhiteSpace(project.SourcePath);
        List<ModelGroupLedger> models = project.Models
            .OrderBy(m => m.MainCase, NaturalStringComparer.Instance)
            .ThenBy(m => m.DisplayName, NaturalStringComparer.Instance).ToList();
        int enabledModels = models.Count(m => scope.IsModelEnabled(m.Key));
        int totalConfigs = models.Sum(m => m.Configs.Count);
        int enabledConfigs = models.Sum(m =>
            m.Configs.Count(c => scope.IsConfigEnabled(m.Key, c.RawKey)));
        ScopeSummaryText.Text =
            $"{project.LineName} · 主程序号 {enabledModels}/{models.Count} · Config {enabledConfigs}/{totalConfigs} 已启用";
        ScopeSummaryText.Foreground = WorkflowBrush("#ABB3BE");
        string mainSource = scope.MainProgramsManual ? "手动" : "自动";
        string configSource = scope.ConfigsManual ? "手动" : "自动";
        ScopePresetStatusText.Text =
            $"范围来源：主程序号·{mainSource}，Config·{configSource}（byte，0–255）。" +
            "自动列表在每次核对前按实际工程反向填充；手动列表只保留你填写/删除后的结果。" +
            "默认：主程序号 1–16，Config 位地址 1、2、4、8、16、32、64、128。";
        ScopeResetButton.IsEnabled = !_isBusy &&
                                     (scope.DisabledModels.Count > 0 ||
                                      scope.DisabledConfigs.Values.Any(list => list.Count > 0));
        ScopeDefaultsButton.IsEnabled = !_isBusy;
        ScopeAutoFillButton.IsEnabled = !_isBusy;

        foreach (ModelGroupLedger model in models)
        {
            bool modelEnabled = scope.IsModelEnabled(model.Key);
            var card = new Border
            {
                Background = WorkflowBrush(modelEnabled ? "#282D35" : "#23272E"),
                BorderBrush = WorkflowBrush(modelEnabled ? "#31373F" : "#2A3038"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(13),
                Padding = new Thickness(8, 8, 8, 5),
                Margin = new Thickness(0, 0, 0, 8)
            };
            var stack = new StackPanel();
            var modelCheck = new CheckBox
            {
                Content = model.ProgramLabel,
                IsChecked = modelEnabled,
                Style = (Style)FindResource("ModelScopeCheckStyle"),
                Tag = model.Key,
                IsEnabled = !_isBusy,
                ToolTip = modelEnabled
                    ? "主程序号开关：开启。点击关闭后，该主程序号下全部 Config 不参与核对（不会删除已添加的 Config）。"
                    : "主程序号开关：已关闭。点击开启。"
            };
            modelCheck.Click += ScopeModelToggle_Click;
            var modelHeader = new DockPanel { LastChildFill = true };
            var removeModelButton = new Button
            {
                Content = "×",
                Style = (Style)FindResource("ConfigRemoveButtonStyle"),
                Tag = model.Key,
                IsEnabled = !_isBusy,
                Width = 18,
                Height = 18,
                Margin = new Thickness(5, 0, 0, 0),
                ToolTip = $"删除主程序号 {model.MainCase} 及其 Config 范围设置（历史轮次保留）。"
            };
            removeModelButton.Click += ScopeModelDelete_Click;
            DockPanel.SetDock(removeModelButton, Dock.Right);
            modelHeader.Children.Add(removeModelButton);
            modelHeader.Children.Add(modelCheck);
            stack.Children.Add(modelHeader);

            var codeRow = new DockPanel { Margin = new Thickness(3, 2, 3, 5), LastChildFill = true };
            codeRow.Children.Add(new TextBlock
            {
                Text = "车型代号",
                Width = 55,
                FontSize = 10.5,
                Foreground = WorkflowBrush("#949DAA"),
                VerticalAlignment = VerticalAlignment.Center
            });
            var codeBox = new TextBox
            {
                Text = model.ModelCode ?? "",
                Tag = model.Key,
                MaxLength = 30,
                FontSize = 11.5,
                Padding = new Thickness(6, 3, 6, 3),
                Foreground = WorkflowBrush("#DDE1E7"),
                Background = WorkflowBrush("#171A1E"),
                BorderBrush = WorkflowBrush("#3D444E"),
                BorderThickness = new Thickness(1),
                IsEnabled = !_isBusy,
                ToolTip = "工程师手动填写：该主程序号对应的车型代号。留空时显示“主程序 N”；填写后台账/Excel 的主车型列使用这里的代号。"
            };
            codeBox.LostKeyboardFocus += ScopeModelCode_LostFocus;
            codeBox.KeyDown += ScopeModelCode_KeyDown;
            codeRow.Children.Add(codeBox);
            stack.Children.Add(codeRow);

            int configsOn = model.Configs.Count(c => scope.IsConfigEnabled(model.Key, c.RawKey));
            string lastRunHint = "";
            if (project.Runs.Count > 0)
            {
                var modelRows = project.Runs[^1].Counts.Keys
                    .Select(key => key.Split('\u001F'))
                    .Where(parts => parts.Length == 4 &&
                                    string.Equals(parts[2], model.Key, StringComparison.Ordinal))
                    .ToList();
                if (modelRows.Count > 0)
                {
                    string[] robots = modelRows.Select(parts => parts[1])
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(name => name, NaturalStringComparer.Instance)
                        .ToArray();
                    string robotDetail = robots.Length <= 3 ? $"（{string.Join("、", robots)}）" : "";
                    lastRunHint = $" · 最近核对 {modelRows.Count} 行 / {robots.Length} 台{robotDetail}";
                }
                else
                {
                    lastRunHint = " · 最近核对 0 行";
                }
            }
            var configSummary = new TextBlock
            {
                Text = model.Configs.Count == 0
                    ? "Config · 无实际配置，不进入台账"
                    : $"Config · {configsOn}/{model.Configs.Count} 启用{lastRunHint}",
                FontSize = 10.5,
                Foreground = WorkflowBrush("#949DAA"),
                Margin = new Thickness(3, 0, 0, 4),
                TextWrapping = TextWrapping.Wrap,
                ToolTip = "“最近核对”是本工程最新一轮全部工位/机器人的实际台账行数；某个主程序号只在有对应行的机器人工作表中出现。"
            };
            stack.Children.Add(configSummary);
            var configWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
            foreach (ConfigLaneLedger config in model.Configs)
            {
                bool configEnabled = scope.IsConfigEnabled(model.Key, config.RawKey);
                string configTag = model.Key + "\u001F" + config.RawKey;
                var chipBorder = new Border
                {
                    Background = WorkflowBrush(configEnabled ? "#26312A" : "#282D35"),
                    BorderBrush = WorkflowBrush(configEnabled ? "#3B4C40" : "#31373F"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(6, 3, 3, 3),
                    Margin = new Thickness(0, 0, 4, 3),
                    Opacity = modelEnabled ? 1 : 0.5
                };
                var chipRow = new StackPanel { Orientation = Orientation.Horizontal };
                var chip = new CheckBox
                {
                    Content = $"Config {config.RawKey}",
                    IsChecked = configEnabled,
                    Style = (Style)FindResource("ConfigScopeCheckStyle"),
                    Tag = configTag,
                    IsEnabled = !_isBusy && modelEnabled,
                    ToolTip = configEnabled
                        ? $"主程序号 {model.MainCase} 的 Config {config.RawKey}：已启用。点击停用。"
                        : $"主程序号 {model.MainCase} 的 Config {config.RawKey}：已停用。点击启用。"
                };
                chip.Click += ScopeConfigToggle_Click;
                chipRow.Children.Add(chip);
                var removeButton = new Button
                {
                    Content = "×",
                    Style = (Style)FindResource("ConfigRemoveButtonStyle"),
                    Tag = configTag,
                    IsEnabled = !_isBusy,
                    ToolTip = $"删除主程序号 {model.MainCase} 的 Config {config.RawKey}。只删除核对范围设置，历史轮次保留。"
                };
                removeButton.Click += ScopeConfigDelete_Click;
                chipRow.Children.Add(removeButton);
                chipBorder.Child = chipRow;
                configWrap.Children.Add(chipBorder);
            }
            if (model.Configs.Count > 0) stack.Children.Add(configWrap);

            var addRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(3, 3, 0, 1)
            };
            addRow.Children.Add(new TextBlock
            {
                Text = "添加 Config",
                Width = 62,
                FontSize = 10.5,
                Foreground = WorkflowBrush("#949DAA"),
                VerticalAlignment = VerticalAlignment.Center
            });
            var addBox = new TextBox
            {
                Width = 54,
                FontSize = 10.5,
                Padding = new Thickness(5, 2, 5, 2),
                Foreground = WorkflowBrush("#DDE1E7"),
                Background = WorkflowBrush("#171A1E"),
                BorderBrush = WorkflowBrush("#3D444E"),
                BorderThickness = new Thickness(1),
                IsEnabled = !_isBusy,
                Tag = model.Key + "\u001Fadd",
                ToolTip = $"输入主程序号 {model.MainCase} 要添加的 Config 编号（byte，0–255；对应 {scope.ConfigVariable} 的 CASE 值）。"
            };
            addBox.KeyDown += ScopeConfigInput_KeyDown;
            addRow.Children.Add(addBox);
            var addButton = new Button
            {
                Content = "添加",
                Style = (Style)FindResource("SecondaryButton"),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(9, 2, 9, 2),
                Margin = new Thickness(5, 0, 0, 0),
                IsEnabled = !_isBusy,
                Tag = model.Key + "\u001Fadd",
                ToolTip = $"把输入的 Config 编号加入主程序号 {model.MainCase}，添加后默认启用。"
            };
            addButton.Click += ScopeConfigAdd_Click;
            addRow.Children.Add(addButton);
            stack.Children.Add(addRow);
            card.Child = stack;
            ScopeModelsPanel.Children.Add(card);
        }

        var addMainRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(3, 1, 0, 6)
        };
        addMainRow.Children.Add(new TextBlock
        {
            Text = "添加主程序号",
            Width = 74,
            FontSize = 10.5,
            Foreground = WorkflowBrush("#949DAA"),
            VerticalAlignment = VerticalAlignment.Center
        });
        var addMainBox = new TextBox
        {
            Width = 58,
            MaxLength = 3,
            FontSize = 10.5,
            Padding = new Thickness(5, 2, 5, 2),
            Foreground = WorkflowBrush("#DDE1E7"),
            Background = WorkflowBrush("#171A1E"),
            BorderBrush = WorkflowBrush("#3D444E"),
            BorderThickness = new Thickness(1),
            IsEnabled = !_isBusy,
            Tag = "new-main",
            ToolTip = "输入要增加的主程序号（byte，0–255）。新增主程序号默认带位地址 Config 1/2/4/8/16/32/64/128。"
        };
        addMainBox.KeyDown += ScopeModelInput_KeyDown;
        addMainRow.Children.Add(addMainBox);
        var addMainButton = new Button
        {
            Content = "添加",
            Style = (Style)FindResource("SecondaryButton"),
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(9, 2, 9, 2),
            Margin = new Thickness(5, 0, 0, 0),
            IsEnabled = !_isBusy,
            Tag = "add-main",
            ToolTip = "添加主程序号并启用，同时加入默认的八个位地址 Config。"
        };
        addMainButton.Click += ScopeModelAdd_Click;
        addMainRow.Children.Add(addMainButton);
        ScopeModelsPanel.Children.Add(addMainRow);
    }

    /// <summary>
    /// Shows every instruction/keyword used by the static analyzer. The five parser roles are
    /// editable keywords; count instructions and comment/disable prefixes are removable and
    /// extensible lists. All values belong to the selected project's persisted scope.
    /// </summary>
    private void RenderStaticAnalysisRules(StaticAnalysisRules rules, bool editable)
    {
        if (AnalysisRulesPanel is null) return;
        AnalysisRulesPanel.Children.Clear();
        _analysisRulesStatusText = null;
        rules ??= StaticAnalysisRules.Default;
        rules.Normalize();

        AnalysisRulesPanel.Children.Add(new TextBlock
        {
            Text = "当前工程生效。留空关键字恢复默认；修改后点「按当前范围核对」重新分析。",
            FontSize = 9.6,
            Foreground = WorkflowBrush("#949DAA"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 14,
            Margin = new Thickness(0, 2, 0, 3)
        });

        var keywordFields = new (string Role, string Label, string Value)[]
        {
            ("call", "调用", rules.CallKeyword),
            ("switch", "分支", rules.SwitchKeyword),
            ("case", "分支值", rules.CaseKeyword),
            ("default", "默认", rules.DefaultKeyword),
            ("endswitch", "结束", rules.EndSwitchKeyword)
        };
        var keywordGrid = new Grid { Margin = new Thickness(0, 1, 0, 4) };
        keywordGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(39) });
        keywordGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        keywordGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
        keywordGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(39) });
        keywordGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int keywordRows = (keywordFields.Length + 1) / 2;
        for (int i = 0; i < keywordRows; i++)
            keywordGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < keywordFields.Length; i++)
        {
            (string role, string label, string value) = keywordFields[i];
            int row = i / 2;
            int col = (i % 2) * 3;
            var keywordLabel = new TextBlock
            {
                Text = label,
                FontSize = 9.7,
                Foreground = WorkflowBrush("#949DAA"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 2, 4)
            };
            Grid.SetRow(keywordLabel, row);
            Grid.SetColumn(keywordLabel, col);
            keywordGrid.Children.Add(keywordLabel);

            var keywordBox = new TextBox
            {
                Text = value,
                Tag = role,
                MaxLength = 64,
                FontSize = 10.5,
                Padding = new Thickness(4, 1, 4, 1),
                Foreground = WorkflowBrush("#DDE1E7"),
                Background = WorkflowBrush("#171A1E"),
                BorderBrush = WorkflowBrush("#3D444E"),
                BorderThickness = new Thickness(1),
                IsEnabled = editable,
                Margin = new Thickness(0, 0, 0, 4),
                ToolTip = $"{label}关键字，默认 {DefaultAnalysisKeyword(role)}。留空恢复默认；只能使用字母、数字和下划线。"
            };
            keywordBox.LostKeyboardFocus += AnalysisKeyword_LostFocus;
            keywordBox.KeyDown += AnalysisKeyword_KeyDown;
            Grid.SetRow(keywordBox, row);
            Grid.SetColumn(keywordBox, col + 1);
            keywordGrid.Children.Add(keywordBox);
        }
        AnalysisRulesPanel.Children.Add(keywordGrid);

        AnalysisRulesPanel.Children.Add(CreateAnalysisRulesCaption("计数指令 · 每条有效行计 1 点 · 可增加"));
        var countTokens = new WrapPanel { Margin = new Thickness(0, 2, 0, 1) };
        AppendAnalysisRuleTokens(countTokens, rules.CountInstructions, "count", editable);
        AnalysisRulesPanel.Children.Add(countTokens);
        AnalysisRulesPanel.Children.Add(CreateAnalysisRuleAddRow("count", editable));

        AnalysisRulesPanel.Children.Add(CreateAnalysisRulesCaption("注释 / 禁用前缀 · 行首匹配，整行跳过 · 可增加"));
        var commentTokens = new WrapPanel { Margin = new Thickness(0, 2, 0, 1) };
        AppendAnalysisRuleTokens(commentTokens, rules.CommentPrefixes, "comment", editable);
        AnalysisRulesPanel.Children.Add(commentTokens);
        AnalysisRulesPanel.Children.Add(CreateAnalysisRuleAddRow("comment", editable));

        var footer = new DockPanel { Margin = new Thickness(0, 4, 0, 0), LastChildFill = true };
        var resetButton = new Button
        {
            Content = "恢复静态规则默认",
            Style = (Style)FindResource("GhostButton"),
            FontSize = 10,
            Padding = new Thickness(7, 2, 7, 2),
            IsEnabled = editable,
            ToolTip = "只恢复本工程的静态分析关键字、计数指令和注释前缀，不清除变量名、Config 或车型代号。默认：CALL / SWITCH / CASE / DEFAULT / ENDSWITCH，SVSPOTMOV，' 与 COMM。"
        };
        resetButton.Click += AnalysisRulesReset_Click;
        DockPanel.SetDock(resetButton, Dock.Left);
        footer.Children.Add(resetButton);
        AnalysisRulesPanel.Children.Add(footer);

        _analysisRulesStatusText = new TextBlock
        {
            Text = editable
                ? "默认：CALL / SWITCH / CASE / DEFAULT / ENDSWITCH · 计数 SVSPOTMOV · 注释 ' 与 COMM"
                : "未选择工程，此处显示静态分析默认规则预览。",
            FontSize = 9.3,
            Foreground = WorkflowBrush("#949DAA"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 13,
            Margin = new Thickness(0, 4, 0, 0)
        };
        AnalysisRulesPanel.Children.Add(_analysisRulesStatusText);
    }

    private static TextBlock CreateAnalysisRulesCaption(string text) => new()
    {
        Text = text,
        FontSize = 9.7,
        FontWeight = FontWeights.SemiBold,
        Foreground = WorkflowBrush("#ABB3BE"),
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 0)
    };

    private void AppendAnalysisRuleTokens(
        WrapPanel panel, IEnumerable<string> tokens, string kind, bool editable)
    {
        foreach (string token in tokens)
        {
            var chip = new Border
            {
                Background = WorkflowBrush("#171A1E"),
                BorderBrush = WorkflowBrush("#3D444E"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(5, 1, 2, 1),
                Margin = new Thickness(0, 0, 4, 3)
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock
            {
                Text = token,
                FontSize = 10,
                FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
                Foreground = WorkflowBrush("#DDE1E7"),
                VerticalAlignment = VerticalAlignment.Center
            });
            var remove = new Button
            {
                Content = "×",
                Style = (Style)FindResource("ConfigRemoveButtonStyle"),
                Tag = kind + "\u001F" + token,
                IsEnabled = editable,
                ToolTip = $"从当前工程的{AnalysisRuleKindLabel(kind)}中删除「{token}」。"
            };
            remove.Click += AnalysisRuleTokenRemove_Click;
            row.Children.Add(remove);
            chip.Child = row;
            panel.Children.Add(chip);
        }
    }

    private StackPanel CreateAnalysisRuleAddRow(string kind, bool editable)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 1, 0, 0)
        };
        var input = new TextBox
        {
            Width = 158,
            Tag = kind,
            MaxLength = kind == "count" ? 64 : 32,
            FontSize = 10.2,
            Padding = new Thickness(5, 2, 5, 2),
            Foreground = WorkflowBrush("#DDE1E7"),
            Background = WorkflowBrush("#171A1E"),
            BorderBrush = WorkflowBrush("#3D444E"),
            BorderThickness = new Thickness(1),
            IsEnabled = editable,
            ToolTip = kind == "count"
                ? "输入另一条计数指令名称（仅字母、数字、下划线），例如 SVSPOTMOV 之外的焊点指令。"
                : "输入本工程使用的整行注释/禁用前缀，例如 ' 、COMM、// 或 #。"
        };
        input.KeyDown += AnalysisRuleInput_KeyDown;
        row.Children.Add(input);
        var add = new Button
        {
            Content = "添加",
            Style = (Style)FindResource("SecondaryButton"),
            Tag = kind,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(9, 2, 9, 2),
            Margin = new Thickness(5, 0, 0, 0),
            IsEnabled = editable,
            ToolTip = $"把输入项加入当前工程的{AnalysisRuleKindLabel(kind)}。"
        };
        add.Click += AnalysisRuleAdd_Click;
        row.Children.Add(add);
        return row;
    }

    private static string AnalysisRuleKindLabel(string kind) =>
        kind == "count" ? "计数指令" : "注释 / 禁用前缀";

    private static string DefaultAnalysisKeyword(string role) => role switch
    {
        "call" => StaticAnalysisRules.DefaultCallKeyword,
        "switch" => StaticAnalysisRules.DefaultSwitchKeyword,
        "case" => StaticAnalysisRules.DefaultCaseKeyword,
        "default" => StaticAnalysisRules.DefaultBranchKeyword,
        "endswitch" => StaticAnalysisRules.DefaultEndSwitchKeyword,
        _ => ""
    };

    private static string GetAnalysisKeyword(StaticAnalysisRules rules, string role) => role switch
    {
        "call" => rules.CallKeyword,
        "switch" => rules.SwitchKeyword,
        "case" => rules.CaseKeyword,
        "default" => rules.DefaultKeyword,
        "endswitch" => rules.EndSwitchKeyword,
        _ => ""
    };

    private static void SetAnalysisKeyword(StaticAnalysisRules rules, string role, string value)
    {
        switch (role)
        {
            case "call": rules.CallKeyword = value; break;
            case "switch": rules.SwitchKeyword = value; break;
            case "case": rules.CaseKeyword = value; break;
            case "default": rules.DefaultKeyword = value; break;
            case "endswitch": rules.EndSwitchKeyword = value; break;
        }
    }

    private void SetAnalysisRulesStatus(string message)
    {
        if (_analysisRulesStatusText is not null) _analysisRulesStatusText.Text = message;
    }

    private void AnalysisKeyword_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box) CommitAnalysisKeyword(box);
    }

    private void AnalysisKeyword_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        e.Handled = true;
        CommitAnalysisKeyword(box);
    }

    private void CommitAnalysisKeyword(TextBox box)
    {
        if (_isBusy || _selectedProject is null || box.Tag is not string role) return;
        ProjectLedger project = _selectedProject;
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        StaticAnalysisRules rules = scope.AnalysisRules;

        string fallback = DefaultAnalysisKeyword(role);
        string entered = box.Text.Trim();
        if (entered.Length == 0) entered = fallback;
        if (!StaticAnalysisRules.IsValidKeyword(entered))
        {
            MessageBox.Show(this, "静态分析关键字只能包含英文字母、数字和下划线，长度不超过 64。",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            RenderScopePanel();
            return;
        }
        string normalized = entered.ToUpperInvariant();
        if (string.Equals(GetAnalysisKeyword(rules, role), normalized, StringComparison.Ordinal))
        {
            RenderScopePanel();
            return;
        }
        bool duplicate = new[] { "call", "switch", "case", "default", "endswitch" }
            .Any(other => other != role &&
                          string.Equals(GetAnalysisKeyword(rules, other), normalized, StringComparison.OrdinalIgnoreCase));
        if (duplicate)
        {
            MessageBox.Show(this, "调用、分支、分支值、默认分支和结束关键字不能使用同一个名称。",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            RenderScopePanel();
            return;
        }

        StaticAnalysisRules backup = rules.CloneNormalized();
        SetAnalysisKeyword(rules, role, normalized);
        if (!TryPersistScope(project, () => scope.AnalysisRules = backup)) return;
        RenderScopePanel();
        SetAnalysisRulesStatus("关键字已保存；点「按当前范围核对」后按新规则重新分析。");
    }

    private void AnalysisRuleTokenRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedProject is null || sender is not Button button ||
            button.Tag is not string tag) return;
        int separator = tag.IndexOf('\u001F');
        if (separator <= 0) return;
        string kind = tag[..separator];
        string token = tag[(separator + 1)..];
        ProjectLedger project = _selectedProject;
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        StaticAnalysisRules rules = scope.AnalysisRules;
        List<string> tokens = kind == "count" ? rules.CountInstructions : rules.CommentPrefixes;
        if (tokens.Count <= 1)
        {
            MessageBox.Show(this, $"至少保留一项{AnalysisRuleKindLabel(kind)}。请先添加替代项，再删除当前最后一项。",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        StaticAnalysisRules backup = rules.CloneNormalized();
        tokens.RemoveAll(item => string.Equals(item, token, StringComparison.OrdinalIgnoreCase));
        if (!TryPersistScope(project, () => scope.AnalysisRules = backup)) return;
        RenderScopePanel();
        SetAnalysisRulesStatus($"已删除「{token}」；点「按当前范围核对」后按新规则重新分析。");
    }

    private void AnalysisRuleInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox input || input.Tag is not string kind) return;
        e.Handled = true;
        AddAnalysisRuleToken(kind, input);
    }

    private void AnalysisRuleAdd_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string kind) return;
        TextBox? input = (button.Parent as Panel)?.Children.OfType<TextBox>().FirstOrDefault();
        if (input is not null) AddAnalysisRuleToken(kind, input);
    }

    private void AddAnalysisRuleToken(string kind, TextBox input)
    {
        if (_isBusy || _selectedProject is null) return;
        ProjectLedger project = _selectedProject;
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        StaticAnalysisRules rules = scope.AnalysisRules;
        string? clean = kind == "count"
            ? StaticAnalysisRules.NormalizeInstruction(input.Text)
            : StaticAnalysisRules.NormalizeCommentPrefix(input.Text);
        if (clean is null)
        {
            string message = kind == "count"
                ? "计数指令只能包含英文字母、数字和下划线，长度不超过 64。"
                : "注释/禁用前缀不能为空、不能包含控制字符，长度不超过 32。";
            MessageBox.Show(this, message, AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        List<string> tokens = kind == "count" ? rules.CountInstructions : rules.CommentPrefixes;
        if (tokens.Contains(clean, StringComparer.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, $"「{clean}」已经在{AnalysisRuleKindLabel(kind)}中。", AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        StaticAnalysisRules backup = rules.CloneNormalized();
        tokens.Add(clean);
        if (!TryPersistScope(project, () => scope.AnalysisRules = backup)) return;
        RenderScopePanel();
        SetAnalysisRulesStatus($"已添加「{clean}」；点「按当前范围核对」后按新规则重新分析。");
    }

    private void AnalysisRulesReset_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedProject is null) return;
        ProjectLedger project = _selectedProject;
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        StaticAnalysisRules backup = scope.AnalysisRules.CloneNormalized();
        scope.AnalysisRules = StaticAnalysisRules.Default;
        if (!TryPersistScope(project, () => scope.AnalysisRules = backup)) return;
        RenderScopePanel();
        SetAnalysisRulesStatus("静态分析规则已恢复默认；点「按当前范围核对」后按默认规则重新分析。");
    }

    private void ScopeVariable_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box) CommitScopeVariable(box);
    }

    private void ScopeVariable_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        e.Handled = true;
        CommitScopeVariable(box);
    }

    private void CommitScopeVariable(TextBox box)
    {
        if (_isBusy || _selectedProject is null || box.Tag is not string which) return;
        ProjectScopeSettings scope = _selectedProject.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        bool isMain = string.Equals(which, "main", StringComparison.Ordinal);
        string fallback = isMain
            ? ScopeVariableNames.DefaultMainProgramVariable
            : ScopeVariableNames.DefaultConfigVariable;
        string entered = box.Text.Trim();
        if (entered.Length == 0) entered = fallback;
        if (!ScopeVariableNames.IsValidVariableName(entered))
        {
            MessageBox.Show(this, "变量名不能包含空格或控制字符，长度不超过 32 个字符。",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            RenderScopePanel();
            return;
        }
        entered = entered.ToUpperInvariant();
        string other = isMain ? scope.ConfigVariable : scope.MainProgramVariable;
        if (string.Equals(entered, other, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "主程序号变量和 Config 变量不能使用同一个名称。",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            RenderScopePanel();
            return;
        }
        string oldMain = scope.MainProgramVariable;
        string oldConfig = scope.ConfigVariable;
        if (isMain) scope.MainProgramVariable = entered;
        else scope.ConfigVariable = entered;
        scope.Normalize();
        if (string.Equals(oldMain, scope.MainProgramVariable, StringComparison.Ordinal) &&
            string.Equals(oldConfig, scope.ConfigVariable, StringComparison.Ordinal))
        {
            RenderScopePanel();
            return;
        }
        try
        {
            _store.Save(_state);
        }
        catch (Exception ex)
        {
            scope.MainProgramVariable = oldMain;
            scope.ConfigVariable = oldConfig;
            RenderScopePanel();
            MessageBox.Show(this, "变量名未能保存：\n" + ex.Message, AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        RenderScopePanel();
        ScopeVariableStatusText.Text = "变量名已保存；点「按当前范围核对」后按新变量名重新读取。";
    }

    private void ScopeModelCode_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box) CommitScopeModelCode(box);
    }

    private void ScopeModelCode_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        e.Handled = true;
        CommitScopeModelCode(box);
    }

    private void CommitScopeModelCode(TextBox box)
    {
        if (_isBusy || _selectedProject is null || box.Tag is not string modelKey) return;
        ModelGroupLedger? model = _selectedProject.Models.FirstOrDefault(m =>
            string.Equals(m.Key, modelKey, StringComparison.Ordinal));
        if (model is null) return;
        string entered = box.Text.Trim();
        string previousCode = model.ModelCode ?? "";
        bool previousManual = model.ModelCodeIsManual;
        string previousDisplay = model.DisplayName;
        bool same = previousManual
            ? string.Equals(entered, previousCode, StringComparison.Ordinal)
            : entered.Length == 0;
        if (same) return;
        model.ModelCode = entered.Length == 0 ? null : entered;
        model.ModelCodeIsManual = entered.Length > 0;
        model.NormalizeLabel();
        try
        {
            _store.Save(_state);
        }
        catch (Exception ex)
        {
            model.ModelCode = previousCode.Length == 0 ? null : previousCode;
            model.ModelCodeIsManual = previousManual;
            model.DisplayName = previousDisplay;
            box.Text = previousCode;
            MessageBox.Show(this, "车型代号未能保存：\n" + ex.Message, AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        RefreshLedgerForModelCodeChange();
    }

    private void RefreshLedgerForModelCodeChange()
    {
        if (_selectedProject is null) return;
        _ledgerSheets = BuildLedgerSheets(_selectedProject);
        if (_ledgerSheets.Count == 0)
        {
            ShowScopeSetup(_selectedProject);
            return;
        }
        string station = _selectedStation ?? _ledgerSheets[0].Name;
        if (_ledgerSheets.All(s => !string.Equals(s.Name, station, StringComparison.OrdinalIgnoreCase)))
            station = _ledgerSheets[0].Name;
        _selectedStation = station;
        RenderLedgerStation(station);
    }

    private void ScopeModelToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedProject is null || sender is not CheckBox { Tag: string modelKey } check)
            return;
        ProjectLedger project = _selectedProject;
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        bool enable = check.IsChecked == true;
        bool wasDisabled = scope.DisabledModels.Contains(modelKey, StringComparer.Ordinal);
        if (enable && wasDisabled) scope.DisabledModels.RemoveAll(x => x == modelKey);
        if (!enable && !wasDisabled) scope.DisabledModels.Add(modelKey);
        if (!TryPersistScope(project, enable
                ? () => { if (!scope.DisabledModels.Contains(modelKey, StringComparer.Ordinal)) scope.DisabledModels.Add(modelKey); }
                : () => scope.DisabledModels.RemoveAll(x => x == modelKey)))
            return;
        RefreshLedgerAfterScopeChange();
    }

    private void ScopeConfigToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedProject is null || sender is not CheckBox { Tag: string tag } check)
            return;
        string[] parts = tag.Split('\u001F');
        if (parts.Length != 2) return;
        string modelKey = parts[0], rawConfig = parts[1];
        ProjectLedger project = _selectedProject;
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        bool enable = check.IsChecked == true;
        bool wasDisabled = scope.IsConfigSwitchedOff(modelKey, rawConfig);
        SetConfigDisabled(scope, modelKey, rawConfig, !enable);
        if (!TryPersistScope(project, () => SetConfigDisabled(scope, modelKey, rawConfig, wasDisabled)))
            return;
        RefreshLedgerAfterScopeChange();
    }

    private void ScopeConfigInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox { Tag: string tag } box) return;
        int split = tag.IndexOf('\u001F');
        if (split <= 0) return;
        e.Handled = true;
        AddScopeConfig(tag[..split], box);
    }

    private void ScopeConfigAdd_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedProject is null || sender is not Button { Tag: string tag }) return;
        int split = tag.IndexOf('\u001F');
        if (split <= 0) return;
        string modelKey = tag[..split];
        TextBox? input = FindVisualChildren<TextBox>(ScopeModelsPanel).FirstOrDefault(t =>
            t.Tag is string inputTag && string.Equals(inputTag, tag, StringComparison.Ordinal));
        if (input is null) return;
        AddScopeConfig(modelKey, input);
    }

    private void ScopeModelInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox { Tag: "new-main" } box) return;
        e.Handled = true;
        AddScopeModel(box);
    }

    private void ScopeModelAdd_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedProject is null || sender is not Button { Tag: "add-main" }) return;
        TextBox? input = FindVisualChildren<TextBox>(ScopeModelsPanel).FirstOrDefault(t =>
            t.Tag is string tag && string.Equals(tag, "new-main", StringComparison.Ordinal));
        if (input is not null) AddScopeModel(input);
    }

    private void AddScopeModel(TextBox input)
    {
        if (_isBusy || _selectedProject is null) return;
        string raw = input.Text.Trim();
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int main) ||
            !ScopePresets.IsByteValue(main))
        {
            MessageBox.Show(this, "主程序号是 byte 类型，请输入 0–255 的整数。",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            input.Focus();
            return;
        }
        string key = main.ToString(CultureInfo.InvariantCulture);
        ProjectLedger project = _selectedProject;
        if (project.Models.Any(m => string.Equals(m.Key, key, StringComparison.Ordinal) ||
                                    string.Equals(m.MainCase, key, StringComparison.Ordinal)))
        {
            MessageBox.Show(this, $"主程序号 {key} 已存在。", AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        ScopeSnapshot backup = ScopeSnapshot.Capture(project);
        var model = new ModelGroupLedger
        {
            Key = key,
            MainCase = key,
            Name = "主程序"
        };
        ScopePresets.ApplyDefaultConfigs(model);
        model.NormalizeLabel();
        project.Models.Add(model);
        scope.MainProgramsManual = true;
        if (!TryPersistScope(project, () => backup.Restore(project))) return;
        RefreshLedgerAfterScopeChange();
    }

    private void ScopeModelDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedProject is null || sender is not Button { Tag: string modelKey }) return;
        ProjectLedger project = _selectedProject;
        if (project.Models.Count <= 1)
        {
            MessageBox.Show(this, "至少保留一个主程序号。可以关闭启用开关，或先添加替代主程序号再删除。",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        int index = project.Models.FindIndex(m => string.Equals(m.Key, modelKey, StringComparison.Ordinal));
        if (index < 0) return;
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        ScopeSnapshot backup = ScopeSnapshot.Capture(project);
        project.Models.RemoveAt(index);
        scope.DisabledModels.RemoveAll(key => string.Equals(key, modelKey, StringComparison.Ordinal));
        scope.DisabledConfigs.Remove(modelKey);
        scope.MainProgramsManual = true;
        if (!TryPersistScope(project, () => backup.Restore(project))) return;
        RefreshLedgerAfterScopeChange();
    }

    private void AddScopeConfig(string modelKey, TextBox input)
    {
        if (_isBusy || _selectedProject is null) return;
        ModelGroupLedger? model = _selectedProject.Models.FirstOrDefault(m =>
            string.Equals(m.Key, modelKey, StringComparison.Ordinal));
        if (model is null) return;
        string raw = input.Text.Trim();
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int lane) ||
            !ScopePresets.IsByteValue(lane))
        {
            MessageBox.Show(this, "Config 编号是 byte 类型，请输入 0–255 的整数，例如 1、2、4、64、128。",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            input.Focus();
            return;
        }
        raw = lane.ToString(CultureInfo.InvariantCulture);
        if (model.FindConfig(raw) is not null)
        {
            MessageBox.Show(this, $"主程序号 {model.MainCase} 已有 Config {raw}。",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ProjectLedger project = _selectedProject;
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        bool oldConfigsManual = scope.ConfigsManual;
        scope.ConfigsManual = true;
        model.AddConfig(raw, lane);
        SetConfigDisabled(scope, modelKey, raw, false);
        if (!TryPersistScope(project, () =>
            {
                model.Configs.RemoveAll(c => string.Equals(c.RawKey, raw, StringComparison.Ordinal));
                scope.ConfigsManual = oldConfigsManual;
            })) return;
        RefreshLedgerAfterScopeChange();
    }

    private void ScopeConfigDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedProject is null || sender is not Button { Tag: string tag }) return;
        string[] parts = tag.Split('\u001F');
        if (parts.Length != 2) return;
        string modelKey = parts[0], rawConfig = parts[1];
        ProjectLedger project = _selectedProject;
        ModelGroupLedger? model = project.Models.FirstOrDefault(m =>
            string.Equals(m.Key, modelKey, StringComparison.Ordinal));
        ConfigLaneLedger? removed = model?.FindConfig(rawConfig);
        if (model is null || removed is null) return;
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        bool wasDisabled = scope.IsConfigSwitchedOff(modelKey, rawConfig);
        bool oldConfigsManual = scope.ConfigsManual;
        scope.ConfigsManual = true;
        model.Configs.Remove(removed);
        SetConfigDisabled(scope, modelKey, rawConfig, false);
        if (!TryPersistScope(project, () =>
            {
                model.AddConfig(removed.RawKey, removed.Lane);
                SetConfigDisabled(scope, modelKey, rawConfig, wasDisabled);
                scope.ConfigsManual = oldConfigsManual;
            })) return;
        RefreshLedgerAfterScopeChange();
    }

    private static void SetConfigDisabled(
        ProjectScopeSettings scope, string modelKey, string rawConfig, bool disabled)
    {
        if (disabled)
        {
            if (!scope.DisabledConfigs.TryGetValue(modelKey, out List<string>? list))
                scope.DisabledConfigs[modelKey] = list = [];
            if (!list.Contains(rawConfig, StringComparer.Ordinal)) list.Add(rawConfig);
            return;
        }
        if (scope.DisabledConfigs.TryGetValue(modelKey, out List<string>? disabledList))
        {
            disabledList.RemoveAll(x => string.Equals(x, rawConfig, StringComparison.Ordinal));
            if (disabledList.Count == 0) scope.DisabledConfigs.Remove(modelKey);
        }
    }

    private void ScopeReset_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedProject is null) return;
        ProjectLedger project = _selectedProject;
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        List<string> oldModels = [.. scope.DisabledModels];
        var oldConfigs = scope.DisabledConfigs.ToDictionary(p => p.Key, p => p.Value.ToList());
        scope.DisabledModels.Clear();
        scope.DisabledConfigs.Clear();
        if (!TryPersistScope(project, () =>
            {
                scope.DisabledModels = oldModels;
                scope.DisabledConfigs = oldConfigs;
            }))
            return;
        RefreshLedgerAfterScopeChange();
    }

    private void ScopeDefaultsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedProject is null) return;
        ProjectLedger project = _selectedProject;
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        ScopeSnapshot backup = ScopeSnapshot.Capture(project);
        ScopePresets.ApplyBuiltInDefaults(project);
        // Explicitly restoring the generic preset makes it a manual scope so the next
        // automatic project-derived refresh does not immediately replace it again.
        scope.MainProgramsManual = true;
        scope.ConfigsManual = true;
        if (!TryPersistScope(project, () => backup.Restore(project))) return;
        RefreshLedgerAfterScopeChange();
    }

    private void ScopeAutoFillButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedProject is null) return;
        ProjectLedger project = _selectedProject;
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        ScopeSnapshot backup = ScopeSnapshot.Capture(project);
        scope.MainProgramsManual = false;
        scope.ConfigsManual = false;
        scope.DisabledModels.Clear();
        scope.DisabledConfigs.Clear();
        if (!TryPersistScope(project, () => backup.Restore(project))) return;
        RefreshLedgerAfterScopeChange();
        ScopePresetStatusText.Text = "已切换为按工程自动填充；请点「按当前范围核对」，将用实际工程发现的主程序号与 Config 值覆盖默认预设。";
    }

    private sealed class ScopeSnapshot
    {
        public required List<ModelGroupLedger> Models { get; init; }
        public required List<string> DisabledModels { get; init; }
        public required Dictionary<string, List<string>> DisabledConfigs { get; init; }
        public required bool MainProgramsManual { get; init; }
        public required bool ConfigsManual { get; init; }

        public static ScopeSnapshot Capture(ProjectLedger project)
        {
            ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
            return new ScopeSnapshot
            {
                Models = project.Models.Select(model => new ModelGroupLedger
                {
                    Key = model.Key,
                    MainCase = model.MainCase,
                    Name = model.Name,
                    DisplayName = model.DisplayName,
                    ModelCode = model.ModelCode,
                    ModelCodeIsManual = model.ModelCodeIsManual,
                    Configs = model.Configs.Select(config => new ConfigLaneLedger
                    {
                        RawKey = config.RawKey,
                        Lane = config.Lane
                    }).ToList()
                }).ToList(),
                DisabledModels = [.. scope.DisabledModels],
                DisabledConfigs = scope.DisabledConfigs.ToDictionary(
                    pair => pair.Key, pair => pair.Value.ToList(), StringComparer.Ordinal),
                MainProgramsManual = scope.MainProgramsManual,
                ConfigsManual = scope.ConfigsManual
            };
        }

        public void Restore(ProjectLedger project)
        {
            project.Models = Models;
            ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
            scope.DisabledModels = DisabledModels;
            scope.DisabledConfigs = DisabledConfigs;
            scope.MainProgramsManual = MainProgramsManual;
            scope.ConfigsManual = ConfigsManual;
        }
    }

    private bool TryPersistScope(ProjectLedger project, Action undo)
    {
        try
        {
            project.Scope.Normalize();
            _store.Save(_state);
            return true;
        }
        catch (Exception ex)
        {
            undo();
            RenderScopePanel();
            MessageBox.Show(this, "核对范围开关未能保存：\n" + ex.Message, AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void RefreshLedgerAfterScopeChange()
    {
        if (_selectedProject is null) return;
        CheckOutcome? outcome = _lastOutcome is not null &&
                                _selectedProject.Runs.Any(r =>
                                    string.Equals(r.OutputPath, _lastOutcome.WorkbookPath, StringComparison.OrdinalIgnoreCase))
            ? _lastOutcome
            : null;
        ShowLedger(_selectedProject, outcome, _selectedStation);
    }

    private void RenderWorkflowPanel()
    {
        if (WorkflowStepsPanel is null) return;
        WorkflowSnapshot snapshot = _workflow.Snapshot(_workflowDefinition);
        (string phaseLabel, string phaseBg, string phaseInk, string phaseDot) = snapshot.Phase switch
        {
            WorkflowPhase.Running => ("运行中", "#332D22", "#C9A96A", "#C89A66"),
            WorkflowPhase.Completed => ("已完成", "#26312A", "#7FAF8F", "#7FAF8F"),
            WorkflowPhase.Failed => ("失败", "#33262A", "#C08072", "#C08072"),
            _ => ("待命", "#282D35", "#ABB3BE", "#949DAA")
        };
        WorkflowPhaseText.Text = phaseLabel;
        WorkflowPhaseText.Foreground = WorkflowBrush(phaseInk);
        WorkflowPhaseBadge.Background = WorkflowBrush(phaseBg);
        WorkflowPhaseDot.Fill = WorkflowBrush(phaseDot);
        WorkflowProgressText.Text = snapshot.Phase == WorkflowPhase.Failed
            ? $"{snapshot.CompletedVisibleStepCount} / {snapshot.VisibleStepCount} · 中断"
            : $"{snapshot.CompletedVisibleStepCount} / {snapshot.VisibleStepCount}";

        string detail = snapshot.Detail.Replace("\r", " ").Replace("\n", " ").Trim();
        if (detail.Length > 190) detail = detail[..190] + "…";
        WorkflowDetailText.Text = detail;
        WorkflowDetailText.ToolTip = snapshot.Detail;

        var labels = _workflowDefinition.Steps.ToDictionary(s => s.Id, s => s.Label, StringComparer.Ordinal);
        var history = snapshot.History
            .Select(id => id == "error" ? "失败" : labels.GetValueOrDefault(id, id))
            .ToList();
        if (history.Count == 0)
        {
            WorkflowHistoryText.Text = "状态轨迹：待命";
        }
        else
        {
            string prefix = "状态轨迹：";
            if (history.Count > 6)
            {
                history = history.GetRange(history.Count - 5, 5);
                prefix = "最近状态：… → ";
            }
            WorkflowHistoryText.Text = prefix + string.Join(" → ", history);
            WorkflowHistoryText.ToolTip = "完整状态转换：" + string.Join(" → ",
                snapshot.History.Select(id => id == "error" ? "失败" : labels.GetValueOrDefault(id, id)));
        }

        WorkflowStepsPanel.Children.Clear();
        List<WorkflowStepView> visible = snapshot.Steps.Where(s => s.Visible).ToList();
        if (visible.Count == 0)
        {
            WorkflowStepsPanel.Children.Add(new TextBlock
            {
                Text = "所有步骤均被隐藏。点击「编辑流程」可恢复显示。",
                Foreground = WorkflowBrush("#949DAA"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 8, 4, 8)
            });
            return;
        }
        for (int i = 0; i < visible.Count; i++)
            WorkflowStepsPanel.Children.Add(CreateWorkflowStepRow(visible[i], i == visible.Count - 1));
    }

    private static Border CreateWorkflowStepRow(WorkflowStepView step, bool isLast)
    {
        (string circleBg, string circleBorder, string glyphInk, string glyph, string stateLabel,
            string stateInk, string labelInk, string descriptionInk) = step.State switch
        {
            WorkflowStepState.Active => ("#C89A66", "#D6A975", "#1B1E23", step.Ordinal.ToString("00"),
                "进行中", "#C89A66", "#DDE1E7", "#ABB3BE"),
            WorkflowStepState.Done => ("#3A3126", "#574838", "#C89A66", "✓",
                "已完成", "#7FAF8F", "#DDE1E7", "#949DAA"),
            WorkflowStepState.Failed => ("#33262A", "#5A423D", "#C08072", "!",
                "失败", "#C08072", "#DDE1E7", "#949DAA"),
            _ => ("#282D35", "#3D444E", "#949DAA", step.Ordinal.ToString("00"),
                "待处理", "#6F7883", "#DDE1E7", "#949DAA")
        };
        bool active = step.State == WorkflowStepState.Active;
        var row = new Border
        {
            Background = active ? WorkflowBrush("#2B2822") : Brushes.Transparent,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 5, 6, 5),
            Margin = new Thickness(0, 0, 0, 1),
            ToolTip = step.Description + "\n\n" + step.Detail
        };
        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var marker = new Grid { VerticalAlignment = VerticalAlignment.Stretch };
        if (!isLast)
        {
            marker.Children.Add(new Border
            {
                Width = 1,
                Background = WorkflowBrush(step.State == WorkflowStepState.Done ? "#574838" : "#31373F"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(0, 24, 0, -6)
            });
        }
        var circle = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = WorkflowBrush(circleBg),
            BorderBrush = WorkflowBrush(circleBorder),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top
        };
        var glyphBlock = new TextBlock
        {
            Text = glyph,
            FontSize = glyph.Length == 1 ? 12 : 9.5,
            FontWeight = FontWeights.Bold,
            Foreground = WorkflowBrush(glyphInk),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (glyph == "✓") glyphBlock.FontFamily = new FontFamily("Segoe UI Symbol");
        circle.Child = glyphBlock;
        marker.Children.Add(circle);
        layout.Children.Add(marker);

        var textPanel = new StackPanel { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var heading = new DockPanel { LastChildFill = true };
        var stateText = new TextBlock
        {
            Text = stateLabel,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = WorkflowBrush(stateInk),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        DockPanel.SetDock(stateText, Dock.Right);
        heading.Children.Add(stateText);
        heading.Children.Add(new TextBlock
        {
            Text = step.Label,
            FontSize = 12.5,
            FontWeight = step.State is WorkflowStepState.Active or WorkflowStepState.Failed
                ? FontWeights.Bold
                : FontWeights.SemiBold,
            Foreground = WorkflowBrush(labelInk),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        textPanel.Children.Add(heading);
        textPanel.Children.Add(new TextBlock
        {
            Text = step.Detail,
            FontSize = 11,
            Foreground = WorkflowBrush(descriptionInk),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 15,
            Margin = new Thickness(0, 1, 0, 0)
        });
        Grid.SetColumn(textPanel, 1);
        layout.Children.Add(textPanel);
        row.Child = layout;
        return row;
    }

    private void UpdateOutputBar()
    {
        OutputPathText.Text = _outputDirectory;
        OutputPathText.ToolTip = _outputDirectory;
        if (FactoryPathText is not null)
        {
            string factoryText = _workspace is null
                ? "尚未打开工厂目录：请点左上角「文件」→「新建工厂目录…」或「打开工厂目录…」"
                : $"工厂数据目录：{_workspace.RootPath}";
            FactoryPathText.Text = factoryText;
            FactoryPathText.ToolTip = factoryText;
        }
    }

    private void RefreshFileMenu()
    {
        RecentMenuItem.IsEnabled = _state.LastWorkbookPath is not null && File.Exists(_state.LastWorkbookPath);
        MigrateLegacyMenuItem.Visibility = WorkspaceLocator.HasLegacyLedger && _workspace is not null
            ? Visibility.Visible
            : Visibility.Collapsed;
        RecentFactoryMenu.Items.Clear();
        List<string> recent = _workspaceLocator.LoadRecent();
        if (recent.Count == 0)
        {
            RecentFactoryMenu.Items.Add(new MenuItem { Header = "（暂无）", IsEnabled = false });
            return;
        }
        foreach (string path in recent)
        {
            var item = new MenuItem
            {
                Header = path,
                Tag = path,
                ToolTip = path
            };
            item.Click += RecentFactoryMenuItem_Click;
            RecentFactoryMenu.Items.Add(item);
        }
    }

    private void RecentFactoryMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string path }) OpenFactoryWorkspace(path);
    }

    private void NewFactoryFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var dialog = new OpenFolderDialog
        {
            Title = "新建工厂数据目录（在弹窗中新建一个文件夹后选中）",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;
        OpenFactoryWorkspace(dialog.FolderName);
    }

    private void ChangeFactoryFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var dialog = new OpenFolderDialog
        {
            Title = "打开工厂数据目录",
            Multiselect = false
        };
        if (!string.IsNullOrWhiteSpace(_workspace?.RootPath) && Directory.Exists(_workspace.RootPath))
            dialog.InitialDirectory = _workspace.RootPath;
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;
        OpenFactoryWorkspace(dialog.FolderName);
    }

    private void OpenFactoryWorkspace(string path)
    {
        try
        {
            FactoryWorkspace workspace = FactoryWorkspace.OpenOrCreate(path);
            _workspaceLocator.Remember(workspace);
            _workspace = workspace;
            _store = new LedgerStore(workspace.StatePath, workspace.RootPath);
            _workflowStore = new WorkflowStore(workspace.WorkflowPath);
            _workflowDefinition = _workflowStore.Load();
            _state = _store.Load();
            _outputDirectory = Path.GetFullPath(
                _launch.OutputDirectory ?? _state.OutputDirectory ?? workspace.OutputDirectory);
            _lastOutcome = null;
            _selectedProject = null;
            _selectedStation = null;
            _ledgerSheets = [];
            UpdateOutputBar();
            RefreshFileMenu();
            RefreshRecentButton();
            HydrateScopeCatalogs();
            ShowMostRecentLedger();
            RenderScopePanel();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, "无法打开工厂数据目录：\n" + ex.Message, AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void MigrateLegacyIntoCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _workspace is null) return;
        try
        {
            bool migrated = FactoryWorkspaceMigration.MigrateFromLegacy(_workspace, DateTimeOffset.Now);
            _state = _store.Load();
            _outputDirectory = Path.GetFullPath(_state.OutputDirectory ?? _workspace.OutputDirectory);
            UpdateOutputBar();
            RefreshFileMenu();
            RefreshRecentButton();
            HydrateScopeCatalogs();
            ShowMostRecentLedger();
            RenderScopePanel();
            MessageBox.Show(this,
                migrated
                    ? "已把旧版本机台账与流程复制到当前工厂目录，旧文件保留。"
                    : "当前工厂目录已有台账；如需迁移请先新建一个空工厂目录。",
                AppInfo.ProductName, MessageBoxButton.OK,
                migrated ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "迁移失败：\n" + ex.Message, AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private void RefreshRecentButton()
    {
        string? path = _state.LastWorkbookPath;
        RecentButton.Visibility = !string.IsNullOrWhiteSpace(path) && File.Exists(path)
            ? Visibility.Visible
            : Visibility.Collapsed;
        RecentButton.IsEnabled = !_isBusy;
        HeaderImportButton.IsEnabled = !_isBusy;
        ResultImportFolderButton.IsEnabled = !_isBusy;
        ErrorChooseFolderButton.IsEnabled = !_isBusy;
        ErrorBackButton.IsEnabled = !_isBusy;
        WorkflowEditButton.IsEnabled = !_isBusy;
        bool canRunScope = !_isBusy && !string.IsNullOrWhiteSpace(_selectedProject?.SourcePath);
        ScopeRunButton.IsEnabled = canRunScope;
        ScopeRerunButton.IsEnabled = canRunScope;
        if (ScopeNoticeBorder.Visibility == Visibility.Visible)
            ScopeRunButton.Visibility = canRunScope ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RecentButton_Click(object sender, RoutedEventArgs e)
    {
        string? path = _state.LastWorkbookPath ?? _lastOutcome?.WorkbookPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            RefreshRecentButton();
            return;
        }
        OpenWithShell(path!, FindAuditPath(path!));
    }

    private static string? FindAuditPath(string workbookPath)
    {
        string directory = Path.GetDirectoryName(workbookPath) ?? "";
        if (!Directory.Exists(directory)) return null;
        string name = Path.GetFileName(workbookPath);
        const string marker = "焊点统计表_核对_";
        int index = name.IndexOf(marker, StringComparison.Ordinal);
        string stamp = index >= 0 ? name[(index + marker.Length)..] : name;
        string stem = Path.GetFileNameWithoutExtension(stamp);
        string candidate = Path.Combine(directory, "核对明细_" + stem + ".json");
        return File.Exists(candidate) ? candidate : null;
    }

    private void OpenWorkbook_Click(object sender, RoutedEventArgs e)
    {
        string? path = _selectedProject?.Runs.LastOrDefault()?.OutputPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            MessageBox.Show(this,
                string.IsNullOrWhiteSpace(path)
                    ? "还没有可打开的核对表，请先导入机器人工程。"
                    : "当前台账的最新快照文件不在原位置：\n" + path + "\n\n台账数据仍保存在本机。",
                AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        OpenWithShell(path!, FindAuditPath(path!));
    }

    private void ErrorBackButton_Click(object sender, RoutedEventArgs e)
    {
        ShowMostRecentLedger(_selectedProject);
    }

    private void OpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_outputDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + _outputDirectory + "\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法打开输出文件夹：\n" + ex.Message, AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ChangeOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择核对结果的保存文件夹",
            Multiselect = false
        };
        if (Directory.Exists(_outputDirectory)) dialog.InitialDirectory = _outputDirectory;
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;

        try
        {
            string selected = Path.GetFullPath(dialog.FolderName);
            Directory.CreateDirectory(selected);
            _outputDirectory = selected;
            _state = _store.Load();
            _state.OutputDirectory = selected;
            _store.Save(_state);
            UpdateOutputBar();
            RefreshRecentButton();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法更改输出文件夹：\n" + ex.Message, AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenWithShell(string filePath, string? auditPath = null)
    {
        try
        {
            LegacyWorkbookRepair.TryRepair(filePath, auditPath);
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            MessageBox.Show(this,
                "无法打开文件。请确认已安装 Excel 或 WPS，或手动前往输出文件夹打开。\n\n" + ex.Message,
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static bool HasFileDrop(DragEventArgs e) =>
        e.Data is not null && e.Data.GetDataPresent(DataFormats.FileDrop, true);

    private static DragDropEffects AcceptDropEffect(DragDropEffects allowed)
    {
        if ((allowed & DragDropEffects.Copy) != 0) return DragDropEffects.Copy;
        if ((allowed & DragDropEffects.Move) != 0) return DragDropEffects.Move;
        if ((allowed & DragDropEffects.Link) != 0) return DragDropEffects.Link;
        return DragDropEffects.Copy;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        bool canAccept = !_isBusy && HasFileDrop(e);
        if (!canAccept)
        {
            e.Effects = DragDropEffects.None;
            HideDragOverlay();
            e.Handled = true;
            return;
        }

        e.Effects = AcceptDropEffect(e.AllowedEffects);
        ShowDragOverlay();
        e.Handled = true;
        DateTime now = DateTime.UtcNow;
        if ((now - _lastDragOverLogUtc).TotalSeconds > 2)
        {
            _lastDragOverLogUtc = now;
            LogDrag($"DragOver accepted: event={e.RoutedEvent.Name}; allowed={e.AllowedEffects}; effects={e.Effects}");
        }
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        if (!IsMouseOver)
        {
            HideDragOverlay();
            _lastDragOverLogUtc = DateTime.MinValue;
        }
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        HideDragOverlay();
        _lastDragOverLogUtc = DateTime.MinValue;
        if (_isBusy)
        {
            LogDrag("WPF Drop ignored: already busy");
            return;
        }
        if (!HasFileDrop(e))
        {
            LogDrag("WPF Drop ignored: no FileDrop format; formats=" + DescribeFormats(e.Data));
            return;
        }
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
        {
            LogDrag("WPF Drop ignored: empty FileDrop payload");
            return;
        }
        LogDrag("WPF Drop: " + string.Join(" | ", paths.Take(5)));
        await HandleDroppedPathsAsync(paths);
    }

    private async Task HandleDroppedPathsAsync(string[] paths)
    {
        if (_isBusy || paths is null || paths.Length == 0) return;
        LogDrag("HandleDroppedPathsAsync: " + string.Join(" | ", paths.Take(5)));
        await RunCheckAsync(paths[0]);
    }

    private async void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var dialog = new OpenFolderDialog
        {
            Title = "选择包含 MAIN.JBI 的机器人工程文件夹",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            LogDrag("ChooseFolder: " + dialog.FolderName);
            await RunCheckAsync(dialog.FolderName);
        }
    }

    private async void ChooseArchive_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择机器人工程压缩包或 JBI 程序",
            Filter = "机器人工程压缩包 (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar|" +
                     "JBI 机器人程序 (*.jbi)|*.jbi|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            LogDrag("ChooseArchive: " + dialog.FileName);
            await RunCheckAsync(dialog.FileName);
        }
    }

    private void EnableDropOnVisualTree(DependencyObject element)
    {
        if (element is UIElement uiElement) uiElement.AllowDrop = true;
        int childCount = VisualTreeHelper.GetChildrenCount(element);
        for (int i = 0; i < childCount; i++)
            EnableDropOnVisualTree(VisualTreeHelper.GetChild(element, i));
    }

    private static string DescribeFormats(IDataObject? data)
    {
        if (data is null) return "<null>";
        try
        {
            string[] formats = data.GetFormats(autoConvert: false);
            return formats.Length == 0 ? "<none>" : string.Join(",", formats.Take(12));
        }
        catch
        {
            return "<format enumeration failed>";
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmDropFiles) return IntPtr.Zero;
        handled = true;
        var paths = new List<string>();
        try
        {
            uint count = DragQueryFile(wParam, 0xFFFFFFFF, null, 0);
            for (uint i = 0; i < count; i++)
            {
                uint length = DragQueryFile(wParam, i, null, 0);
                if (length == 0 || length > 32767) continue;
                var buffer = new StringBuilder((int)length + 2);
                DragQueryFile(wParam, i, buffer, (uint)buffer.Capacity);
                if (buffer.Length > 0) paths.Add(buffer.ToString());
            }
        }
        catch (Exception ex)
        {
            LogDrag("WM_DROPFILES error: " + ex.Message);
        }
        finally
        {
            DragFinish(wParam);
        }

        LogDrag($"WM_DROPFILES count={paths.Count}: " + string.Join(" | ", paths.Take(5)));
        if (paths.Count > 0)
        {
            // Leave the window procedure before doing any filesystem work.
            _ = Dispatcher.BeginInvoke(new Action(async () => await HandleDroppedPathsAsync(paths.ToArray())));
        }
        return IntPtr.Zero;
    }

    private void LogDrag(string message)
    {
        try
        {
            string logDir = _workspace?.LogsDirectory
                ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WeldPointChecker", "logs");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(
                Path.Combine(logDir, "drag.log"),
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}\r\n",
                new UTF8Encoding(false));
        }
        catch
        {
            // Drag diagnostics are best effort and must never interrupt a drop.
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern void DragAcceptFiles(IntPtr hWnd, bool fAccept);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint DragQueryFile(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern void DragFinish(IntPtr hDrop);

    private void ShowDragOverlay()
    {
        if (DragOverlay.Visibility != Visibility.Visible) DragOverlay.Visibility = Visibility.Visible;
    }

    private void HideDragOverlay()
    {
        if (DragOverlay.Visibility != Visibility.Collapsed) DragOverlay.Visibility = Visibility.Collapsed;
    }

    private void LogError(Exception ex)
    {
        try
        {
            string logDir = _workspace?.LogsDirectory
                ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WeldPointChecker", "logs");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(
                Path.Combine(logDir, "error.log"),
                $"[{DateTimeOffset.Now:O}] {AppInfo.Version}\r\n{ex}\r\n\r\n");
        }
        catch
        {
            // Logging must never hide the original error from the UI.
        }
    }
}
