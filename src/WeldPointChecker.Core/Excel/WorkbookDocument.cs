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
    public const string FooterText = "1.0904已设置保护，不可编辑。";
}
