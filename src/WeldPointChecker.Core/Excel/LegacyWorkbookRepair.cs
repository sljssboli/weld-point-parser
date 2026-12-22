using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WeldPointChecker.Core.Excel;

/// <summary>
/// Workbooks written before v1.8.4 used either allow-edit ranges or an all-cells-locked
/// style. Rebuild those snapshots with the current sheet layout so the data cells are
/// protected and everything outside the data block stays editable.
/// </summary>
public static class LegacyWorkbookRepair
{
    public static bool TryRepair(string workbookPath, string? auditPath = null)
    {
        if (string.IsNullOrWhiteSpace(workbookPath) || !File.Exists(workbookPath)) return false;
        XlsxSnapshot snapshot;
        try
        {
            snapshot = XlsxReader.Read(workbookPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or InvalidDataException or InvalidOperationException)
        {
            return false;
        }
        if (!snapshot.Sheets.Any(NeedsRepair)) return false;
        WorkbookDocument? document = TryReconstruct(snapshot, workbookPath);
        if (document is null) return false;

        string temp = workbookPath + ".protect-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            XlsxWriter.Write(temp, document);
            File.Move(temp, workbookPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or InvalidOperationException)
        {
            TryDelete(temp);
            return false;
        }
        UpdateAuditHash(auditPath, workbookPath);
        return true;
    }

    private static bool NeedsRepair(XlsxSheet sheet) =>
        sheet.EditableRanges.Count > 0 || sheet.DefaultCellLocked;

    private static WorkbookDocument? TryReconstruct(XlsxSnapshot snapshot, string workbookPath)
    {
        if (snapshot.Sheets.Count == 0) return null;
        XlsxSheet first = snapshot.Sheets[0];
        int runCount = 0;
        for (int col = 4; col <= MaxColumn(first); col++)
        {
            if (!string.IsNullOrWhiteSpace(Cell(first, col, 2))) runCount = col - 3;
        }
        if (runCount <= 0) return null;

        var runs = new List<WorkbookRunHeader>(runCount);
        for (int j = 0; j < runCount; j++)
        {
            string label = Cell(first, 4 + j, 2) ?? "";
            if (string.IsNullOrWhiteSpace(label)) return null;
            runs.Add(new WorkbookRunHeader(label));
        }

        var sheets = new List<WorkbookSheetModel>();
        foreach (XlsxSheet sheet in snapshot.Sheets)
        {
            WorkbookSheetModel? model = ReconstructSheet(sheet, runCount);
            if (model is null) return null;
            sheets.Add(model);
        }

        return new WorkbookDocument(
            Path.GetFileNameWithoutExtension(workbookPath),
            new DateTimeOffset(File.GetLastWriteTimeUtc(workbookPath), TimeSpan.Zero).ToLocalTime(),
            runs,
            sheets);
    }

    private static WorkbookSheetModel? ReconstructSheet(XlsxSheet sheet, int runCount)
    {
        var cellsByRow = new SortedDictionary<int, List<(int Col, string Value)>>();
        foreach ((string reference, string value) in sheet.Cells)
        {
            (int col, int row) = ParseReference(reference);
            if (row < 4) continue;
            if (!cellsByRow.TryGetValue(row, out var list))
            {
                list = [];
                cellsByRow[row] = list;
            }
            list.Add((col, value));
        }

        int footerRow = cellsByRow
            .Where(pair => pair.Value.Any(cell => cell.Col == 1 && IsFooterText(cell.Value)))
            .Select(pair => pair.Key)
            .DefaultIfEmpty(int.MaxValue)
            .Min();

        var robots = new List<WorkbookRobotModel>();
        var robotModels = new List<WorkbookModelBlock>();
        var robotName = "";
        var modelName = "";
        var configLines = new List<WorkbookConfigLine>();
        string? lastRobot = null;
        string? lastModel = null;

        foreach ((int row, List<(int Col, string Value)> cells) in cellsByRow)
        {
            if (row >= footerRow) break;
            var byCol = new Dictionary<int, string>();
            foreach ((int col, string value) in cells) byCol[col] = value;
            if (!byCol.TryGetValue(3, out string? configText) ||
                !int.TryParse(configText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int config))
                continue;

            string? rowRobot = byCol.GetValueOrDefault(1);
            string? rowModel = byCol.GetValueOrDefault(2);
            if (!string.IsNullOrWhiteSpace(rowRobot)) lastRobot = rowRobot.Trim();
            if (!string.IsNullOrWhiteSpace(rowModel)) lastModel = rowModel.Trim();
            if (lastRobot is null || lastModel is null) return null;

            if (!string.Equals(robotName, lastRobot, StringComparison.Ordinal))
            {
                if (robotName.Length > 0)
                {
                    if (configLines.Count > 0) robotModels.Add(new WorkbookModelBlock(modelName, configLines));
                    robots.Add(new WorkbookRobotModel(robotName, robotModels));
                }
                robotName = lastRobot;
                robotModels = [];
                modelName = "";
                configLines = [];
            }
            if (!string.Equals(modelName, lastModel, StringComparison.Ordinal))
            {
                if (configLines.Count > 0) robotModels.Add(new WorkbookModelBlock(modelName, configLines));
                modelName = lastModel;
                configLines = [];
            }

            var counts = new List<int?>(runCount);
            for (int j = 0; j < runCount; j++)
            {
                counts.Add(byCol.TryGetValue(4 + j, out string? countText) &&
                           int.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count)
                    ? count
                    : null);
            }
            configLines.Add(new WorkbookConfigLine(config, counts));
        }

        if (robotName.Length > 0)
        {
            if (configLines.Count > 0) robotModels.Add(new WorkbookModelBlock(modelName, configLines));
            robots.Add(new WorkbookRobotModel(robotName, robotModels));
        }
        if (robots.Count == 0) return null;
        return new WorkbookSheetModel(sheet.Name, robots);
    }

    private static bool IsFooterText(string value) =>
        value.StartsWith("工作表已保护", StringComparison.Ordinal) ||
        value.Contains("已设置保护", StringComparison.Ordinal);

    private static string? Cell(XlsxSheet sheet, int col, int row) =>
        sheet.Get(ColumnName(col) + row.ToString(CultureInfo.InvariantCulture));

    private static int MaxColumn(XlsxSheet sheet)
    {
        int max = 0;
        foreach (string reference in sheet.Cells.Keys)
            max = Math.Max(max, ParseReference(reference).Col);
        return max;
    }

    private static string ColumnName(int column)
    {
        Span<char> buffer = stackalloc char[8];
        int index = buffer.Length;
        while (column > 0)
        {
            column--;
            buffer[--index] = (char)('A' + column % 26);
            column /= 26;
        }
        return new string(buffer[index..]);
    }

    private static (int Col, int Row) ParseReference(string reference)
    {
        int col = 0, i = 0;
        while (i < reference.Length && char.IsLetter(reference[i]))
        {
            col = col * 26 + (char.ToUpperInvariant(reference[i]) - 'A' + 1);
            i++;
        }
        int row = int.TryParse(reference.AsSpan(i), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : 0;
        return (col, row);
    }

    private static void UpdateAuditHash(string? auditPath, string workbookPath)
    {
        if (string.IsNullOrWhiteSpace(auditPath) || !File.Exists(auditPath)) return;
        try
        {
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(workbookPath))).ToLowerInvariant();
            JsonNode? root = JsonNode.Parse(File.ReadAllText(auditPath, Encoding.UTF8));
            if (root is not JsonObject obj || !obj.ContainsKey("核对表SHA256")) return;
            string? previous = obj["核对表SHA256"]?.GetValue<string>();
            if (string.Equals(previous, hash, StringComparison.OrdinalIgnoreCase)) return;
            obj["核对表SHA256"] = hash;
            string json = obj.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            File.WriteAllText(auditPath, json, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Audit metadata is secondary; the repaired workbook is already valid.
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }
}
