using System.Globalization;
using System.Text.RegularExpressions;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using PdfSharpCore.Fonts;

namespace email_processor_function.Services.PdfForm;

public static class PdfFormFiller
{
    private static readonly XColor TextColor = XColor.FromArgb(5, 52, 115);
    private const string FontName = EmbeddedFontResolver.FamilyName;
    private const double BaseFontSize = 10;
    private const double DateFontSize = 14;

    static PdfFormFiller()
    {
        if (GlobalFontSettings.FontResolver is not EmbeddedFontResolver)
        {
            GlobalFontSettings.FontResolver = new EmbeddedFontResolver();
        }
    }

    public static byte[] Fill(byte[] sourcePdf, IReadOnlyList<FillAction> actions)
    {
        using var input = new MemoryStream(sourcePdf);
        using var document = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
        var graphics = new Dictionary<int, XGraphics>();

        try
        {
            foreach (var action in actions)
            {
                if (action.Status != "filled" || action.Page is null || action.Boxes.Count == 0)
                {
                    continue;
                }

                if (action.PdfLabel.StartsWith("[field] ", StringComparison.Ordinal))
                {
                    continue;
                }

                var pageIndex = action.Page.Value - 1;
                if (pageIndex < 0 || pageIndex >= document.PageCount)
                {
                    continue;
                }

                if (!graphics.TryGetValue(pageIndex, out var gfx))
                {
                    gfx = XGraphics.FromPdfPage(document.Pages[pageIndex], XGraphicsPdfPageOptions.Append);
                    graphics[pageIndex] = gfx;
                }

                if (action.Kind == "checkbox")
                {
                    DrawTick(gfx, action.Boxes[0]);
                }
                else if (action.Kind == "date")
                {
                    action.WrittenValue = WriteDate(gfx, action.Boxes, action.WrittenValue);
                }
                else
                {
                    var text = Regex.Replace(action.WrittenValue, @"[ \t]+", " ").Trim();
                    WriteText(gfx, action.Boxes[0], text);
                    action.WrittenValue = text;
                }
            }
        }
        finally
        {
            foreach (var gfx in graphics.Values)
            {
                gfx.Dispose();
            }
        }

        using var output = new MemoryStream();
        document.Save(output, false);
        return output.ToArray();
    }

    private static XFont Font(double size) => new(FontName, size, XFontStyle.Regular);

    private static XBrush Brush() => new XSolidBrush(TextColor);

    private static void WriteText(XGraphics gfx, PdfRect box, string text)
    {
        var target = new XRect(box.X0 + 6, box.Y0 + 4, box.Width - 12, box.Height - 8);
        var multiline = box.Height > 45 || text.Contains('\n') || text.Length > 70;
        var fontSize = BaseFontSize;

        if (!multiline)
        {
            while (fontSize > 7)
            {
                if (gfx.MeasureString(text, Font(fontSize)).Width <= target.Width)
                {
                    break;
                }

                fontSize -= 0.5;
            }

            gfx.DrawString(
                text,
                Font(fontSize),
                Brush(),
                target,
                new XStringFormat { Alignment = XStringAlignment.Near, LineAlignment = XLineAlignment.Center });
            return;
        }

        while (fontSize >= 7)
        {
            var lines = Wrap(gfx, text, Font(fontSize), target.Width);
            var lineHeight = fontSize * 1.2;
            if (lines.Count * lineHeight <= target.Height)
            {
                DrawLines(gfx, lines, Font(fontSize), target, lineHeight);
                return;
            }

            fontSize -= 0.5;
        }

        var fallback = Font(7);
        DrawLines(gfx, Wrap(gfx, text, fallback, target.Width), fallback, target, 7 * 1.2);
    }

    private static List<string> Wrap(XGraphics gfx, string text, XFont font, double width)
    {
        var lines = new List<string>();
        foreach (var paragraph in text.Replace("\r\n", "\n").Split('\n'))
        {
            var current = "";
            foreach (var word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = current.Length == 0 ? word : current + " " + word;
                if (gfx.MeasureString(candidate, font).Width <= width || current.Length == 0)
                {
                    current = candidate;
                }
                else
                {
                    lines.Add(current);
                    current = word;
                }
            }

            lines.Add(current);
        }

        return lines;
    }

    private static void DrawLines(
        XGraphics gfx,
        List<string> lines,
        XFont font,
        XRect target,
        double lineHeight)
    {
        var y = target.Y;
        foreach (var line in lines)
        {
            if (y + lineHeight > target.Y + target.Height + 1)
            {
                break;
            }

            gfx.DrawString(
                line,
                font,
                Brush(),
                new XRect(target.X, y, target.Width, lineHeight),
                new XStringFormat { Alignment = XStringAlignment.Near, LineAlignment = XLineAlignment.Near });
            y += lineHeight;
        }
    }

    private static DateTime? ParseDate(string value)
    {
        value = value.Trim();
        string[] formats =
        {
            "dd/MM/yyyy", "dd/MM/yy", "yyyy-MM-dd", "dd-MM-yyyy", "dd MMM yyyy", "dd MMMM yyyy"
        };
        if (DateTime.TryParseExact(
                value,
                formats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            return parsed;
        }

        if (DateTime.TryParse(value, CultureInfo.GetCultureInfo("en-GB"), DateTimeStyles.None, out parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string WriteDate(XGraphics gfx, List<PdfRect> boxes, string value)
    {
        var parsed = ParseDate(value);
        if (parsed is null || boxes.Count < 3)
        {
            WriteText(gfx, boxes[0], value);
            return value;
        }

        var parts = new[]
        {
            parsed.Value.ToString("dd", CultureInfo.InvariantCulture),
            parsed.Value.ToString("MM", CultureInfo.InvariantCulture),
            parsed.Value.ToString("yy", CultureInfo.InvariantCulture)
        };
        var ordered = boxes.OrderBy(box => box.X0).Take(3).ToList();
        for (var i = 0; i < 3; i++)
        {
            var box = ordered[i];
            var target = new XRect(box.X0 + 2, box.Y0 + 2, box.Width - 4, box.Height - 4);
            gfx.DrawRectangle(XBrushes.White, target);
            gfx.DrawString(
                parts[i],
                Font(DateFontSize),
                Brush(),
                target,
                XStringFormats.Center);
        }

        return string.Join("/", parts);
    }

    private static void DrawTick(XGraphics gfx, PdfRect box)
    {
        var pen = new XPen(TextColor, 1.8)
        {
            LineCap = XLineCap.Round,
            LineJoin = XLineJoin.Round
        };
        var start = new XPoint(box.X0 + box.Width * 0.22, box.Y0 + box.Height * 0.52);
        var middle = new XPoint(box.X0 + box.Width * 0.42, box.Y0 + box.Height * 0.74);
        var end = new XPoint(box.X0 + box.Width * 0.80, box.Y0 + box.Height * 0.26);
        gfx.DrawLine(pen, start, middle);
        gfx.DrawLine(pen, middle, end);
    }

    public static PdfFormCompletionResult Complete(byte[] pdfBytes, byte[] excelBytes)
    {
        var excel = ExcelAnswerReader.Read(excelBytes);
        var pdf = PdfFormInspector.Inspect(pdfBytes);
        var (actions, unanswered) = PdfFormMapper.Map(excel, pdf);
        var output = Fill(pdfBytes, actions);
        return new PdfFormCompletionResult
        {
            PdfBytes = output,
            FormType = pdf.FormType,
            ExcelLayout = excel.Layout,
            Actions = actions,
            PdfUnanswered = unanswered
        };
    }
}
