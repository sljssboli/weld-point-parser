using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace WeldPointChecker.Core.Ledger;

public sealed class LedgerStore(string statePath)
{
    public string StatePath { get; } = Path.GetFullPath(statePath);

    public static string DefaultStatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WeldPointChecker",
        "state.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public LedgerState Load()
    {
        if (!File.Exists(StatePath)) return new LedgerState();
        try
        {
            string json = File.ReadAllText(StatePath, Encoding.UTF8);
            LedgerState? state = JsonSerializer.Deserialize<LedgerState>(json, JsonOptions);
            if (state is null) return new LedgerState();
            if (state.SchemaVersion != LedgerState.CurrentSchemaVersion)
            {
                // v1 numbered Config blocks sequentially (1.., 11.., 21..). v2 uses the real
                // I003 CASE values and must not mix its history columns with the old layout.
                return new LedgerState();
            }
            state.Projects ??= [];
            foreach (ProjectLedger project in state.Projects)
            {
                project.Scope ??= new ProjectScopeSettings();
                project.Scope.Normalize();
            }
            state.LastWorkbookPath = string.IsNullOrWhiteSpace(state.LastWorkbookPath)
                ? null
                : state.LastWorkbookPath;
            return state;
        }
        catch (JsonException)
        {
            // A damaged history index must not stop a fresh check. Keep the damaged file as
            // evidence for diagnosis and continue with a new ledger.
            try
            {
                string backup = StatePath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".bak";
                File.Move(StatePath, backup, overwrite: false);
            }
            catch
            {
                // Ignore backup failures; the original state file is left untouched.
            }
            return new LedgerState();
        }
    }

    public void Save(LedgerState state)
    {
        string? directory = Path.GetDirectoryName(StatePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        string json = JsonSerializer.Serialize(state, JsonOptions);
        string temp = StatePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, StatePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
        }
    }
}
