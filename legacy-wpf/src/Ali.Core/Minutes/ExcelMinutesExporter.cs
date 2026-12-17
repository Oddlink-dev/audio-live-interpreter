using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Ali.Core.Captions;

namespace Ali.Core.Minutes;

/// <summary>외부 NuGet 의존성 없이 ECMA-376 표준 .xlsx 회의록 파일을 원자적으로 생성한다.</summary>
public static class ExcelMinutesExporter
{
    public const int MaxCellLength = 32_767;
    private const int TruncatedPrefixLength = 32_764;
    private const string SheetName = "회의록";

    private const string ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string PackageRelsNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string SpreadsheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string OfficeDocRelsNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string XmlNs = "http://www.w3.org/XML/1998/namespace";

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly char[] FormulaTriggerChars = ['=', '+', '-', '@', '\t', '\r'];

    /// <summary>자막 행 목록을 .xlsx 파일로 내보낸다.</summary>
    public static void Export(
        string filePath,
        MinutesLanguageClassification classification,
        IReadOnlyList<CaptionRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var entries = new List<MinutesEntry>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var hasTarget = row.TranslationState is TranslationState.Partial or TranslationState.Final
                && !string.IsNullOrWhiteSpace(row.TargetText);
            entries.Add(new MinutesEntry(
                SyncKey: i + 1,
                Timestamp: (row.SourceFinalizedAt ?? row.UpdatedAt).ToLocalTime(),
                SourceText: row.SourceText,
                TargetText: hasTarget ? row.TargetText : null));
        }

        Export(filePath, classification, entries);
    }

    /// <summary>회의록 항목 목록을 .xlsx 파일로 원자적(.tmp → 교체) 내보낸다.</summary>
    public static void Export(
        string filePath,
        MinutesLanguageClassification classification,
        IReadOnlyList<MinutesEntry> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(classification);
        ArgumentNullException.ThrowIfNull(entries);

        var fullPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("출력 디렉터리를 확인할 수 없습니다.");
        Directory.CreateDirectory(directory);

        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
            {
                WriteXmlEntry(archive, "[Content_Types].xml", WriteContentTypes);
                WriteXmlEntry(archive, "_rels/.rels", WriteRootRelationships);
                WriteXmlEntry(archive, "xl/workbook.xml", WriteWorkbook);
                WriteXmlEntry(archive, "xl/_rels/workbook.xml.rels", WriteWorkbookRelationships);
                WriteXmlEntry(archive, "xl/styles.xml", WriteStyles);
                WriteXmlEntry(archive, "xl/worksheets/sheet1.xml", w => WriteWorksheet(w, classification, entries));
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // best-effort cleanup
                }
            }
        }
    }

    /// <summary>XML 1.0 비허용 문자(제어문자·고립 서로게이트·0xFFFE·0xFFFF 등)를 제거한다.</summary>
    public static string SanitizeXmlText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && XmlConvert.IsXmlSurrogatePair(value[i + 1], c))
                {
                    sb.Append(c);
                    sb.Append(value[i + 1]);
                    i++;
                }

                continue;
            }

            if (char.IsLowSurrogate(c))
            {
                continue;
            }

            if (XmlConvert.IsXmlChar(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>수식 인젝션 방어(' 접두)와 32,767자 셀 상한 절단을 적용해 안전한 셀 텍스트를 생성한다.</summary>
    public static string FormatSafeCellText(string? value)
    {
        var sanitized = SanitizeXmlText(value);
        if (sanitized.Length == 0)
        {
            return string.Empty;
        }

        if (IsFormulaTrigger(sanitized))
        {
            sanitized = "'" + sanitized;
        }

        if (sanitized.Length > MaxCellLength)
        {
            var cut = TruncatedPrefixLength;
            if (cut > 0 && char.IsHighSurrogate(sanitized[cut - 1]))
            {
                cut--;
            }

            sanitized = string.Concat(sanitized.AsSpan(0, cut), "...");
        }

        return sanitized;
    }

    private static bool IsFormulaTrigger(string text)
    {
        if (Array.IndexOf(FormulaTriggerChars, text[0]) >= 0)
        {
            return true;
        }

        var trimmed = text.AsSpan().TrimStart();
        return !trimmed.IsEmpty && Array.IndexOf(FormulaTriggerChars, trimmed[0]) >= 0;
    }

    private static void WriteXmlEntry(ZipArchive archive, string entryName, Action<XmlWriter> writeAction)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var entryStream = entry.Open();
        var settings = new XmlWriterSettings
        {
            Encoding = Utf8NoBom,
            Indent = false,
            OmitXmlDeclaration = false,
            NewLineHandling = NewLineHandling.Entitize,
        };
        using var writer = XmlWriter.Create(entryStream, settings);
        writeAction(writer);
        writer.Flush();
    }

    private static void WriteContentTypes(XmlWriter writer)
    {
        writer.WriteStartDocument();
        writer.WriteStartElement("Types", ContentTypesNs);

        WriteDefaultType(writer, "rels", "application/vnd.openxmlformats-package.relationships+xml");
        WriteDefaultType(writer, "xml", "application/xml");
        WriteOverrideType(writer, "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
        WriteOverrideType(writer, "/xl/styles.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");
        WriteOverrideType(writer, "/xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteDefaultType(XmlWriter writer, string extension, string contentType)
    {
        writer.WriteStartElement("Default", ContentTypesNs);
        writer.WriteAttributeString("Extension", extension);
        writer.WriteAttributeString("ContentType", contentType);
        writer.WriteEndElement();
    }

    private static void WriteOverrideType(XmlWriter writer, string partName, string contentType)
    {
        writer.WriteStartElement("Override", ContentTypesNs);
        writer.WriteAttributeString("PartName", partName);
        writer.WriteAttributeString("ContentType", contentType);
        writer.WriteEndElement();
    }

    private static void WriteRootRelationships(XmlWriter writer)
    {
        writer.WriteStartDocument();
        writer.WriteStartElement("Relationships", PackageRelsNs);
        WriteRelationship(
            writer,
            "rId1",
            "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument",
            "xl/workbook.xml");
        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteWorkbook(XmlWriter writer)
    {
        writer.WriteStartDocument();
        writer.WriteStartElement("workbook", SpreadsheetNs);
        writer.WriteAttributeString("xmlns", "r", null, OfficeDocRelsNs);

        writer.WriteStartElement("sheets", SpreadsheetNs);
        writer.WriteStartElement("sheet", SpreadsheetNs);
        writer.WriteAttributeString("name", SheetName);
        writer.WriteAttributeString("sheetId", "1");
        writer.WriteAttributeString("id", OfficeDocRelsNs, "rId1");
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteWorkbookRelationships(XmlWriter writer)
    {
        writer.WriteStartDocument();
        writer.WriteStartElement("Relationships", PackageRelsNs);
        WriteRelationship(
            writer,
            "rId1",
            "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet",
            "worksheets/sheet1.xml");
        WriteRelationship(
            writer,
            "rId2",
            "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles",
            "styles.xml");
        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteRelationship(XmlWriter writer, string id, string type, string target)
    {
        writer.WriteStartElement("Relationship", PackageRelsNs);
        writer.WriteAttributeString("Id", id);
        writer.WriteAttributeString("Type", type);
        writer.WriteAttributeString("Target", target);
        writer.WriteEndElement();
    }

    private static void WriteStyles(XmlWriter writer)
    {
        writer.WriteStartDocument();
        writer.WriteStartElement("styleSheet", SpreadsheetNs);

        // fonts (0: 본문, 1: 굵은 헤더)
        writer.WriteStartElement("fonts", SpreadsheetNs);
        writer.WriteAttributeString("count", "2");
        WriteFont(writer, bold: false);
        WriteFont(writer, bold: true);
        writer.WriteEndElement();

        // ECMA-376 규격상 fill 0(none), fill 1(gray125)이 반드시 선점되어야 Excel에서 서식이 깨지지 않는다.
        writer.WriteStartElement("fills", SpreadsheetNs);
        writer.WriteAttributeString("count", "2");
        WriteFill(writer, "none");
        WriteFill(writer, "gray125");
        writer.WriteEndElement();

        writer.WriteStartElement("borders", SpreadsheetNs);
        writer.WriteAttributeString("count", "1");
        writer.WriteStartElement("border", SpreadsheetNs);
        writer.WriteElementString("left", SpreadsheetNs, string.Empty);
        writer.WriteElementString("right", SpreadsheetNs, string.Empty);
        writer.WriteElementString("top", SpreadsheetNs, string.Empty);
        writer.WriteElementString("bottom", SpreadsheetNs, string.Empty);
        writer.WriteElementString("diagonal", SpreadsheetNs, string.Empty);
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteStartElement("cellStyleXfs", SpreadsheetNs);
        writer.WriteAttributeString("count", "1");
        writer.WriteStartElement("xf", SpreadsheetNs);
        writer.WriteAttributeString("numFmtId", "0");
        writer.WriteAttributeString("fontId", "0");
        writer.WriteAttributeString("fillId", "0");
        writer.WriteAttributeString("borderId", "0");
        writer.WriteEndElement();
        writer.WriteEndElement();

        // cellXfs (0: 본문 줄바꿈+상단정렬, 1: 굵은 헤더)
        writer.WriteStartElement("cellXfs", SpreadsheetNs);
        writer.WriteAttributeString("count", "2");

        writer.WriteStartElement("xf", SpreadsheetNs);
        writer.WriteAttributeString("numFmtId", "0");
        writer.WriteAttributeString("fontId", "0");
        writer.WriteAttributeString("fillId", "0");
        writer.WriteAttributeString("borderId", "0");
        writer.WriteAttributeString("xfId", "0");
        writer.WriteAttributeString("applyAlignment", "1");
        writer.WriteStartElement("alignment", SpreadsheetNs);
        writer.WriteAttributeString("vertical", "top");
        writer.WriteAttributeString("wrapText", "1");
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteStartElement("xf", SpreadsheetNs);
        writer.WriteAttributeString("numFmtId", "0");
        writer.WriteAttributeString("fontId", "1");
        writer.WriteAttributeString("fillId", "0");
        writer.WriteAttributeString("borderId", "0");
        writer.WriteAttributeString("xfId", "0");
        writer.WriteAttributeString("applyFont", "1");
        writer.WriteAttributeString("applyAlignment", "1");
        writer.WriteStartElement("alignment", SpreadsheetNs);
        writer.WriteAttributeString("vertical", "center");
        writer.WriteAttributeString("wrapText", "1");
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteEndElement(); // cellXfs

        writer.WriteStartElement("cellStyles", SpreadsheetNs);
        writer.WriteAttributeString("count", "1");
        writer.WriteStartElement("cellStyle", SpreadsheetNs);
        writer.WriteAttributeString("name", "Normal");
        writer.WriteAttributeString("xfId", "0");
        writer.WriteAttributeString("builtinId", "0");
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteEndElement(); // styleSheet
        writer.WriteEndDocument();
    }

    private static void WriteFont(XmlWriter writer, bool bold)
    {
        writer.WriteStartElement("font", SpreadsheetNs);
        if (bold)
        {
            writer.WriteElementString("b", SpreadsheetNs, string.Empty);
        }

        writer.WriteStartElement("sz", SpreadsheetNs);
        writer.WriteAttributeString("val", "11");
        writer.WriteEndElement();

        writer.WriteStartElement("name", SpreadsheetNs);
        writer.WriteAttributeString("val", "Malgun Gothic");
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WriteFill(XmlWriter writer, string patternType)
    {
        writer.WriteStartElement("fill", SpreadsheetNs);
        writer.WriteStartElement("patternFill", SpreadsheetNs);
        writer.WriteAttributeString("patternType", patternType);
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WriteWorksheet(
        XmlWriter writer,
        MinutesLanguageClassification classification,
        IReadOnlyList<MinutesEntry> entries)
    {
        writer.WriteStartDocument();
        writer.WriteStartElement("worksheet", SpreadsheetNs);

        // ECMA-376 스키마 순서상 <cols>는 반드시 <sheetData> 이전에 배치되어야 한다.
        writer.WriteStartElement("cols", SpreadsheetNs);
        if (classification.IsForeign)
        {
            WriteColumnWidth(writer, 1, 8);
            WriteColumnWidth(writer, 2, 22);
            WriteColumnWidth(writer, 3, 52);
            WriteColumnWidth(writer, 4, 52);
        }
        else
        {
            WriteColumnWidth(writer, 1, 8);
            WriteColumnWidth(writer, 2, 22);
            WriteColumnWidth(writer, 3, 60);
        }

        writer.WriteEndElement(); // cols

        writer.WriteStartElement("sheetData", SpreadsheetNs);

        // 헤더 행 (1행)
        writer.WriteStartElement("row", SpreadsheetNs);
        writer.WriteAttributeString("r", "1");
        WriteInlineStringCell(writer, "A1", "번호", styleIndex: 1);
        WriteInlineStringCell(writer, "B1", "시각", styleIndex: 1);
        if (classification.IsForeign)
        {
            var srcLabel = $"원문 ({MinutesFileNaming.SanitizeLangSuffix(classification.SourceLanguageCode)})";
            var tgtLabel = $"번역 ({MinutesFileNaming.SanitizeLangSuffix(classification.TargetLanguageCode)})";
            WriteInlineStringCell(writer, "C1", srcLabel, styleIndex: 1);
            WriteInlineStringCell(writer, "D1", tgtLabel, styleIndex: 1);
        }
        else
        {
            WriteInlineStringCell(writer, "C1", "내용 (한국어)", styleIndex: 1);
        }

        writer.WriteEndElement(); // header row

        // 본문 행 (2행~)
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var rowNumber = i + 2;
            var rowStr = rowNumber.ToString(CultureInfo.InvariantCulture);
            var seqNumber = entry.SyncKey > 0 ? entry.SyncKey : i + 1;
            var timestampStr = entry.Timestamp is { } ts
                ? ts.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : string.Empty;

            writer.WriteStartElement("row", SpreadsheetNs);
            writer.WriteAttributeString("r", rowStr);

            WriteNumericCell(writer, $"A{rowStr}", seqNumber, styleIndex: 0);
            WriteInlineStringCell(writer, $"B{rowStr}", timestampStr, styleIndex: 0);
            WriteInlineStringCell(writer, $"C{rowStr}", FormatSafeCellText(entry.SourceText), styleIndex: 0);

            if (classification.IsForeign)
            {
                WriteInlineStringCell(writer, $"D{rowStr}", FormatSafeCellText(entry.TargetText), styleIndex: 0);
            }

            writer.WriteEndElement();
        }

        writer.WriteEndElement(); // sheetData
        writer.WriteEndElement(); // worksheet
        writer.WriteEndDocument();
    }

    private static void WriteColumnWidth(XmlWriter writer, int index, double width)
    {
        var idx = index.ToString(CultureInfo.InvariantCulture);
        writer.WriteStartElement("col", SpreadsheetNs);
        writer.WriteAttributeString("min", idx);
        writer.WriteAttributeString("max", idx);
        writer.WriteAttributeString("width", width.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("customWidth", "1");
        writer.WriteEndElement();
    }

    private static void WriteNumericCell(XmlWriter writer, string cellRef, int value, int styleIndex)
    {
        writer.WriteStartElement("c", SpreadsheetNs);
        writer.WriteAttributeString("r", cellRef);
        writer.WriteAttributeString("s", styleIndex.ToString(CultureInfo.InvariantCulture));
        writer.WriteElementString("v", SpreadsheetNs, value.ToString(CultureInfo.InvariantCulture));
        writer.WriteEndElement();
    }

    private static void WriteInlineStringCell(XmlWriter writer, string cellRef, string text, int styleIndex)
    {
        writer.WriteStartElement("c", SpreadsheetNs);
        writer.WriteAttributeString("r", cellRef);
        writer.WriteAttributeString("s", styleIndex.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("t", "inlineStr");

        writer.WriteStartElement("is", SpreadsheetNs);
        writer.WriteStartElement("t", SpreadsheetNs);
        writer.WriteAttributeString("xml", "space", XmlNs, "preserve");
        writer.WriteString(text);
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteEndElement();
    }
}
