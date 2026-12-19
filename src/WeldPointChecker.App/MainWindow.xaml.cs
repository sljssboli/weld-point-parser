using System.ComponentModel;
using System.Diagnostics;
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
using WeldPointChecker.Core.Ledger;
using WeldPointChecker.Core.Pipeline;
using WeldPointChecker.Core.Text;

namespace WeldPointChecker.App;

public partial class MainWindow : Window
{
    private readonly LaunchOptions _launch;
    private readonly CheckService _service = new();
    private readonly LedgerStore _store;
    private LedgerState _state;
    private string _outputDirectory;
    private CheckOutcome? _lastOutcome;
    private ProjectLedger? _selectedProject;
    private string? _selectedStation;
    private List<LedgerSheetView> _ledgerSheets = [];
    private bool _isBusy;
    private DateTime _lastDragOverLogUtc = DateTime.MinValue;
    private const int WmDropFiles = 0x0233;

    public MainWindow(LaunchOptions launch)
    {
        InitializeComponent();
        Title = $"焊点清点台 v{AppInfo.Version} · WeldPointChecker";
        _launch = launch;
        _store = new LedgerStore(launch.StatePath ?? LedgerStore.DefaultStatePath);
        _state = _store.Load();
        _outputDirectory = Path.GetFullPath(
            launch.OutputDirectory ?? _state.OutputDirectory ?? CheckService.DefaultOutputDirectory);

        // Register on the window with handledEventsToo=true. Some inner WPF controls
        // (DataGrid, ScrollViewer, TextBox-like templates) mark drag events handled, which
        // used to make a drop over their area silently disappear.
        AddHandler(DragDrop.DragEnterEvent, new DragEventHandler(Window_DragOver), true);
        AddHandler(DragDrop.DragOverEvent, new DragEventHandler(Window_DragOver), true);
        AddHandler(DragDrop.DragLeaveEvent, new DragEventHandler(Window_DragLeave), true);
        AddHandler(DragDrop.DropEvent, new DragEventHandler(Window_Drop), true);

        UpdateOutputBar();
        RefreshRecentButton();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
            // Independent Explorer drop fallback. This is separate from WPF's OLE drop
            // target and still works if WPF routes a drop over an inner control away.
            DragAcceptFiles(source.Handle, true);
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
            ShowMostRecentLedger();
        }
    }

    private void ShowIdle()
    {
        IdlePanel.Visibility = Visibility.Visible;
        BusyPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
    }

    private void ShowBusy(string inputPath)
    {
        IdlePanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        BusyPanel.Visibility = Visibility.Visible;
        string displayName = inputPath;
        try { displayName = Path.GetFileName(Path.TrimEndingDirectorySeparator(inputPath)); }
        catch { /* keep the full input as display name */ }
        if (string.IsNullOrWhiteSpace(displayName)) displayName = inputPath;
        BusyTitle.Text = "正在核对「" + displayName + "」…";
        BusyDetail.Text = "正在读取机器人工程 …";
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
            ShowIdle();
            return;
        }

        ProjectLedger? project = preferred is { Runs.Count: > 0 } ? preferred : null;
        project ??= projects.FirstOrDefault(p => p.Runs.Any(r =>
            string.Equals(r.OutputPath, _state.LastWorkbookPath, StringComparison.OrdinalIgnoreCase)));
        project ??= projects.OrderByDescending(p => ParseRunTimestamp(p.Runs[^1].Timestamp)).First();
        ShowLedger(project, null, null);
    }

    private static DateTimeOffset ParseRunTimestamp(string value) =>
        DateTimeOffset.TryParse(value, out DateTimeOffset parsed) ? parsed : DateTimeOffset.MinValue;

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private void ShowLedger(ProjectLedger project, CheckOutcome? outcome, string? requestedStation)
    {
        if (outcome is not null && !project.Runs.Any(r => SamePath(r.OutputPath, outcome.WorkbookPath)))
            outcome = null;
        _selectedProject = project;
        _ledgerSheets = BuildLedgerSheets(project);
        if (_ledgerSheets.Count == 0 || project.Runs.Count == 0)
        {
            ShowIdle();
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
        OpenWithShell(run.OutputPath);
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
            Width = new DataGridLength(130)
        });
        PreviewGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "主车型",
            Binding = new Binding(nameof(LedgerRowView.ModelText)),
            Width = new DataGridLength(145)
        });
        PreviewGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "Config",
            Binding = new Binding(nameof(LedgerRowView.Config)),
            Width = new DataGridLength(78)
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
                MinWidth = 112,
                HeaderStyle = (Style)FindResource("PreviewHeaderStyle")
            });
        }

        PreviewGrid.ItemsSource = sheet.Rows;
        PreviewSummaryText.Text =
            $"工作表 {sheet.Name} · {sheet.Rows.Count} 行 · {_selectedProject.Runs.Count} 轮核对";
    }

    private static List<LedgerSheetView> BuildLedgerSheets(ProjectLedger project)
    {
        var stationNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (RunLedger run in project.Runs)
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
            for (int runIndex = 0; runIndex < project.Runs.Count; runIndex++)
            {
                foreach ((string cellKey, int count) in project.Runs[runIndex].Counts)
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
                            Cells = new int?[project.Runs.Count]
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
        _isBusy = true;
        RefreshRecentButton();
        HideDragOverlay();
        ShowBusy(inputPath);
        try
        {
            var options = new CheckOptions
            {
                OutputDirectory = _outputDirectory,
                StatePath = _launch.StatePath,
                LineName = _launch.LineName
            };
            var progress = new Progress<string>(message =>
            {
                if (_isBusy) BusyDetail.Text = message;
            });
            CheckOutcome outcome = await Task.Run(() => _service.Run(inputPath, options, progress));
            _lastOutcome = outcome;
            _state = _store.Load();
            _outputDirectory = outcome.OutputDirectory;
            ProjectLedger? ledgerProject = _state.Projects.FirstOrDefault(p =>
                p.Runs.Any(r => string.Equals(r.OutputPath, outcome.WorkbookPath, StringComparison.OrdinalIgnoreCase)));
            if (ledgerProject is null)
            {
                ShowError("核对表已生成，但本机台账中没有找到这次记录，无法显示历史台账。\n\n" + outcome.WorkbookPath);
            }
            else
            {
                _selectedStation = null;
                ShowLedger(ledgerProject, outcome, null);
            }
        }
        catch (WeldInputException ex)
        {
            ShowError(ex.Message);
        }
        catch (Exception ex)
        {
            LogError(ex);
            ShowError(
                "核对过程中出现异常：\n" + ex.Message +
                "\n\n请确认工程文件未被其他程序占用，然后重新拖入工程重试。如仍失败，可查看 %LOCALAPPDATA%\\WeldPointChecker\\logs\\error.log。");
        }
        finally
        {
            _isBusy = false;
            RefreshRecentButton();
        }
    }

    private void UpdateOutputBar()
    {
        OutputPathText.Text = _outputDirectory;
        OutputPathText.ToolTip = _outputDirectory;
    }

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
    }

    private void RecentButton_Click(object sender, RoutedEventArgs e)
    {
        string? path = _state.LastWorkbookPath ?? _lastOutcome?.WorkbookPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            RefreshRecentButton();
            return;
        }
        OpenWithShell(path!);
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
        OpenWithShell(path!);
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

    private void OpenWithShell(string filePath)
    {
        try
        {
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

    private static void LogDrag(string message)
    {
        try
        {
            string logDir = Path.Combine(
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

    private static void LogError(Exception ex)
    {
        try
        {
            string logDir = Path.Combine(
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
