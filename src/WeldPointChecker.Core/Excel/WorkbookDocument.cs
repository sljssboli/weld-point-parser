namespace WeldPointChecker.Core.Excel;

public sealed record WorkbookRunHeader(string Label)
{
    public bool IsNumeric => Label.Length == 8 && Label.All(char.IsAsciiDigit);
}

public sealed record WorkbookConfigLine(int ConfigCode, IReadOnlyList<int?> Counts);

public sealed record WorkbookModelBlock(string DisplayName, IReadOnlyList<WorkbookConfigLine> Configs);

public sealed record WorkbookRobotModel(string RobotName, IReadOnlyList<WorkbookModelBlock> Models);

public sealed record WorkbookSheetModel(string Name, IReadOnlyList<WorkbookRobotModel> Robots);

public sealed record WorkbookDocument(
    string Title,
    DateTimeOffset CreatedAt,
    IReadOnlyList<WorkbookRunHeader> Runs,
    IReadOnlyList<WorkbookSheetModel> Sheets)
{
    /// <summary>
    /// Footer text must describe the protection actually written for this sheet. Only the
    /// populated data range is locked; headers, footer and unused cells are unlocked.
    /// </summary>
    public static string FooterTextFor(string? dataRange) =>
        string.IsNullOrWhiteSpace(dataRange)
            ? "工作表已保护：当前无数据，全部单元格可编辑。"
            : $"工作表已保护：数据区 {dataRange} 不可编辑，其余单元格可编辑。";
}
