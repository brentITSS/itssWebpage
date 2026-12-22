using System.Globalization;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace email_processor_function.Services.PdfForm;

public static class ExcelAnswerReader
{
    private static readonly HashSet<uint> BuiltInDateFormats = new()
    {
        14, 15, 16, 17, 18, 19, 20, 21, 22, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36,
        45, 46, 47, 50, 51, 52, 53, 54, 55, 56, 57, 58
    };

    private sealed class CellValue
    {
        public string Text { get; init; } = "";
        public object? Value { get; init; }
        public string Reference { get; init; } = "";
        public bool IsText { get; init; }
    }

    public static ExcelAnswerDocument Read(byte[] content)
    {
        using var stream = new MemoryStream(content);
        using var document = SpreadsheetDocument.Open(stream, false);
        var workbookPart = document.WorkbookPart
            ?? throw new InvalidOperationException("The Excel workbook has no workbook content.");

        var sharedStrings = workbookPart.SharedStringTablePart?.SharedStringTable?
            .Elements<SharedStringItem>()
            .Select(item => item.InnerText)
            .ToList() ?? new List<string>();

        var styles = workbookPart.WorkbookStylesPart?.Stylesheet;
        var candidates = new List<ExcelAnswerDocument>();
        var sheetNames = new List<string>();

        foreach (var sheet in workbookPart.Workbook.Sheets?.Elements<Sheet>() ?? Enumerable.Empty<Sheet>())
        {
            var name = sheet.Name?.Value ?? "Sheet";
            sheetNames.Add(name);
            if (sheet.State is not null && sheet.State.Value != SheetStateValues.Visible)
            {
                continue;
            }

            if (sheet.Id?.Value is null ||
                workbookPart.GetPartById(sheet.Id.Value) is not WorksheetPart worksheetPart)
            {
                continue;
            }

            var rows = ReadRows(worksheetPart, sharedStrings, styles);
            var sectionDoc = ReadSectionLayout(rows, name);
            if (sectionDoc is not null)
            {
                candidates.Add(sectionDoc);
                continue;
            }

            var tableDoc = ReadTableLayout(rows, name);
            if (tableDoc is not null)
            {
                candidates.Add(tableDoc);
            }
        }

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException(
                "Could not find question numbers and answers in the workbook. " +
                $"Sheets inspected: {string.Join(", ", sheetNames)}.");
        }

        return candidates.OrderByDescending(doc => doc.Answers.Count).First();
    }

    private static SortedDictionary<int, Dictionary<int, CellValue>> ReadRows(
        WorksheetPart worksheetPart,
        List<string> sharedStrings,
        Stylesheet? styles)
    {
        var rows = new SortedDictionary<int, Dictionary<int, CellValue>>();
        var sheetData = worksheetPart.Worksheet.GetFirstChild<SheetData>();
        if (sheetData is null)
        {
            return rows;
        }

        foreach (var row in sheetData.Elements<Row>())
        {
            var rowIndex = (int)(row.RowIndex?.Value ?? 0);
            if (rowIndex == 0)
            {
                continue;
            }

            var cells = new Dictionary<int, CellValue>();
            foreach (var cell in row.Elements<Cell>())
            {
                var reference = cell.CellReference?.Value ?? "";
                var column = ColumnIndex(reference);
                if (column == 0)
                {
                    continue;
                }

                cells[column] = ReadCell(cell, reference, sharedStrings, styles);
            }

            rows[rowIndex] = cells;
        }

        return rows;
    }

    private static CellValue ReadCell(
        Cell cell,
        string reference,
        List<string> sharedStrings,
        Stylesheet? styles)
    {
        var raw = cell.CellValue?.Text ?? cell.InnerText ?? "";
        var dataType = cell.DataType?.Value;

        if (dataType == CellValues.SharedString &&
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sharedIndex) &&
            sharedIndex >= 0 &&
            sharedIndex < sharedStrings.Count)
        {
            var text = sharedStrings[sharedIndex];
            return new CellValue { Text = text, Value = text, Reference = reference, IsText = true };
        }

        if (dataType == CellValues.InlineString)
        {
            var text = cell.InlineString?.InnerText ?? "";
            return new CellValue { Text = text, Value = text, Reference = reference, IsText = true };
        }

        if (dataType == CellValues.String || dataType == CellValues.Error)
        {
            return new CellValue { Text = raw, Value = raw, Reference = reference, IsText = true };
        }

        if (dataType == CellValues.Boolean)
        {
            var flag = raw == "1";
            return new CellValue
            {
                Text = flag ? "Yes" : "No",
                Value = flag,
                Reference = reference
            };
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return new CellValue { Reference = reference };
        }

        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            if (IsDateCell(cell, styles))
            {
                try
                {
                    var date = DateTime.FromOADate(number);
                    return new CellValue
                    {
                        Text = date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
                        Value = date,
                        Reference = reference
                    };
                }
                catch (ArgumentException)
                {
                    // Fall through and keep the numeric value.
                }
            }

            var text = Math.Abs(number - Math.Round(number)) < 1e-9
                ? Math.Round(number).ToString(CultureInfo.InvariantCulture)
                : number.ToString(CultureInfo.InvariantCulture);
            return new CellValue { Text = text, Value = number, Reference = reference };
        }

        return new CellValue { Text = raw, Value = raw, Reference = reference, IsText = true };
    }

    private static bool IsDateCell(Cell cell, Stylesheet? styles)
    {
        if (styles is null || cell.StyleIndex is null)
        {
            return false;
        }

        var formats = styles.CellFormats?.Elements<CellFormat>().ToList();
        var index = (int)cell.StyleIndex.Value;
        if (formats is null || index < 0 || index >= formats.Count)
        {
            return false;
        }

        var formatId = formats[index].NumberFormatId?.Value ?? 0;
        if (BuiltInDateFormats.Contains(formatId))
        {
            return true;
        }

        var custom = styles.NumberingFormats?
            .Elements<NumberingFormat>()
            .FirstOrDefault(format => format.NumberFormatId?.Value == formatId)?
            .FormatCode?.Value;
        if (string.IsNullOrWhiteSpace(custom))
        {
            return false;
        }

        var cleaned = System.Text.RegularExpressions.Regex.Replace(custom, "\"[^\"]*\"", "");
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\[[^\]]*\]", "");
        return cleaned.Contains('d', StringComparison.OrdinalIgnoreCase) ||
               cleaned.Contains('y', StringComparison.OrdinalIgnoreCase) ||
               (cleaned.Contains('m', StringComparison.OrdinalIgnoreCase) &&
                !cleaned.Contains('#'));
    }

    private static int ColumnIndex(string reference)
    {
        var index = 0;
        foreach (var ch in reference)
        {
            if (!char.IsLetter(ch))
            {
                break;
            }

            index = index * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
        }

        return index;
    }

    private static string ColumnName(int column)
    {
        var name = "";
        while (column > 0)
        {
            var remainder = (column - 1) % 26;
            name = (char)('A' + remainder) + name;
            column = (column - 1) / 26;
        }

        return name;
    }

    private static CellValue CellAt(
        SortedDictionary<int, Dictionary<int, CellValue>> rows,
        int row,
        int column)
    {
        if (rows.TryGetValue(row, out var cells) && cells.TryGetValue(column, out var cell))
        {
            return cell;
        }

        return new CellValue { Reference = $"{ColumnName(column)}{row}" };
    }

    private static bool IsSectionNumber(object? value)
    {
        switch (value)
        {
            case null:
            case bool:
                return false;
            case double number:
                return number >= 0 && Math.Abs(number - Math.Round(number)) < 1e-9;
            case string text:
                var trimmed = text.Trim();
                if (trimmed.StartsWith("section ", StringComparison.OrdinalIgnoreCase))
                {
                    trimmed = trimmed[8..].Trim();
                }

                return trimmed.Length > 0 && trimmed.All(char.IsDigit);
            default:
                return false;
        }
    }

    private static string SectionNumber(object? value)
    {
        if (value is double number && Math.Abs(number - Math.Round(number)) < 1e-9)
        {
            return Math.Round(number).ToString(CultureInfo.InvariantCulture);
        }

        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? "";
        if (text.StartsWith("section ", StringComparison.OrdinalIgnoreCase))
        {
            text = text[8..].Trim();
        }

        return text;
    }

    private static ExcelAnswerDocument? ReadSectionLayout(
        SortedDictionary<int, Dictionary<int, CellValue>> rows,
        string sheet)
    {
        var sections = new List<ExcelSection>();
        var answers = new List<ExcelAnswer>();
        ExcelSection? current = null;

        if (rows.Count == 0)
        {
            return null;
        }

        var maxRow = rows.Keys.Max();
        for (var row = 1; row <= maxRow; row++)
        {
            var left = CellAt(rows, row, 1);
            var right = CellAt(rows, row, 2);

            if (IsSectionNumber(left.Value) && right.IsText && !string.IsNullOrWhiteSpace(right.Text))
            {
                current = new ExcelSection
                {
                    Number = SectionNumber(left.Value),
                    Title = right.Text.Trim(),
                    Row = row,
                    Sheet = sheet
                };
                sections.Add(current);
                continue;
            }

            if (current is null)
            {
                continue;
            }

            var label = left.Text.Trim();
            if (label.Length == 0)
            {
                continue;
            }

            answers.Add(new ExcelAnswer
            {
                Section = current.Number,
                SectionTitle = current.Title,
                Label = label,
                DisplayValue = right.Text.Trim(),
                Row = row,
                Sheet = sheet,
                Cell = right.Reference
            });
        }

        if (sections.Count == 0 || answers.Count == 0)
        {
            return null;
        }

        var header = CellAt(rows, 1, 1).Text.Trim();
        var layout = "section number in column A, question label in column A, answer in column B";
        if (header.Length > 0)
        {
            layout += $" (column A header: {header})";
        }

        return new ExcelAnswerDocument
        {
            Sheet = sheet,
            Layout = layout,
            Sections = sections,
            Answers = answers
        };
    }

    private static ExcelAnswerDocument? ReadTableLayout(
        SortedDictionary<int, Dictionary<int, CellValue>> rows,
        string sheet)
    {
        var questionHints = new HashSet<string>
        {
            "question", "question number", "question no", "question_no", "q no", "qno",
            "ref", "reference", "section"
        };
        var answerHints = new HashSet<string> { "answer", "response", "value", "details" };
        var labelHints = new HashSet<string> { "question text", "label", "field", "description", "item" };

        int? headerRow = null;
        var questionCol = 0;
        var answerCol = 0;
        int? labelCol = null;
        var maxRow = rows.Count == 0 ? 0 : rows.Keys.Max();

        for (var row = 1; row <= Math.Min(maxRow, 20); row++)
        {
            if (!rows.TryGetValue(row, out var cells))
            {
                continue;
            }

            int? q = null;
            int? a = null;
            int? label = null;
            foreach (var (column, cell) in cells.OrderBy(item => item.Key))
            {
                var text = cell.Text.Trim().ToLowerInvariant();
                if (questionHints.Contains(text) && q is null)
                {
                    q = column;
                }
                else if (answerHints.Contains(text) && a is null)
                {
                    a = column;
                }
                else if (labelHints.Contains(text) && label is null)
                {
                    label = column;
                }
            }

            if (q is not null && a is not null)
            {
                headerRow = row;
                questionCol = q.Value;
                answerCol = a.Value;
                labelCol = label;
                break;
            }
        }

        if (headerRow is null)
        {
            return null;
        }

        var answers = new List<ExcelAnswer>();
        var sections = new Dictionary<string, ExcelSection>();
        for (var row = headerRow.Value + 1; row <= maxRow; row++)
        {
            var question = CellAt(rows, row, questionCol);
            if (string.IsNullOrWhiteSpace(question.Text))
            {
                continue;
            }

            var answerCell = CellAt(rows, row, answerCol);
            var number = IsSectionNumber(question.Value)
                ? SectionNumber(question.Value)
                : question.Text.Trim();
            var label = labelCol is null
                ? question.Text.Trim()
                : CellAt(rows, row, labelCol.Value).Text.Trim();
            if (!sections.ContainsKey(number))
            {
                sections[number] = new ExcelSection
                {
                    Number = number,
                    Title = label,
                    Row = row,
                    Sheet = sheet
                };
            }

            answers.Add(new ExcelAnswer
            {
                Section = number,
                SectionTitle = sections[number].Title,
                Label = label,
                DisplayValue = answerCell.Text.Trim(),
                Row = row,
                Sheet = sheet,
                Cell = answerCell.Reference
            });
        }

        if (answers.Count == 0)
        {
            return null;
        }

        return new ExcelAnswerDocument
        {
            Sheet = sheet,
            Layout = "table with question-number column and answer column",
            Sections = sections.Values.ToList(),
            Answers = answers
        };
    }
}
