using System.Text.RegularExpressions;
using WeldPointChecker.Core.Text;

namespace WeldPointChecker.Core.Analysis;

public static class RobotDiscovery
{
    private static readonly Regex NamedRobotRegex = new(
        @"^(?<station>[A-Za-z][A-Za-z0-9_-]*?\d)[_-]?R(?<number>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ShortRobotRegex = new(
        @"^(?:R|RB|ROBOT)[_-]?(?<number>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> GenericParents = new(StringComparer.OrdinalIgnoreCase)
    {
        "Robot", "Robots", "机器人", "工程", "Project", "Projects", "Jobs", "Job",
        "Programs", "Program", "程序", "线体", "Line", "Backup", "备份"
    };

    public static IReadOnlyList<RobotRoot> Discover(string projectRoot, IProgress<string>? progress = null)
    {
        if (!Directory.Exists(projectRoot))
            throw new WeldInputException("找不到要分析的工程文件夹：\n" + projectRoot);

        string fullRoot = Path.GetFullPath(projectRoot);
        var robotRoots = new List<string>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false
        };

        // Include the root itself in the search.
        var candidates = new List<string> { fullRoot };
        try
        {
            candidates.AddRange(Directory.EnumerateDirectories(fullRoot, "*", options));
        }
        catch (UnauthorizedAccessException)
        {
            // The root may still contain directly accessible robot folders.
        }

        foreach (string dir in candidates)
        {
            try
            {
                if (File.Exists(Path.Combine(dir, "MAIN.JBI"))) robotRoots.Add(dir);
            }
            catch
            {
                // Ignore directories we cannot inspect.
            }
        }

        if (robotRoots.Count == 0)
        {
            throw new WeldInputException(
                "没有找到机器人工程。\n\n" +
                "请拖入完整工程文件夹或 ZIP 压缩包；工程里至少应有一个包含 MAIN.JBI 的机器人目录。");
        }

        var result = new List<RobotRoot>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in robotRoots.OrderBy(d => Path.GetRelativePath(fullRoot, d), NaturalStringComparer.Instance))
        {
            ResolveNames(fullRoot, dir, result, used);
        }

        progress?.Report($"已定位 {result.Count} 台机器人");
        return result
            .OrderBy(r => r.Station, NaturalStringComparer.Instance)
            .ThenBy(r => r.RobotName, NaturalStringComparer.Instance)
            .ToList();
    }

    private static void ResolveNames(string root, string dir, List<RobotRoot> result, HashSet<string> used)
    {
        string baseName = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "Robot";
        string parentName = Path.GetFileName(Path.GetDirectoryName(dir) ?? root);

        string station;
        string robotName;

        Match named = NamedRobotRegex.Match(baseName);
        if (named.Success)
        {
            station = SafeSheetName(named.Groups["station"].Value);
            int number = int.Parse(named.Groups["number"].Value, System.Globalization.CultureInfo.InvariantCulture);
            robotName = $"{station}_R{number:D2}";
        }
        else if (ShortRobotRegex.Match(baseName) is { Success: true } shortRobot &&
                 !string.IsNullOrWhiteSpace(parentName) &&
                 !GenericParents.Contains(parentName) &&
                 !string.Equals(parentName, "Robot", StringComparison.OrdinalIgnoreCase))
        {
            station = SafeSheetName(parentName);
            int number = int.Parse(shortRobot.Groups["number"].Value, System.Globalization.CultureInfo.InvariantCulture);
            robotName = $"{station}_R{number:D2}";
        }
        else
        {
            station = SafeSheetName(baseName);
            robotName = baseName.Trim();
        }

        robotName = robotName.Trim();
        if (robotName.Length == 0) robotName = "Robot";

        string candidate = robotName;
        int suffix = 2;
        while (!used.Add(station + "\u001F" + candidate))
        {
            candidate = $"{robotName}_{suffix++}";
        }

        result.Add(new RobotRoot(station, candidate, dir));
    }

    public static string SafeSheetName(string name)
    {
        char[] invalid = ['\\', '/', '?', '*', '[', ']', ':'];
        var chars = name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray();
        string s = new string(chars).Trim().Trim('\'');
        if (s.Length == 0) s = "工位";
        if (s.Length > 31) s = s[..31];
        return s;
    }
}

public class WeldInputException : Exception
{
    public WeldInputException(string message) : base(message) { }
    public WeldInputException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// The project was analysed and its main programs were saved, but the engineer has not yet
/// added/enabled a Config that matches any welding row. The UI uses this to open the
/// manual Config editor instead of a dead-end error.
/// </summary>
public sealed class ScopeConfigurationException : WeldInputException
{
    public ScopeConfigurationException(string message) : base(message) { }
}
