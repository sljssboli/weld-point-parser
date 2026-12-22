using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using WeldPointChecker.Core.Ledger;

namespace WeldPointChecker.Core.Workspace;

/// <summary>
/// A portable factory data directory. One directory corresponds to one site/factory and
/// contains every persisted artifact: ledger, workflow definition, output workbooks and logs.
/// Moving, zipping or handing over the directory keeps the whole history together.
/// </summary>
public sealed class FactoryWorkspace
{
    public const string StateFileName = "state.json";
    public const string WorkflowFileName = "workflow.json";
    public const string OutputFolderName = "核对结果";
    public const string LogsFolderName = "logs";
    public const string MarkerFileName = "factory.json";
    public const int MarkerSchemaVersion = 1;

    public string RootPath { get; }

    public string Name
    {
        get
        {
            string trimmed = RootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string name = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(name) ? trimmed : name;
        }
    }

    public string StatePath => Path.Combine(RootPath, StateFileName);
    public string WorkflowPath => Path.Combine(RootPath, WorkflowFileName);
    public string OutputDirectory => Path.Combine(RootPath, OutputFolderName);
    public string LogsDirectory => Path.Combine(RootPath, LogsFolderName);
    public string MarkerPath => Path.Combine(RootPath, MarkerFileName);
    public bool HasLedger => File.Exists(StatePath);

    private FactoryWorkspace(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
            throw new ArgumentException("工厂数据目录不能为空。", nameof(rootPath));
        RootPath = Path.GetFullPath(rootPath.Trim().Trim('"'));
    }

    public static FactoryWorkspace ForRoot(string rootPath) => new(rootPath);

    public static FactoryWorkspace OpenOrCreate(string rootPath)
    {
        FactoryWorkspace workspace = new(rootPath);
        workspace.EnsureCreated();
        return workspace;
    }

    public void EnsureCreated()
    {
        Directory.CreateDirectory(RootPath);
        Directory.CreateDirectory(OutputDirectory);
        Directory.CreateDirectory(LogsDirectory);
        if (!File.Exists(MarkerPath)) WriteMarker();
    }

    private void WriteMarker()
    {
        var marker = new
        {
            schemaVersion = MarkerSchemaVersion,
            kind = "factory-workspace",
            name = Name,
            application = AppInfo.ProductNameEnglish,
            createdAt = DateTimeOffset.Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
        };
        File.WriteAllText(
            MarkerPath,
            JsonSerializer.Serialize(marker, MarkerJsonOptions),
            new UTF8Encoding(false));
    }

    internal static readonly JsonSerializerOptions MarkerJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}

/// <summary>
/// Remembers the last opened factory directory on this machine. Only a small pointer lives
/// outside the portable directory; all ledgers and outputs stay inside it.
/// </summary>
public sealed class WorkspaceLocator
{
    public string PointerPath { get; }

    public static string DefaultPointerPath => Path.Combine(
        LegacyDataDirectory, "workspace.json");

    public static string LegacyDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WeldPointChecker");

    public static string LegacyStatePath => Path.Combine(LegacyDataDirectory, FactoryWorkspace.StateFileName);
    public static string LegacyWorkflowPath => Path.Combine(LegacyDataDirectory, FactoryWorkspace.WorkflowFileName);
    public static string LegacyLogsDirectory => Path.Combine(LegacyDataDirectory, FactoryWorkspace.LogsFolderName);

    public static bool HasLegacyLedger => File.Exists(LegacyStatePath);

    public WorkspaceLocator() : this(DefaultPointerPath) { }

    public WorkspaceLocator(string pointerPath)
    {
        PointerPath = Path.GetFullPath(pointerPath);
    }

    public string? Load()
    {
        try
        {
            if (!File.Exists(PointerPath)) return null;
            WorkspacePointer? pointer = JsonSerializer.Deserialize<WorkspacePointer>(
                File.ReadAllText(PointerPath, Encoding.UTF8),
                FactoryWorkspace.MarkerJsonOptions);
            string? root = pointer?.DataRoot?.Trim();
            if (string.IsNullOrWhiteSpace(root)) return null;
            string full = Path.GetFullPath(root);
            return Directory.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public void Remember(FactoryWorkspace workspace)
    {
        string? directory = Path.GetDirectoryName(PointerPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var recent = LoadRecent();
        recent.RemoveAll(p => string.Equals(p, workspace.RootPath, StringComparison.OrdinalIgnoreCase));
        recent.Insert(0, workspace.RootPath);
        if (recent.Count > 8) recent = recent.Take(8).ToList();
        var pointer = new WorkspacePointer
        {
            SchemaVersion = 1,
            DataRoot = workspace.RootPath,
            Name = workspace.Name,
            LastUsedAt = DateTimeOffset.Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            Recent = recent
        };
        string json = JsonSerializer.Serialize(pointer, FactoryWorkspace.MarkerJsonOptions);
        string temp = PointerPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, PointerPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
        }
    }

    /// <summary>Existing recent factory directories, most recent first.</summary>
    public List<string> LoadRecent()
    {
        try
        {
            if (!File.Exists(PointerPath)) return [];
            WorkspacePointer? pointer = JsonSerializer.Deserialize<WorkspacePointer>(
                File.ReadAllText(PointerPath, Encoding.UTF8),
                FactoryWorkspace.MarkerJsonOptions);
            var result = new List<string>();
            foreach (string? candidate in pointer?.Recent ?? [])
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                string full;
                try { full = Path.GetFullPath(candidate); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                if (!Directory.Exists(full)) continue;
                if (result.Contains(full, StringComparer.OrdinalIgnoreCase)) continue;
                result.Add(full);
            }
            if (!string.IsNullOrWhiteSpace(pointer?.DataRoot))
            {
                try
                {
                    string latest = Path.GetFullPath(pointer.DataRoot);
                    if (Directory.Exists(latest) &&
                        !result.Contains(latest, StringComparer.OrdinalIgnoreCase))
                        result.Insert(0, latest);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
            }
            return result;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public sealed class WorkspacePointer
    {
        public int SchemaVersion { get; set; } = 1;
        public string DataRoot { get; set; } = "";
        public string Name { get; set; } = "";
        public string LastUsedAt { get; set; } = "";
        public List<string> Recent { get; set; } = [];
    }
}

/// <summary>
/// Copies a legacy machine-wide ledger (%LOCALAPPDATA%\WeldPointChecker) into a portable
/// factory directory. The source files stay untouched so rollback is always possible.
/// </summary>
public static class FactoryWorkspaceMigration
{
    public static bool MigrateFromLegacy(FactoryWorkspace target, DateTimeOffset now) =>
        MigrateFromLegacy(
            target,
            WorkspaceLocator.LegacyStatePath,
            WorkspaceLocator.LegacyWorkflowPath,
            now);

    public static bool MigrateFromLegacy(
        FactoryWorkspace target,
        string legacyStatePath,
        string legacyWorkflowPath,
        DateTimeOffset now)
    {
        if (File.Exists(target.StatePath)) return false;
        if (string.IsNullOrWhiteSpace(legacyStatePath) || !File.Exists(legacyStatePath)) return false;

        target.EnsureCreated();
        LedgerState state = new LedgerStore(legacyStatePath).Load();

        string outputDirectory = target.OutputDirectory;
        string? CopyReferencedFile(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            string fileName = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(fileName)) return null;
            string destination = Path.Combine(outputDirectory, fileName);
            if (!File.Exists(destination))
            {
                try { File.Copy(path, destination, overwrite: false); }
                catch (IOException) { return File.Exists(destination) ? destination : null; }
            }
            return destination;
        }

        foreach (ProjectLedger project in state.Projects ?? [])
        {
            foreach (RunLedger run in project.Runs ?? [])
            {
                run.OutputPath = CopyReferencedFile(run.OutputPath) ?? run.OutputPath;
                run.AuditPath = CopyReferencedFile(run.AuditPath) ?? run.AuditPath;
            }
        }
        state.LastWorkbookPath = CopyReferencedFile(state.LastWorkbookPath) ?? state.LastWorkbookPath;
        state.OutputDirectory = outputDirectory;

        if (!string.IsNullOrWhiteSpace(legacyWorkflowPath) &&
            File.Exists(legacyWorkflowPath) &&
            !File.Exists(target.WorkflowPath))
        {
            try { File.Copy(legacyWorkflowPath, target.WorkflowPath, overwrite: false); }
            catch (IOException) { /* an existing workflow wins */ }
        }

        new LedgerStore(target.StatePath, target.RootPath).Save(state);
        _ = now;
        return true;
    }
}
