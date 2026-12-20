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
            definition.Normalize();
            return definition;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Presentation settings must never prevent the checker from opening.
            return WorkflowDefinition.CreateDefault();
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
