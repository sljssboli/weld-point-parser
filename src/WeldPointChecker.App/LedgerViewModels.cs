namespace WeldPointChecker.App;

/// <summary>One displayed row of the persisted ledger, matching an Excel data row.</summary>
public sealed class LedgerRowView
{
    public string Robot { get; init; } = "";
    public string RobotText { get; init; } = "";
    public string Model { get; init; } = "";
    public string ModelText { get; init; } = "";
    public int Config { get; init; }
    public int?[] Cells { get; init; } = Array.Empty<int?>();
}

/// <summary>One worksheet of the ledger (one station), mirroring the generated workbook.</summary>
public sealed class LedgerSheetView
{
    public string Name { get; init; } = "";
    public IReadOnlyList<LedgerRowView> Rows { get; init; } = Array.Empty<LedgerRowView>();
}
