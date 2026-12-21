using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using WeldPointChecker.Core.Ledger;

namespace WeldPointChecker.Core.Workflow;

/// <summary>Stores the editable workflow state-machine definition next to the ledger state.</summary>
public sealed class WorkflowStore(string workflowPath)
{
    public string WorkflowPath { get; } = Path.GetFullPath(workflowPath);

    public static string DefaultWorkflowPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WeldPointChecker",
        "workflow.json");

    public static string PathForState(string statePath)
    {
        string full = Path.GetFullPath(statePath);
        return string.Equals(full, Path.GetFullPath(LedgerStore.DefaultStatePath), StringComparison.OrdinalIgnoreCase)
            ? DefaultWorkflowPath
            : Path.Combine(Path.GetDirectoryName(full) ?? ".", "workflow.json");
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public WorkflowDefinition Load()
    {
        if (!File.Exists(WorkflowPath))
        {
            WorkflowDefinition fresh = WorkflowDefinition.CreateDefault();
            fresh.Normalize();
            return fresh;
        }
        try
        {
            WorkflowDefinition definition =
                JsonSerializer.Deserialize<WorkflowDefinition>(File.ReadAllText(WorkflowPath, Encoding.UTF8), JsonOptions)
                ?? WorkflowDefinition.CreateDefault();
            if (definition.SchemaVersion < WorkflowDefinition.CurrentSchemaVersion)
                definition = MigrateFromV1(definition);
            UpgradeDefaultDescriptions(definition);
            definition.Normalize();
            return definition;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Presentation settings must never prevent the checker from opening.
            return WorkflowDefinition.CreateDefault();
        }
    }

    /// <summary>
    /// v1.3.0 stored five coarse states. Keep any manual labels/hidden flags while expanding
    /// the five states into the detailed v1.4 state machine.
    /// </summary>
    private static WorkflowDefinition MigrateFromV1(WorkflowDefinition old)
    {
        WorkflowDefinition fresh = WorkflowDefinition.CreateDefault();
        var oldById = new Dictionary<string, WorkflowStepDefinition>(StringComparer.Ordinal);
        foreach (WorkflowStepDefinition step in old.Steps ?? []) oldById.TryAdd(step.Id, step);
        foreach (WorkflowStepDefinition step in fresh.Steps)
        {
            string oldId = step.Id == WorkflowStepIds.TraceCalls ? "trace" : step.Id;
            if (!oldById.TryGetValue(oldId, out WorkflowStepDefinition? legacy)) continue;
            if (!string.IsNullOrWhiteSpace(legacy.Label) &&
                !string.Equals(legacy.Label, LegacyLabelOf(oldId), StringComparison.Ordinal))
                step.Label = legacy.Label.Trim();
            if (!string.IsNullOrWhiteSpace(legacy.Description) &&
                !string.Equals(legacy.Description, LegacyDescriptionOf(oldId), StringComparison.Ordinal))
                step.Description = legacy.Description.Trim();
            step.Visible = legacy.Visible;
        }
        return fresh;
    }

    private static string LegacyLabelOf(string id) => id switch
    {
        "receive" => "接收工程",
        "trace" => "分析调用链",
        "compose" => "生成核对表",
        "save" => "保存台账",
        "done" => "核对完成",
        _ => ""
    };

    private static string LegacyDescriptionOf(string id) => id switch
    {
        "receive" => "校验输入，定位 MAIN.JBI；必要时解压工程包",
        "trace" => "发现工位与机器人，沿 CALL / SWITCH CASE 追踪调用链",
        "compose" => "归并主车型与 Config，写入带本轮时间戳的 Excel",
        "save" => "追加本轮历史列，保存到本机持久化台账",
        "done" => "本轮结果入账，可直接继续导入下一个工程",
        _ => ""
    };

    /// <summary>
    /// Old defaults hard-coded the I001/I003 variable names or the SVSPOTMOV count
    /// instruction. Upgrade only untouched defaults so engineer-edited text stays intact.
    /// </summary>
    private static void UpgradeDefaultDescriptions(WorkflowDefinition definition)
    {
        foreach (WorkflowStepDefinition step in definition.Steps ?? [])
        {
            if (step.Id == WorkflowStepIds.SpotCount &&
                string.Equals(step.Label, "统计 SVSPOTMOV", StringComparison.Ordinal))
            {
                step.Label = WorkflowDefaults.LabelOf(WorkflowStepIds.SpotCount);
            }
            if (step.Id == WorkflowStepIds.SwitchCases &&
                string.Equals(step.Description, "读取 I001 主车型与 I003 Config 分支", StringComparison.Ordinal))
            {
                step.Description = WorkflowDefaults.DescriptionOf(WorkflowStepIds.SwitchCases);
            }
            else if (step.Id == WorkflowStepIds.Scope &&
                     string.Equals(step.Description, "按主车型 / Config 开关筛选本轮范围", StringComparison.Ordinal))
            {
                step.Description = WorkflowDefaults.DescriptionOf(WorkflowStepIds.Scope);
            }
            else if (step.Id == WorkflowStepIds.WeldProgram &&
                     string.Equals(step.Description, "识别含 SVSPOTMOV 的焊接程序", StringComparison.Ordinal))
            {
                step.Description = WorkflowDefaults.DescriptionOf(WorkflowStepIds.WeldProgram);
            }
            else if (step.Id == WorkflowStepIds.SpotCount &&
                     string.Equals(step.Description, "按焊接程序累计 SVSPOTMOV 数量", StringComparison.Ordinal))
            {
                step.Description = WorkflowDefaults.DescriptionOf(WorkflowStepIds.SpotCount);
            }
        }
    }

    public void Save(WorkflowDefinition definition)
    {
        definition.Normalize();
        string? directory = Path.GetDirectoryName(WorkflowPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        string json = JsonSerializer.Serialize(definition, JsonOptions);
        string temp = WorkflowPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, WorkflowPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
        }
    }
}
