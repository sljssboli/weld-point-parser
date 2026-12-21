using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace WeldPointChecker.Core.Excel;

/// <summary>
/// Writes a small, standards-based SpreadsheetML package. The layout mirrors the supplied
/// 机舱PLC18焊点统计表: one sheet per station, Robot / 主车型 / Config columns and dated
/// 焊点数量 columns. No Office installation or third-party library is needed.
/// </summary>
public static class XlsxWriter
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";

    private const string OfficeDocRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument";
    private const string WorksheetRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet";
    private const string StylesRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles";
    private const string CorePropsRel = "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties";
    private const string ExtendedPropsRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties";
    private const string WorksheetContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml";
    private const string StylesContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml";
    private const string WorkbookContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml";

    public static void Write(string filePath, WorkbookDocument document)
    {
        using var stream = new FileStream(filePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        Write(stream, document);
    }

    public static void Write(Stream output, WorkbookDocument document)
    {
        if (document.Sheets.Count == 0)
            throw new InvalidOperationException("工作簿至少需要一个工作表。");
        if (document.Runs.Count == 0)
            throw new InvalidOperationException("工作簿至少需要一个核对时间列。");

        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        WriteXml(zip, "[Content_Types].xml", BuildContentTypes(document.Sheets.Count));
        WriteXml(zip, "_rels/.rels", BuildPackageRels());
        WriteXml(zip, "docProps/core.xml", BuildCoreProperties(document));
        WriteXml(zip, "docProps/app.xml", BuildAppProperties());
        WriteXml(zip, "xl/workbook.xml", BuildWorkbook(document));
        WriteXml(zip, "xl/_rels/workbook.xml.rels", BuildWorkbookRels(document.Sheets.Count));
        WriteXmlEntry(zip, "xl/styles.xml", StylesXml);

        for (int i = 0; i < document.Sheets.Count; i++)
        {
            WorkbookSheetModel sheet = document.Sheets[i];
            string entryName = $"xl/worksheets/sheet{i + 1}.xml";
            ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using Stream entryStream = entry.Open();
            using var writer = XmlWriter.Create(entryStream, new XmlWriterSettings
            {
                Encoding = new UTF8Encoding(false),
                Indent = false,
                CloseOutput = false
            });
            WriteWorksheet(writer, document, sheet);
        }
    }

    private static XDocument BuildContentTypes(int sheetCount)
    {
        var types = new XElement(ContentTypes + "Types",
            new XElement(ContentTypes + "Default",
                new XAttribute("Extension", "rels"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(ContentTypes + "Default",
                new XAttribute("Extension", "xml"),
                new XAttribute("ContentType", "application/xml")),
            new XElement(ContentTypes + "Override",
                new XAttribute("PartName", "/xl/workbook.xml"),
                new XAttribute("ContentType", WorkbookContentType)),
            new XElement(ContentTypes + "Override",
                new XAttribute("PartName", "/xl/styles.xml"),
                new XAttribute("ContentType", StylesContentType)),
            new XElement(ContentTypes + "Override",
                new XAttribute("PartName", "/docProps/core.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-package.core-properties+xml")),
            new XElement(ContentTypes + "Override",
                new XAttribute("PartName", "/docProps/app.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.extended-properties+xml")));

        for (int i = 1; i <= sheetCount; i++)
        {
            types.Add(new XElement(ContentTypes + "Override",
                new XAttribute("PartName", $"/xl/worksheets/sheet{i}.xml"),
                new XAttribute("ContentType", WorksheetContentType)));
        }
        return new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), types);
    }

    private static XDocument BuildPackageRels() =>
        new(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(PkgRel + "Relationships",
                new XElement(PkgRel + "Relationship",
                    new XAttribute("Id", "rId1"),
                    new XAttribute("Type", OfficeDocRel),
                    new XAttribute("Target", "xl/workbook.xml")),
                new XElement(PkgRel + "Relationship",
                    new XAttribute("Id", "rId2"),
                    new XAttribute("Type", CorePropsRel),
                    new XAttribute("Target", "docProps/core.xml")),
                new XElement(PkgRel + "Relationship",
                    new XAttribute("Id", "rId3"),
                    new XAttribute("Type", ExtendedPropsRel),
                    new XAttribute("Target", "docProps/app.xml"))));

    private static XDocument BuildWorkbookRels(int sheetCount)
    {
        var rels = new XElement(PkgRel + "Relationships");
        for (int i = 1; i <= sheetCount; i++)
        {
            rels.Add(new XElement(PkgRel + "Relationship",
                new XAttribute("Id", $"rId{i}"),
                new XAttribute("Type", WorksheetRel),
                new XAttribute("Target", $"worksheets/sheet{i}.xml")));
        }
        rels.Add(new XElement(PkgRel + "Relationship",
            new XAttribute("Id", $"rId{sheetCount + 1}"),
            new XAttribute("Type", StylesRel),
            new XAttribute("Target", "styles.xml")));
        return new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), rels);
    }

    private static XDocument BuildWorkbook(WorkbookDocument document)
    {
        var sheets = new XElement(Main + "sheets");
        for (int i = 0; i < document.Sheets.Count; i++)
        {
            sheets.Add(new XElement(Main + "sheet",
                new XAttribute("name", document.Sheets[i].Name),
                new XAttribute("sheetId", i + 1),
                new XAttribute(Rel + "id", $"rId{i + 1}")));
        }

        return new XDocument(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(Main + "workbook",
                new XAttribute(XNamespace.Xmlns + "r", Rel.NamespaceName),
                new XElement(Main + "workbookPr", new XAttribute("date1904", "false")),
                new XElement(Main + "bookViews",
                    new XElement(Main + "workbookView",
                        new XAttribute("xWindow", "0"),
                        new XAttribute("yWindow", "0"),
                        new XAttribute("windowWidth", "24000"),
                        new XAttribute("windowHeight", "14000"),
                        new XAttribute("activeTab", "0"))),
                sheets,
                new XElement(Main + "calcPr",
                    new XAttribute("calcId", "191029"),
                    new XAttribute("fullCalcOnLoad", "1"))));
    }

    private static XDocument BuildCoreProperties(WorkbookDocument document)
    {
        XNamespace cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace dcterms = "http://purl.org/dc/terms/";
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        string created = document.CreatedAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        return new XDocument(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(cp + "coreProperties",
                new XAttribute(XNamespace.Xmlns + "cp", cp.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "dc", dc.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "dcterms", dcterms.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "xsi", xsi.NamespaceName),
                new XElement(dc + "creator", AppInfo.ProductNameEnglish),
                new XElement(cp + "lastModifiedBy", AppInfo.ProductNameEnglish),
                new XElement(dc + "title", document.Title),
                new XElement(dc + "subject", "焊点数量核对统计表"),
                new XElement(dc + "description", $"由{AppInfo.ProductName}从 Yaskawa JBI 调用链自动核对生成"),
                new XElement(dcterms + "created", new XAttribute(xsi + "type", "dcterms:W3CDTF"), created),
                new XElement(dcterms + "modified", new XAttribute(xsi + "type", "dcterms:W3CDTF"), created)));
    }

    private static XDocument BuildAppProperties()
    {
        XNamespace ext = "http://schemas.openxmlformats.org/officeDocument/2006/extended-properties";
        XNamespace vt = "http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes";
        return new XDocument(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(ext + "Properties",
                new XAttribute(XNamespace.Xmlns + "ext", ext.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "vt", vt.NamespaceName),
                new XElement(ext + "Application", AppInfo.ProductNameEnglish),
                new XElement(ext + "DocSecurity", "0"),
                new XElement(ext + "ScaleCrop", "false"),
                new XElement(ext + "Company", ""),
                new XElement(ext + "LinksUpToDate", "false"),
                new XElement(ext + "SharedDoc", "false"),
                new XElement(ext + "HyperlinksChanged", "false"),
                new XElement(ext + "AppVersion", "1.0")));
    }

    private static void WriteXml(ZipArchive zip, string entryName, XDocument document)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        using XmlWriter writer = XmlWriter.Create(stream, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = false,
            CloseOutput = false
        });
        document.Save(writer);
    }

    private static void WriteXmlEntry(ZipArchive zip, string entryName, string xml)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(xml);
    }

    private static void WriteWorksheet(XmlWriter xw, WorkbookDocument document, WorkbookSheetModel sheet)
    {
        const int lockedDataStyle = 1;
        const int unlockedFooterStyle = 2;
        const int unlockedHeaderStyle = 3;
        int runCount = document.Runs.Count;
        int lastCol = 3 + runCount;
        int rowCursor = 4;
        var merges = new List<string> { "A1:A3", "B1:B3", "C1:C3" };
        if (runCount > 1) merges.Add($"D1:{ColumnName(lastCol)}1");

        var blockMerges = new List<string>();
        foreach (WorkbookRobotModel robot in sheet.Robots)
        {
            int robotStart = rowCursor;
            foreach (WorkbookModelBlock model in robot.Models)
            {
                int modelStart = rowCursor;
                rowCursor += model.Configs.Count;
                int modelEnd = rowCursor - 1;
                if (modelEnd > modelStart) blockMerges.Add($"B{modelStart}:B{modelEnd}");
            }
            int robotEnd = rowCursor - 1;
            if (robotEnd > robotStart) blockMerges.Add($"A{robotStart}:A{robotEnd}");
        }
        merges.AddRange(blockMerges);
        int footerRow = rowCursor + 1;
        if (sheet.Robots.Count == 0)
        {
            footerRow = 5;
        }
        string? dataRange = sheet.Robots.Count == 0 || rowCursor <= 4
            ? null
            : $"A4:{ColumnName(lastCol)}{rowCursor - 1}";

        xw.WriteStartDocument();
        xw.WriteStartElement("worksheet", Main.NamespaceName);
        xw.WriteStartElement("sheetPr", Main.NamespaceName);
        xw.WriteStartElement("pageSetUpPr", Main.NamespaceName);
        xw.WriteAttributeString("fitToPage", "1");
        xw.WriteEndElement();
        xw.WriteEndElement();
        xw.WriteStartElement("dimension", Main.NamespaceName);
        xw.WriteAttributeString("ref", $"A1:{ColumnName(lastCol)}{footerRow}");
        xw.WriteEndElement();

        xw.WriteStartElement("sheetViews", Main.NamespaceName);
        xw.WriteStartElement("sheetView", Main.NamespaceName);
        xw.WriteAttributeString("workbookViewId", "0");
        xw.WriteStartElement("selection", Main.NamespaceName);
        xw.WriteAttributeString("activeCell", "A1");
        xw.WriteAttributeString("sqref", "A1");
        xw.WriteEndElement();
        xw.WriteEndElement();
        xw.WriteEndElement();

        xw.WriteStartElement("sheetFormatPr", Main.NamespaceName);
        xw.WriteAttributeString("defaultRowHeight", "15");
        xw.WriteEndElement();

        xw.WriteStartElement("cols", Main.NamespaceName);
        WriteColumn(xw, 1, 1, 16.0);
        WriteColumn(xw, 2, 2, 13.5);
        WriteColumn(xw, 3, 3, 10.0);
        if (lastCol >= 4) WriteColumn(xw, 4, lastCol, 17.0);
        xw.WriteEndElement();

        xw.WriteStartElement("sheetData", Main.NamespaceName);
        WriteRowStart(xw, 1);
        WriteCell(xw, 1, 1, unlockedHeaderStyle, "Robot");
        WriteCell(xw, 2, 1, unlockedHeaderStyle, "主车型");
        WriteCell(xw, 3, 1, unlockedHeaderStyle, "Config");
        WriteCell(xw, 4, 1, unlockedHeaderStyle, "时间");
        for (int c = 5; c <= lastCol; c++) WriteCell(xw, c, 1, unlockedHeaderStyle, null);
        WriteRowEnd(xw);

        WriteRowStart(xw, 2);
        for (int c = 1; c <= 3; c++) WriteCell(xw, c, 2, unlockedHeaderStyle, null);
        for (int j = 0; j < runCount; j++)
        {
            WorkbookRunHeader run = document.Runs[j];
            if (run.IsNumeric && int.TryParse(run.Label, NumberStyles.None, CultureInfo.InvariantCulture, out int dateValue))
                WriteNumber(xw, 4 + j, 2, unlockedHeaderStyle, dateValue);
            else
                WriteCell(xw, 4 + j, 2, unlockedHeaderStyle, run.Label);
        }
        WriteRowEnd(xw);

        WriteRowStart(xw, 3);
        for (int c = 1; c <= 3; c++) WriteCell(xw, c, 3, unlockedHeaderStyle, null);
        for (int j = 0; j < runCount; j++) WriteCell(xw, 4 + j, 3, unlockedHeaderStyle, "焊点数量");
        WriteRowEnd(xw);

        rowCursor = 4;
        foreach (WorkbookRobotModel robot in sheet.Robots)
        {
            int robotStart = rowCursor;
            foreach (WorkbookModelBlock model in robot.Models)
            {
                int modelStart = rowCursor;
                foreach (WorkbookConfigLine config in model.Configs)
                {
                    WriteRowStart(xw, rowCursor);
                    // Write every cell in the data block, including merged continuation and
                    // historical-empty cells, with the locked style so the protected range
                    // has no accidental unlocked holes.
                    WriteCell(xw, 1, rowCursor, lockedDataStyle, rowCursor == robotStart ? robot.RobotName : null);
                    WriteCell(xw, 2, rowCursor, lockedDataStyle, rowCursor == modelStart ? model.DisplayName : null);
                    WriteNumber(xw, 3, rowCursor, lockedDataStyle, config.ConfigCode);
                    for (int j = 0; j < runCount; j++)
                    {
                        int? count = j < config.Counts.Count ? config.Counts[j] : null;
                        if (count.HasValue) WriteNumber(xw, 4 + j, rowCursor, lockedDataStyle, count.Value);
                        else WriteCell(xw, 4 + j, rowCursor, lockedDataStyle, null);
                    }
                    WriteRowEnd(xw);
                    rowCursor++;
                }
            }
        }

        WriteRowStart(xw, footerRow);
        WriteCell(xw, 1, footerRow, unlockedFooterStyle, WorkbookDocument.FooterTextFor(dataRange));
        WriteRowEnd(xw);
        xw.WriteEndElement(); // sheetData

        xw.WriteStartElement("sheetProtection", Main.NamespaceName);
        xw.WriteAttributeString("sheet", "1");
        // Only cells using the locked data style are read-only. The default and header/footer
        // styles are explicitly unlocked in styles.xml, so empty cells and surrounding rows
        // remain editable while structure-changing actions cannot bypass the data lock.
        foreach (string attr in new[] { "formatCells", "formatColumns", "formatRows", "insertRows",
                     "insertColumns", "insertHyperlinks", "deleteColumns", "deleteRows", "sort",
                     "autoFilter", "pivotTables" })
        {
            xw.WriteAttributeString(attr, "1");
        }
        xw.WriteAttributeString("selectLockedCells", "0");
        xw.WriteAttributeString("selectUnlockedCells", "0");
        xw.WriteEndElement();

        xw.WriteStartElement("mergeCells", Main.NamespaceName);
        xw.WriteAttributeString("count", merges.Count.ToString(CultureInfo.InvariantCulture));
        foreach (string merge in merges)
        {
            xw.WriteStartElement("mergeCell", Main.NamespaceName);
            xw.WriteAttributeString("ref", merge);
            xw.WriteEndElement();
        }
        xw.WriteEndElement();

        xw.WriteStartElement("pageMargins", Main.NamespaceName);
        xw.WriteAttributeString("left", "0.7");
        xw.WriteAttributeString("right", "0.7");
        xw.WriteAttributeString("top", "0.75");
        xw.WriteAttributeString("bottom", "0.75");
        xw.WriteAttributeString("header", "0.3");
        xw.WriteAttributeString("footer", "0.3");
        xw.WriteEndElement();

        xw.WriteStartElement("pageSetup", Main.NamespaceName);
        xw.WriteAttributeString("paperSize", "9");
        xw.WriteAttributeString("orientation", "portrait");
        xw.WriteAttributeString("fitToWidth", "1");
        xw.WriteAttributeString("fitToHeight", "0");
        xw.WriteEndElement();

        xw.WriteEndElement(); // worksheet
        xw.WriteEndDocument();
        xw.Flush();
    }

    private static void WriteColumn(XmlWriter xw, int min, int max, double width)
    {
        xw.WriteStartElement("col", Main.NamespaceName);
        xw.WriteAttributeString("min", min.ToString(CultureInfo.InvariantCulture));
        xw.WriteAttributeString("max", max.ToString(CultureInfo.InvariantCulture));
        xw.WriteAttributeString("width", width.ToString(CultureInfo.InvariantCulture));
        xw.WriteAttributeString("customWidth", "1");
        xw.WriteEndElement();
    }

    private static void WriteRowStart(XmlWriter xw, int row)
    {
        xw.WriteStartElement("row", Main.NamespaceName);
        xw.WriteAttributeString("r", row.ToString(CultureInfo.InvariantCulture));
    }

    private static void WriteRowEnd(XmlWriter xw) => xw.WriteEndElement();

    private static void WriteNumber(XmlWriter xw, int col, int row, int style, int value)
    {
        xw.WriteStartElement("c", Main.NamespaceName);
        xw.WriteAttributeString("r", CellReference(col, row));
        xw.WriteAttributeString("s", style.ToString(CultureInfo.InvariantCulture));
        xw.WriteStartElement("v", Main.NamespaceName);
        xw.WriteString(value.ToString(CultureInfo.InvariantCulture));
        xw.WriteEndElement();
        xw.WriteEndElement();
    }

    private static void WriteCell(XmlWriter xw, int col, int row, int style, string? value)
    {
        xw.WriteStartElement("c", Main.NamespaceName);
        xw.WriteAttributeString("r", CellReference(col, row));
        xw.WriteAttributeString("s", style.ToString(CultureInfo.InvariantCulture));
        if (value is not null)
        {
            xw.WriteAttributeString("t", "inlineStr");
            xw.WriteStartElement("is", Main.NamespaceName);
            xw.WriteStartElement("t", Main.NamespaceName);
            if (value.Length > 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) || value.Contains('\n')))
                xw.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
            xw.WriteString(value);
            xw.WriteEndElement();
            xw.WriteEndElement();
        }
        xw.WriteEndElement();
    }

    private static string CellReference(int col, int row) => ColumnName(col) + row.ToString(CultureInfo.InvariantCulture);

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

    private const string StylesXml = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
  <fonts count="2">
    <font><sz val="11"/><color rgb="FF000000"/><name val="宋体"/><charset val="134"/><family val="2"/></font>
    <font><sz val="10"/><color rgb="FF595959"/><name val="宋体"/><charset val="134"/></font>
  </fonts>
  <fills count="2">
    <fill><patternFill patternType="none"/></fill>
    <fill><patternFill patternType="gray125"/></fill>
  </fills>
  <borders count="2">
    <border><left/><right/><top/><bottom/><diagonal/></border>
    <border>
      <left style="thin"><color rgb="FF000000"/></left>
      <right style="thin"><color rgb="FF000000"/></right>
      <top style="thin"><color rgb="FF000000"/></top>
      <bottom style="thin"><color rgb="FF000000"/></bottom>
      <diagonal/>
    </border>
  </borders>
  <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" applyProtection="1"><protection locked="0" hidden="0"/></xf></cellStyleXfs>
  <cellXfs count="4">
    <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyProtection="1"><protection locked="0" hidden="0"/></xf>
    <xf numFmtId="0" fontId="0" fillId="0" borderId="1" xfId="0" applyFont="1" applyBorder="1" applyAlignment="1" applyProtection="1">
      <alignment horizontal="center" vertical="center"/>
      <protection locked="1" hidden="0"/>
    </xf>
    <xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1" applyAlignment="1" applyProtection="1">
      <alignment vertical="center"/>
      <protection locked="0" hidden="0"/>
    </xf>
    <xf numFmtId="0" fontId="0" fillId="0" borderId="1" xfId="0" applyFont="1" applyBorder="1" applyAlignment="1" applyProtection="1">
      <alignment horizontal="center" vertical="center"/>
      <protection locked="0" hidden="0"/>
    </xf>
  </cellXfs>
  <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
  <dxfs count="0"/>
  <tableStyles count="0" defaultTableStyle="TableStyleMedium2" defaultPivotStyle="PivotStyleLight16"/>
</styleSheet>
""";
}
