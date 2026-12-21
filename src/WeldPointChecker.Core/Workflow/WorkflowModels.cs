using System.Text.Json.Serialization;

namespace WeldPointChecker.Core.Workflow;

/// <summary>Built-in pipeline states. Display labels/order can be customised; these IDs never change.</summary>
public static class WorkflowStepIds
{
    public const string Receive = "receive";
    public const string LocateMain = "locate_main";
    public const string Discover = "discover";
    public const string ParseMain = "parse_main";
    public const string TraceCalls = "trace_calls";
    public const string SwitchCases = "switch_cases";
    public const string WeldProgram = "weld_program";
    public const string SpotCount = "spot_count";
    public const string Scope = "scope";
    public const string Compose = "compose";
    public const string Save = "save";
    public const string Done = "done";

    public static readonly string[] All =
    [
        Receive, LocateMain, Discover, ParseMain, TraceCalls, SwitchCases,
        WeldProgram, SpotCount, Scope, Compose, Save, Done
    ];
}

/// <summary>A structured runtime signal from the checker to the workflow state machine.</summary>
public sealed record WorkflowSignal(string StepId, string? Detail = null);

/// <summary>Persisted, user-editable presentation of the workflow state machine.</summary>
public sealed class WorkflowDefinition
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public List<WorkflowStepDefinition> Steps { get; set; } = WorkflowDefaults.CreateSteps();

    public static WorkflowDefinition CreateDefault() => new();

    /// <summary>
    /// Restores a stable set of built-in IDs after manual edits or a damaged/old JSON file.
    /// Order, label, description and visibility are user controlled.
    /// </summary>
    public void Normalize()
    {
        SchemaVersion = CurrentSchemaVersion;
        List<WorkflowStepDefinition> defaults = WorkflowDefaults.CreateSteps();
        var defaultById = defaults.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var result = new List<WorkflowStepDefinition>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (WorkflowStepDefinition? incoming in Steps ?? [])
        {
            if (incoming is null || string.IsNullOrWhiteSpace(incoming.Id) || !seen.Add(incoming.Id)) continue;
            if (!defaultById.TryGetValue(incoming.Id, out WorkflowStepDefinition? template)) continue;
            result.Add(new WorkflowStepDefinition
            {
                Id = incoming.Id,
                Label = string.IsNullOrWhiteSpace(incoming.Label) ? template.Label : incoming.Label.Trim(),
                Description = string.IsNullOrWhiteSpace(incoming.Description)
                    ? template.Description
                    : incoming.Description.Trim(),
                Visible = incoming.Visible
            });
        }
        // A previously saved file might predate a newly introduced built-in state. Keep the
        // user's customized order and append only the missing built-in states.
        foreach (WorkflowStepDefinition template in defaults)
        {
            if (!seen.Contains(template.Id)) result.Add(template);
        }
        Steps = result;
    }
}

public sealed class WorkflowStepDefinition
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Description { get; set; } = "";
    public bool Visible { get; set; } = true;

    [JsonIgnore]
    public string DefaultLabel => WorkflowDefaults.LabelOf(Id);

    [JsonIgnore]
    public string DefaultDescription => WorkflowDefaults.DescriptionOf(Id);
}

public static class WorkflowDefaults
{
    public static string LabelOf(string id) => id switch
    {
        WorkflowStepIds.Receive => "接收工程",
        WorkflowStepIds.LocateMain => "定位 MAIN.JBI",
        WorkflowStepIds.Discover => "发现机器人与工位",
        WorkflowStepIds.ParseMain => "读取 MAIN 主程序",
        WorkflowStepIds.TraceCalls => "追踪 CALL 调用链",
        WorkflowStepIds.SwitchCases => "解析 SWITCH / CASE",
        WorkflowStepIds.WeldProgram => "识别焊接程序",
        WorkflowStepIds.SpotCount => "统计 SVSPOTMOV",
        WorkflowStepIds.Scope => "应用核对范围开关",
        WorkflowStepIds.Compose => "生成核对表",
        WorkflowStepIds.Save => "保存台账",
        WorkflowStepIds.Done => "核对完成",
        _ => id
    };

    public static string DescriptionOf(string id) => id switch
    {
        WorkflowStepIds.Receive => "识别输入类型、名称与路径；压缩包则解压",
        WorkflowStepIds.LocateMain => "确认 MAIN.JBI 数量、位置及首个路径",
        WorkflowStepIds.Discover => "列出工位与机器人目录",
        WorkflowStepIds.ParseMain => "读取 MAIN.JBI 主程序与调用点",
        WorkflowStepIds.TraceCalls => "沿有效 CALL 解析被调用子程序",
        WorkflowStepIds.SwitchCases => "按主程序号 / Config 变量名解析 SWITCH / CASE 分支",
        WorkflowStepIds.WeldProgram => "识别含 SVSPOTMOV 的焊接程序",
        WorkflowStepIds.SpotCount => "按焊接程序累计 SVSPOTMOV 数量",
        WorkflowStepIds.Scope => "按主程序号 / 手动 Config 列表筛选本轮范围",
        WorkflowStepIds.Compose => "写入带本轮时间戳的 Excel",
        WorkflowStepIds.Save => "追加本轮历史列，持久化台账",
        WorkflowStepIds.Done => "本轮结果入账，可继续导入下一个工程",
        _ => ""
    };

    public static string RuntimeDetailOf(string id) => id switch
    {
        WorkflowStepIds.Receive => "正在识别输入并校验工程路径 …",
        WorkflowStepIds.LocateMain => "正在扫描机器人目录，定位 MAIN.JBI …",
        WorkflowStepIds.Discover => "正在发现机器人与工位 …",
        WorkflowStepIds.ParseMain => "正在读取 MAIN 主程序 …",
        WorkflowStepIds.TraceCalls => "正在沿 CALL 追踪子程序 …",
        WorkflowStepIds.SwitchCases => "正在解析 SWITCH / CASE 分支 …",
        WorkflowStepIds.WeldProgram => "正在识别焊接程序 …",
        WorkflowStepIds.SpotCount => "正在统计 SVSPOTMOV …",
        WorkflowStepIds.Scope => "正在应用核对范围开关 …",
        WorkflowStepIds.Compose => "正在汇总车型配置并写入带时间戳 Excel …",
        WorkflowStepIds.Save => "正在将本轮时间列写入本机台账 …",
        WorkflowStepIds.Done => "本轮核对完成并已入账，右侧台账已新增一列",
        _ => ""
    };

    public static List<WorkflowStepDefinition> CreateSteps()
    {
        return WorkflowStepIds.All.Select(id => new WorkflowStepDefinition
        {
            Id = id,
            Label = LabelOf(id),
            Description = DescriptionOf(id),
            Visible = true
        }).ToList();
    }
}

public enum WorkflowPhase
{
    Idle,
    Running,
    Completed,
    Failed
}

public enum WorkflowStepState
{
    Pending,
    Active,
    Done,
    Failed
}

public sealed class WorkflowStepView
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required string Description { get; init; }
    public required string Detail { get; init; }
    public required bool Visible { get; init; }
    public required int Ordinal { get; init; }
    public required WorkflowStepState State { get; init; }
}

public sealed class WorkflowSnapshot
{
    public required WorkflowPhase Phase { get; init; }
    public required IReadOnlyList<WorkflowStepView> Steps { get; init; }
    public required string CurrentId { get; init; }
    public required string Detail { get; init; }
    public required IReadOnlyList<string> History { get; init; }
    public required IReadOnlyDictionary<string, string> StepDetails { get; init; }

    public int VisibleStepCount => Steps.Count(s => s.Visible);
    public int CompletedVisibleStepCount => Steps.Count(s => s.Visible && s.State == WorkflowStepState.Done);
}
