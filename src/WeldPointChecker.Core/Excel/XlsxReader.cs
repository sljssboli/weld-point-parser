using System.IO.Compression;
using System.Xml.Linq;

namespace WeldPointChecker.Core.Excel;

public sealed record XlsxSheet(
    string Name,
    IReadOnlyDictionary<string, string> Cells,
    IReadOnlyList<string> MergedRanges,
    bool IsProtected)
{
    public string? Get(string reference) => Cells.TryGetValue(reference, out string? value) ? value : null;
}

public sealed record XlsxSnapshot(IReadOnlyList<XlsxSheet> Sheets)
{
    public XlsxSheet? FindSheet(string name) =>
        Sheets.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Small OOXML reader used for post-write verification and automated tests.</summary>
public static class XlsxReader
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    public static XlsxSnapshot Read(string filePath)
    {
        using ZipArchive zip = ZipFile.OpenRead(filePath);

        XDocument workbook = LoadXml(zip, "xl/workbook.xml");
        XDocument rels = LoadXml(zip, "xl/_rels/workbook.xml.rels");
        var targets = rels.Root!
            .Elements(PkgRel + "Relationship")
            .ToDictionary(
                e => (string?)e.Attribute("Id") ?? "",
                e => (string?)e.Attribute("Target") ?? "",
                StringComparer.Ordinal);

        var sharedStrings = new List<string>();
        ZipArchiveEntry? sharedEntry = zip.GetEntry("xl/sharedStrings.xml");
        if (sharedEntry is not null)
        {
            using Stream sharedStream = sharedEntry.Open();
            XDocument sst = XDocument.Load(sharedStream);
            foreach (XElement si in sst.Descendants(Main + "si"))
            {
                sharedStrings.Add(string.Concat(si.Descendants(Main + "t").Select(t => t.Value)));
            }
        }

        var sheets = new List<XlsxSheet>();
        foreach (XElement sheetElement in workbook.Descendants(Main + "sheet"))
        {
            string name = (string?)sheetElement.Attribute("name") ?? "";
            string id = (string?)sheetElement.Attribute(Rel + "id") ?? "";
            if (!targets.TryGetValue(id, out string? target)) continue;
            string partPath = ResolvePartPath("xl", target);
            XDocument doc = LoadXml(zip, partPath);
            var cells = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (XElement c in doc.Descendants(Main + "c"))
            {
                string? reference = (string?)c.Attribute("r");
                if (string.IsNullOrEmpty(reference)) continue;
                string? type = (string?)c.Attribute("t");
                string? value = null;
                if (type == "inlineStr")
                {
                    value = string.Concat(c.Descendants(Main + "t").Select(t => t.Value));
                }
                else if (type == "s")
                {
                    string? raw = c.Element(Main + "v")?.Value;
                    if (int.TryParse(raw, out int index) && index >= 0 && index < sharedStrings.Count)
                        value = sharedStrings[index];
                }
                else
                {
                    value = c.Element(Main + "v")?.Value;
                }

                if (value is not null) cells[reference] = value;
            }

            var merges = doc.Descendants(Main + "mergeCell")
                .Select(m => (string?)m.Attribute("ref"))
                .Where(r => !string.IsNullOrEmpty(r))
                .Cast<string>()
                .ToList();
            bool isProtected = doc.Root?.Element(Main + "sheetProtection") is not null;
            sheets.Add(new XlsxSheet(name, cells, merges, isProtected));
        }

        return new XlsxSnapshot(sheets);
    }

    private static XDocument LoadXml(ZipArchive zip, string partPath)
    {
        ZipArchiveEntry entry = zip.GetEntry(partPath)
            ?? throw new InvalidDataException("XLSX 缺少部件：" + partPath);
        using Stream stream = entry.Open();
        return XDocument.Load(stream);
    }

    private static string ResolvePartPath(string baseDirectory, string target)
    {
        string normalized = target.Replace('\\', '/');
        if (normalized.StartsWith("/", StringComparison.Ordinal)) return normalized.TrimStart('/');
        string combined = baseDirectory.TrimEnd('/') + "/" + normalized;
        var stack = new List<string>();
        foreach (string segment in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
            }
            else stack.Add(segment);
        }
        return string.Join("/", stack);
    }
}
