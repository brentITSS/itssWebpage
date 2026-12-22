using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace email_processor_function.Services.PdfForm;

public static class PdfFormInspector
{
    private static readonly Regex SectionPattern = new(
        @"^section\s+(\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FooterPattern = new(
        @"^(page\s+\d+\s+of\s+\d+|es-vat declaration)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> DatePlaceholders = new() { "DD", "MM", "YY" };

    public static PdfFormDocument Inspect(byte[] content)
    {
        using var stream = new MemoryStream(content);
        using var document = PdfDocument.Open(stream);

        var hasForm = document.TryGetForm(out var form) && form.Fields.Count > 0;
        var pdf = new PdfFormDocument
        {
            PageCount = document.NumberOfPages,
            FormType = hasForm ? "fillable" : "flat"
        };

        var headings = new List<(int Page, double Y, string Number, string Title)>();
        var pageLines = new Dictionary<int, List<TextLine>>();
        var pageInputs = new Dictionary<int, List<PdfRect>>();
        var pageChecks = new Dictionary<int, List<PdfRect>>();
        var pageDates = new Dictionary<int, List<PdfRect>>();

        for (var pageNumber = 1; pageNumber <= document.NumberOfPages; pageNumber++)
        {
            var page = document.GetPage(pageNumber);
            var lines = ExtractLines(page, pageNumber);
            pageLines[pageNumber] = lines;
            var (inputs, checks, dates) = ExtractBoxes(page);
            pageInputs[pageNumber] = inputs;
            pageChecks[pageNumber] = checks;
            pageDates[pageNumber] = dates;

            for (var index = 0; index < lines.Count; index++)
            {
                var line = lines[index];
                var match = SectionPattern.Match(line.Text.Trim());
                if (!match.Success)
                {
                    continue;
                }

                var title = "";
                foreach (var follower in lines.Skip(index + 1).Take(3))
                {
                    if (follower.Rect.Y0 - line.Rect.Y1 < 20 && !SectionPattern.IsMatch(follower.Text))
                    {
                        title = follower.Text.Trim();
                        break;
                    }
                }

                var number = match.Groups[1].Value;
                headings.Add((pageNumber, line.Rect.Y0, number, title));
                pdf.Sections[number] = title;
            }
        }

        headings.Sort((left, right) =>
        {
            var pageCompare = left.Page.CompareTo(right.Page);
            return pageCompare != 0 ? pageCompare : left.Y.CompareTo(right.Y);
        });

        (string Section, string Title) SectionFor(int pageNumber, double y)
        {
            var current = ("", "");
            foreach (var heading in headings)
            {
                if (heading.Page < pageNumber ||
                    (heading.Page == pageNumber && heading.Y <= y + 1))
                {
                    current = (heading.Number, heading.Title);
                }
                else
                {
                    break;
                }
            }

            return current;
        }

        for (var pageNumber = 1; pageNumber <= document.NumberOfPages; pageNumber++)
        {
            var lines = pageLines[pageNumber]
                .Where(line => !IsHeadingNoise(line) &&
                               !SectionPattern.IsMatch(line.Text.Trim()) &&
                               line.Rect.Y0 > 60)
                .ToList();

            var filtered = new List<TextLine>();
            foreach (var line in lines)
            {
                var isTitle = headings.Any(heading =>
                    heading.Page == pageNumber &&
                    heading.Title.Length > 0 &&
                    line.Text.Trim() == heading.Title &&
                    line.Rect.Y0 - heading.Y >= 0 &&
                    line.Rect.Y0 - heading.Y < 30);
                if (!isTitle && line.Rect.Y0 < 810)
                {
                    filtered.Add(line);
                }
            }

            lines = MergeLabelLines(filtered);
            var inputs = pageInputs[pageNumber];
            var checks = pageChecks[pageNumber];
            var dates = pageDates[pageNumber];

            var checkboxLabels = new HashSet<TextLine>();
            foreach (var box in checks)
            {
                var candidates = lines
                    .Where(line => line.Rect.X0 >= box.X1 - 2 &&
                                   Math.Abs(line.Rect.Cy - box.Cy) <= 12 &&
                                   line.Rect.X0 - box.X1 < 30)
                    .ToList();
                if (candidates.Count == 0)
                {
                    continue;
                }

                var label = candidates.MinBy(line => Math.Abs(line.Rect.Cy - box.Cy))!;
                checkboxLabels.Add(label);
                var (section, title) = SectionFor(pageNumber, box.Y0);
                pdf.Targets.Add(new PdfTarget
                {
                    Section = section,
                    SectionTitle = title,
                    Label = label.Text,
                    Kind = "checkbox",
                    Page = pageNumber,
                    Boxes = new List<PdfRect> { box },
                    OptionLabel = label.Text
                });
            }

            var dateGroups = new List<List<PdfRect>>();
            foreach (var box in dates)
            {
                if (dateGroups.Count > 0 &&
                    Math.Abs(dateGroups[^1][0].Y0 - box.Y0) < 3 &&
                    box.X0 - dateGroups[^1][^1].X1 < 5)
                {
                    dateGroups[^1].Add(box);
                }
                else
                {
                    dateGroups.Add(new List<PdfRect> { box });
                }
            }

            var usedDateLabels = new HashSet<TextLine>();
            foreach (var group in dateGroups)
            {
                var top = group.Min(box => box.Y0);
                var left = group.Min(box => box.X0);
                var right = group.Max(box => box.X1);
                var candidates = lines
                    .Where(line => !checkboxLabels.Contains(line) &&
                                   line.Rect.Y1 <= top + 2 &&
                                   top - line.Rect.Y1 < 30 &&
                                   line.Rect.X1 >= left - 10 &&
                                   line.Rect.X0 <= right &&
                                   !usedDateLabels.Contains(line))
                    .ToList();
                if (candidates.Count == 0)
                {
                    continue;
                }

                var label = candidates
                    .OrderBy(line => Math.Abs(line.Rect.X0 - left))
                    .ThenByDescending(line => line.Rect.Y1)
                    .First();
                usedDateLabels.Add(label);
                var (section, title) = SectionFor(pageNumber, top);
                pdf.Targets.Add(new PdfTarget
                {
                    Section = section,
                    SectionTitle = title,
                    Label = label.Text,
                    Kind = "date",
                    Page = pageNumber,
                    Boxes = group
                });
            }

            var groupedInputs = new Dictionary<TextLine, List<PdfRect>>();
            foreach (var box in inputs)
            {
                var candidates = lines
                    .Where(line => !checkboxLabels.Contains(line) &&
                                   !usedDateLabels.Contains(line) &&
                                   line.Rect.Y1 <= box.Y0 + 2 &&
                                   line.Rect.X0 < box.X1 &&
                                   line.Rect.X1 > box.X0)
                    .ToList();
                if (candidates.Count == 0)
                {
                    continue;
                }

                var label = candidates
                    .OrderByDescending(line => line.Rect.Y1)
                    .ThenBy(line => Math.Abs(line.Rect.X0 - box.X0))
                    .First();
                var intervening = inputs.Any(other =>
                    other != box && label.Rect.Y1 <= other.Y0 && other.Y1 <= box.Y0);
                if (intervening && box.Y0 - label.Rect.Y1 > 140)
                {
                    continue;
                }

                if (!groupedInputs.TryGetValue(label, out var boxes))
                {
                    boxes = new List<PdfRect>();
                    groupedInputs[label] = boxes;
                }

                boxes.Add(box);
            }

            foreach (var (label, boxes) in groupedInputs)
            {
                boxes.Sort((left, right) =>
                {
                    var yCompare = left.Y0.CompareTo(right.Y0);
                    return yCompare != 0 ? yCompare : left.X0.CompareTo(right.X0);
                });
                var (section, title) = SectionFor(pageNumber, boxes[0].Y0);
                pdf.Targets.Add(new PdfTarget
                {
                    Section = section,
                    SectionTitle = title,
                    Label = label.Text,
                    Kind = "text",
                    Page = pageNumber,
                    Boxes = boxes
                });
            }
        }

        pdf.Targets.Sort((left, right) =>
        {
            var pageCompare = left.Page.CompareTo(right.Page);
            if (pageCompare != 0)
            {
                return pageCompare;
            }

            var leftY = left.Boxes.Count > 0 ? left.Boxes[0].Y0 : 0;
            var rightY = right.Boxes.Count > 0 ? right.Boxes[0].Y0 : 0;
            return leftY.CompareTo(rightY);
        });
        return pdf;
    }

    private static PdfRect ToTopLeft(double left, double bottom, double right, double top, double pageHeight)
    {
        return new PdfRect(left, pageHeight - top, right, pageHeight - bottom);
    }

    private static List<TextLine> ExtractLines(Page page, int pageNumber)
    {
        var words = page.GetWords()
            .Where(word => !string.IsNullOrWhiteSpace(word.Text))
            .Select(word =>
            {
                var box = word.BoundingBox;
                var letter = word.Letters.FirstOrDefault();
                return new
                {
                    Text = word.Text,
                    Rect = ToTopLeft(box.Left, box.Bottom, box.Right, box.Top, page.Height),
                    Font = letter?.FontName ?? "",
                    Size = box.Height
                };
            })
            .OrderBy(word => word.Rect.Y1)
            .ThenBy(word => word.Rect.X0)
            .ToList();

        var lines = new List<List<(string Text, PdfRect Rect, string Font, double Size)>>();
        foreach (var word in words)
        {
            var item = (word.Text, word.Rect, word.Font, word.Size);
            List<(string Text, PdfRect Rect, string Font, double Size)>? target = null;
            foreach (var line in lines)
            {
                var baseline = line.Average(part => part.Rect.Y1);
                if (Math.Abs(baseline - word.Rect.Y1) > 2.5)
                {
                    continue;
                }

                var nearestGap = line.Min(part =>
                {
                    if (word.Rect.X0 >= part.Rect.X1)
                    {
                        return word.Rect.X0 - part.Rect.X1;
                    }

                    if (word.Rect.X1 <= part.Rect.X0)
                    {
                        return part.Rect.X0 - word.Rect.X1;
                    }

                    return 0;
                });
                if (nearestGap < 25)
                {
                    target = line;
                    break;
                }
            }

            if (target is null)
            {
                lines.Add(new List<(string, PdfRect, string, double)> { item });
            }
            else
            {
                target.Add(item);
            }
        }

        var result = new List<TextLine>();
        foreach (var line in lines)
        {
            var ordered = line.OrderBy(part => part.Rect.X0).ToList();
            var font = ordered[0].Font;
            result.Add(new TextLine
            {
                Page = pageNumber,
                Text = string.Join(" ", ordered.Select(part => part.Text)).Trim(),
                Rect = new PdfRect(
                    ordered.Min(part => part.Rect.X0),
                    ordered.Min(part => part.Rect.Y0),
                    ordered.Max(part => part.Rect.X1),
                    ordered.Max(part => part.Rect.Y1)),
                Size = ordered.Max(part => part.Size),
                Font = font,
                Bold = font.Contains("700") || font.Contains("900") ||
                       font.Contains("Bold", StringComparison.OrdinalIgnoreCase)
            });
        }

        return result
            .OrderBy(line => line.Rect.Y0)
            .ThenBy(line => line.Rect.X0)
            .ToList();
    }

    private static (List<PdfRect> Inputs, List<PdfRect> Checks, List<PdfRect> Dates) ExtractBoxes(Page page)
    {
        var inputs = new List<PdfRect>();
        var checks = new List<PdfRect>();
        var dates = new List<PdfRect>();

        foreach (var path in page.ExperimentalAccess.Paths)
        {
            if (!path.IsStroked || path.IsFilled)
            {
                continue;
            }

            var bounds = path.GetBoundingRectangle();
            if (bounds is null)
            {
                continue;
            }

            var rect = ToTopLeft(
                bounds.Value.Left,
                bounds.Value.Bottom,
                bounds.Value.Right,
                bounds.Value.Top,
                page.Height);

            if (rect.Width is >= 10 and <= 24 && rect.Height is >= 10 and <= 24 && rect.X0 < 100)
            {
                checks.Add(rect);
            }
            else if (rect.Width is >= 50 and <= 85 && rect.Height is >= 24 and <= 42)
            {
                dates.Add(rect);
            }
            else if (rect.Width >= 120 && rect.Height >= 24)
            {
                inputs.Add(rect);
            }
        }

        inputs = inputs.OrderBy(rect => rect.Y0).ThenBy(rect => rect.X0).ToList();
        checks = checks.OrderBy(rect => rect.Y0).ThenBy(rect => rect.X0).ToList();
        dates = dates.OrderBy(rect => rect.Y0).ThenBy(rect => rect.X0).ToList();
        return (inputs, checks, dates);
    }

    private static bool IsHeadingNoise(TextLine line)
    {
        var text = line.Text.Trim();
        return FooterPattern.IsMatch(text) ||
               text == "VAT Qualifying Use Certificate" ||
               DatePlaceholders.Contains(text) ||
               text.StartsWith('•');
    }

    private static List<TextLine> MergeLabelLines(List<TextLine> lines)
    {
        var merged = new List<TextLine>();
        var index = 0;
        while (index < lines.Count)
        {
            var current = lines[index];
            var text = current.Text;
            var rect = current.Rect;
            while (index + 1 < lines.Count)
            {
                var next = lines[index + 1];
                var gap = next.Rect.Y0 - rect.Y1;
                var sameColumn = Math.Abs(next.Rect.X0 - current.Rect.X0) < 8;
                var subtitle = current.Bold && !next.Bold && gap <= 7.5;
                var wrapped = gap <= 4.5 &&
                              current.Rect.Width > 250 &&
                              next.Bold == current.Bold &&
                              !next.Text.StartsWith('•');
                var continuation = next.Text.StartsWith('(') ||
                                   (next.Text.Length > 0 && char.IsLower(next.Text[0])) ||
                                   (text.EndsWith("the") || text.EndsWith("of") ||
                                    text.EndsWith("and") || text.EndsWith(",")) && !next.Bold ||
                                   subtitle ||
                                   wrapped;
                if (gap <= 7.5 && sameColumn && continuation && next.Page == current.Page)
                {
                    text = $"{text} {next.Text}".Trim();
                    rect = new PdfRect(
                        rect.X0,
                        rect.Y0,
                        Math.Max(rect.X1, next.Rect.X1),
                        next.Rect.Y1);
                    index++;
                    continue;
                }

                break;
            }

            merged.Add(new TextLine
            {
                Page = current.Page,
                Text = text,
                Rect = rect,
                Size = current.Size,
                Font = current.Font,
                Bold = current.Bold
            });
            index++;
        }

        return merged;
    }
}
