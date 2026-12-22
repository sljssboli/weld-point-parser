using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WeldPointChecker.Core;
using WeldPointChecker.Core.Workflow;

namespace WeldPointChecker.App;

public partial class WorkflowEditorWindow : Window
{
    private readonly List<WorkflowStepEditItem> _items;
    private readonly List<EditorRow> _rows = [];

    public WorkflowDefinition? Result { get; private set; }

    public WorkflowEditorWindow(WorkflowDefinition current)
    {
        InitializeComponent();
        _items = current.Steps.Select(Clone).ToList();
        RenderRows();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is System.Windows.Interop.HwndSource source)
            DarkTitleBar.Apply(source.Handle);
    }

    private static WorkflowStepEditItem Clone(WorkflowStepDefinition step) => new()
    {
        Id = step.Id,
        Label = step.Label,
        Description = step.Description,
        Visible = step.Visible
    };

    private void RenderRows()
    {
        RowsPanel.Children.Clear();
        _rows.Clear();
        for (int i = 0; i < _items.Count; i++)
        {
            int index = i;
            var row = new EditorRow(_items[i]);
            row.IndexText.Text = (i + 1).ToString("00");
            row.UpButton.IsEnabled = i > 0;
            row.DownButton.IsEnabled = i < _items.Count - 1;
            row.UpButton.Click += (_, _) => MoveRow(index, -1);
            row.DownButton.Click += (_, _) => MoveRow(index, 1);
            _rows.Add(row);
            RowsPanel.Children.Add(row.Container);
        }
    }

    private void CaptureRows()
    {
        for (int i = 0; i < _rows.Count && i < _items.Count; i++)
        {
            _items[i].Label = _rows[i].LabelBox.Text.Trim();
            _items[i].Description = _rows[i].DescriptionBox.Text.Trim();
            _items[i].Visible = _rows[i].VisibleBox.IsChecked == true;
        }
    }

    private void MoveRow(int index, int delta)
    {
        CaptureRows();
        int target = index + delta;
        if (target < 0 || target >= _items.Count) return;
        (_items[index], _items[target]) = (_items[target], _items[index]);
        RenderRows();
    }

    private void RestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        _items.Clear();
        _items.AddRange(WorkflowDefinition.CreateDefault().Steps.Select(Clone));
        RenderRows();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        CaptureRows();
        int blank = _items.FindIndex(item => string.IsNullOrWhiteSpace(item.Label));
        if (blank >= 0)
        {
            MessageBox.Show(this, $"第 {blank + 1} 个步骤的名称不能为空。", AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_items.All(item => !item.Visible))
        {
            MessageBox.Show(this, "至少要保留一个可见步骤。", AppInfo.ProductName,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var definition = new WorkflowDefinition
        {
            Steps = _items.Select(item => new WorkflowStepDefinition
            {
                Id = item.Id,
                Label = item.Label,
                Description = item.Description,
                Visible = item.Visible
            }).ToList()
        };
        definition.Normalize();
        Result = definition;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private sealed class WorkflowStepEditItem
    {
        public string Id { get; init; } = "";
        public string Label { get; set; } = "";
        public string Description { get; set; } = "";
        public bool Visible { get; set; } = true;
    }

    private sealed class EditorRow
    {
        private static readonly Brush FieldBorder = new SolidColorBrush(Color.FromRgb(0x3D, 0x44, 0x4E));
        private static readonly Brush FieldBackground = new SolidColorBrush(Color.FromRgb(0x17, 0x1A, 0x1E));
        private static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(0xDD, 0xE1, 0xE7));

        public Border Container { get; }
        public TextBlock IndexText { get; } = new() { FontSize = 12, FontWeight = FontWeights.Bold };
        public TextBox LabelBox { get; }
        public TextBox DescriptionBox { get; }
        public CheckBox VisibleBox { get; }
        public Button UpButton { get; }
        public Button DownButton { get; }

        public EditorRow(WorkflowStepEditItem item)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(185) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            Grid.SetColumn(IndexText, 0);

            LabelBox = MakeField(item.Label);
            Grid.SetColumn(LabelBox, 1);
            DescriptionBox = MakeField(item.Description);
            Grid.SetColumn(DescriptionBox, 2);
            DescriptionBox.Margin = new Thickness(8, 0, 8, 0);
            VisibleBox = new CheckBox
            {
                IsChecked = item.Visible,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "是否在状态机中显示这一步"
            };
            Grid.SetColumn(VisibleBox, 3);

            var arrows = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            UpButton = MakeArrow("↑", "上移");
            DownButton = MakeArrow("↓", "下移");
            arrows.Children.Add(UpButton);
            arrows.Children.Add(DownButton);
            Grid.SetColumn(arrows, 4);
            grid.Children.Add(IndexText);
            grid.Children.Add(LabelBox);
            grid.Children.Add(DescriptionBox);
            grid.Children.Add(VisibleBox);
            grid.Children.Add(arrows);

            Container = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x28, 0x2D, 0x35)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x31, 0x37, 0x3F)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 9, 10, 9),
                Margin = new Thickness(4, 4, 4, 4),
                Child = grid
            };
        }

        private static TextBox MakeField(string text) => new()
        {
            Text = text,
            FontFamily = (FontFamily)Application.Current.FindResource("UiFont"),
            FontSize = 12.5,
            Foreground = Ink,
            Background = FieldBackground,
            BorderBrush = FieldBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 6),
            VerticalContentAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = false
        };

        private static Button MakeArrow(string content, string tooltip)
        {
            var button = new Button
            {
                Content = content,
                ToolTip = tooltip,
                Style = (Style)Application.Current.FindResource("GhostButton"),
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(0),
                Width = 31,
                Height = 32,
                Margin = new Thickness(2, 0, 2, 0)
            };
            return button;
        }
    }
}
