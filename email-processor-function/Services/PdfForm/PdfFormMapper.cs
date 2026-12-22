using System.Globalization;
using System.Text.RegularExpressions;

namespace email_processor_function.Services.PdfForm;

public static class PdfFormMapper
{
    private static readonly HashSet<string> NotApplicable = new(StringComparer.OrdinalIgnoreCase)
    {
        "n/a", "na", "n.a.", "not applicable", "none", "-", "nil"
    };

    private static readonly HashSet<string> Affirmative = new()
    {
        "yes", "y", "true", "x", "tick", "ticked", "checked", "check"
    };

    private static readonly HashSet<string> Negative = new()
    {
        "no", "n", "false", "unticked", "unchecked"
    };

    private static readonly (string Source, string Target)[] Aliases =
    {
        ("customer address", "billing correspondence address"),
        ("billing address", "billing correspondence address"),
        ("correspondence address", "billing correspondence address"),
        ("position held", "position held"),
        ("posistion held", "position held")
    };

    private const double MatchThreshold = 0.55;

    public static (List<FillAction> Actions, List<string> Unanswered) Map(
        ExcelAnswerDocument excel,
        PdfFormDocument pdf)
    {
        var actions = new List<FillAction>();
        var used = new HashSet<int>();

        foreach (var answer in excel.Answers)
        {
            var sectionTargets = pdf.Targets
                .Select((target, index) => (Index: index, Target: target))
                .Where(item => item.Target.Section == answer.Section &&
                               !item.Target.Label.StartsWith("[field] ", StringComparison.Ordinal))
                .ToList();

            if (sectionTargets.Count == 0 && !pdf.Sections.ContainsKey(answer.Section))
            {
                sectionTargets = pdf.Targets
                    .Select((target, index) => (Index: index, Target: target))
                    .Where(item => !item.Target.Label.StartsWith("[field] ", StringComparison.Ordinal))
                    .ToList();
            }

            var value = answer.DisplayValue.Trim();

            if (IsCombinedAccountAgreement(answer.Label))
            {
                actions.AddRange(MapAccountAgreement(answer, sectionTargets, used));
                continue;
            }

            var checkboxes = sectionTargets
                .Where(item => item.Target.Kind == "checkbox")
                .ToList();

            if (IsTickQuestion(answer.Label) ||
                (checkboxes.Count > 0 &&
                 checkboxes.Any(item => Similarity(value, item.Target.OptionLabel) >= 0.8)))
            {
                actions.Add(MapCheckboxChoice(answer, checkboxes, used, value));
                continue;
            }

            var directCheckbox = checkboxes
                .Where(item => !used.Contains(item.Index))
                .Select(item => (item.Index, item.Target, Score: Similarity(answer.Label, item.Target.OptionLabel)))
                .Where(item => item.Score >= 0.8)
                .OrderByDescending(item => item.Score)
                .ToList();

            if (directCheckbox.Count > 0)
            {
                var (index, target, _) = directCheckbox[0];
                used.Add(index);
                if (value.Length == 0)
                {
                    actions.Add(ActionFromTarget(
                        answer,
                        target,
                        "blank",
                        "",
                        "No answer was provided in Excel, so the checkbox was left unticked."));
                }
                else if (IsNotApplicable(value) || Negative.Contains(Normalize(value)))
                {
                    actions.Add(ActionFromTarget(
                        answer,
                        target,
                        "not_applicable",
                        "",
                        $"Excel answer is '{value}', so the checkbox was left unticked."));
                }
                else if (Affirmative.Contains(Normalize(value)) ||
                         Similarity(value, target.OptionLabel) >= 0.8)
                {
                    actions.Add(ActionFromTarget(answer, target, "filled", "ticked"));
                }
                else
                {
                    used.Remove(index);
                    actions.Add(new FillAction
                    {
                        Section = answer.Section,
                        ExcelLabel = answer.Label,
                        ExcelValue = value,
                        PdfLabel = target.Label,
                        Kind = "checkbox",
                        Status = "unmatched",
                        Page = target.Page,
                        Note = $"Could not interpret checkbox answer '{value}'.",
                        ExcelCell = $"{answer.Sheet}!{answer.Cell}"
                    });
                }

                continue;
            }

            var candidates = sectionTargets
                .Where(item => !used.Contains(item.Index) && item.Target.Kind != "checkbox")
                .Select(item => (item.Index, item.Target, Score: Similarity(answer.Label, item.Target.Label)))
                .Where(item => item.Score >= MatchThreshold)
                .OrderByDescending(item => item.Score)
                .ToList();

            if (candidates.Count == 0)
            {
                actions.Add(new FillAction
                {
                    Section = answer.Section,
                    ExcelLabel = answer.Label,
                    ExcelValue = value,
                    Status = value.Length > 0 ? "unmatched" : "blank",
                    Note = value.Length > 0
                        ? "No PDF question in this section matched the Excel label."
                        : "No answer was provided in Excel.",
                    ExcelCell = $"{answer.Sheet}!{answer.Cell}"
                });
                continue;
            }

            var chosen = candidates[0];
            used.Add(chosen.Index);
            if (value.Length == 0)
            {
                actions.Add(ActionFromTarget(
                    answer,
                    chosen.Target,
                    "blank",
                    "",
                    "No answer was provided in Excel, so this PDF field was left blank."));
                continue;
            }

            var note = $"Label match score {chosen.Score.ToString("0.00", CultureInfo.InvariantCulture)}.";
            if (IsNotApplicable(value))
            {
                note += $" Excel answer '{value}' was written as supplied.";
            }

            if (chosen.Target.Kind == "text" && chosen.Target.Boxes.Count > 1)
            {
                note += " The answer was placed in the first answer box for this question.";
            }

            actions.Add(ActionFromTarget(answer, chosen.Target, "filled", value, note));
        }

        var unanswered = new List<string>();
        for (var index = 0; index < pdf.Targets.Count; index++)
        {
            var target = pdf.Targets[index];
            if (used.Contains(index) || target.Label.StartsWith("[field] ", StringComparison.Ordinal))
            {
                continue;
            }

            unanswered.Add(
                $"Section {target.Section}, page {target.Page}: {target.Label} ({target.Kind})");
        }

        return (actions, unanswered);
    }

    public static string Normalize(string text)
    {
        text = text.ToLowerInvariant().Replace('’', '\'').Replace('‘', '\'');
        text = text.Replace("&", " and ");
        text = Regex.Replace(text, "[^a-z0-9%]+", " ");
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    private static HashSet<string> Tokens(string text)
    {
        var stop = new HashSet<string>
        {
            "the", "of", "a", "an", "and", "or", "if", "to", "you", "must", "please", "applicable"
        };
        return Normalize(text)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => !stop.Contains(token) && token.Length > 1)
            .ToHashSet();
    }

    public static double Similarity(string left, string right)
    {
        var a = Normalize(left);
        var b = Normalize(right);
        if (a.Length == 0 || b.Length == 0)
        {
            return 0;
        }

        if (a == b)
        {
            return 1;
        }

        foreach (var (source, target) in Aliases)
        {
            if (Normalize(source) == a && b.Contains(Normalize(target), StringComparison.Ordinal))
            {
                return 0.95;
            }

            if (Normalize(source) == b && a.Contains(Normalize(target), StringComparison.Ordinal))
            {
                return 0.95;
            }
        }

        var ratio = SequenceRatio(a, b);
        if (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal))
        {
            var shorter = Math.Min(a.Length, b.Length);
            var longer = Math.Max(a.Length, b.Length);
            ratio = Math.Max(ratio, 0.75 + 0.2 * ((double)shorter / longer));
        }

        var ta = Tokens(left);
        var tb = Tokens(right);
        if (ta.Count > 0 && tb.Count > 0)
        {
            var overlap = (double)ta.Intersect(tb).Count() / Math.Min(ta.Count, tb.Count);
            ratio = Math.Max(ratio, overlap * 0.92);
        }

        var wordRatio = SequenceRatio(
            string.Join(" ", ta.OrderBy(token => token, StringComparer.Ordinal)),
            string.Join(" ", tb.OrderBy(token => token, StringComparer.Ordinal)));
        return Math.Max(ratio, wordRatio);
    }

    private static double SequenceRatio(string a, string b)
    {
        if (a.Length == 0 && b.Length == 0)
        {
            return 1;
        }

        var matches = CountMatches(a, 0, a.Length, b, 0, b.Length);
        return 2.0 * matches / (a.Length + b.Length);
    }

    private static int CountMatches(string a, int aStart, int aEnd, string b, int bStart, int bEnd)
    {
        var bestA = aStart;
        var bestB = bStart;
        var bestSize = 0;
        for (var i = aStart; i < aEnd; i++)
        {
            for (var j = bStart; j < bEnd; j++)
            {
                var size = 0;
                while (i + size < aEnd && j + size < bEnd && a[i + size] == b[j + size])
                {
                    size++;
                }

                if (size > bestSize)
                {
                    bestA = i;
                    bestB = j;
                    bestSize = size;
                }
            }
        }

        if (bestSize == 0)
        {
            return 0;
        }

        return bestSize +
               CountMatches(a, aStart, bestA, b, bStart, bestB) +
               CountMatches(a, bestA + bestSize, aEnd, b, bestB + bestSize, bEnd);
    }

    private static bool IsNotApplicable(string value)
    {
        var compact = Normalize(value).Replace(" ", "");
        return NotApplicable.Any(item => Normalize(item).Replace(" ", "") == compact) ||
               NotApplicable.Contains(value.Trim());
    }

    private static bool IsTickQuestion(string label)
    {
        var text = Normalize(label);
        return text.Contains("tick box") || text.Contains("tickbox") || text.Contains("tick the");
    }

    private static bool IsCombinedAccountAgreement(string label)
    {
        var text = Normalize(label);
        return text.Contains("account") && text.Contains("agreement");
    }

    private static FillAction ActionFromTarget(
        ExcelAnswer answer,
        PdfTarget target,
        string status,
        string writtenValue,
        string note = "",
        string? pdfLabel = null)
    {
        return new FillAction
        {
            Section = answer.Section,
            ExcelLabel = answer.Label,
            ExcelValue = answer.DisplayValue,
            PdfLabel = pdfLabel ?? target.Label,
            Kind = target.Kind,
            Status = status,
            Page = target.Page,
            Boxes = target.Boxes.ToList(),
            WrittenValue = writtenValue,
            Note = note,
            ExcelCell = $"{answer.Sheet}!{answer.Cell}"
        };
    }

    private static List<FillAction> MapAccountAgreement(
        ExcelAnswer answer,
        List<(int Index, PdfTarget Target)> sectionTargets,
        HashSet<int> used)
    {
        var value = answer.DisplayValue.Trim();
        var account = sectionTargets
            .Where(item => item.Target.Kind == "text" &&
                           Normalize(item.Target.Label).StartsWith("account number", StringComparison.Ordinal))
            .Select(item => ((int Index, PdfTarget Target)?)item)
            .FirstOrDefault();
        var agreement = sectionTargets
            .Where(item => item.Target.Kind == "text" &&
                           Normalize(item.Target.Label).StartsWith("agreement number", StringComparison.Ordinal))
            .Select(item => ((int Index, PdfTarget Target)?)item)
            .FirstOrDefault();

        if (value.Length == 0)
        {
            return new List<FillAction>
            {
                new()
                {
                    Section = answer.Section,
                    ExcelLabel = answer.Label,
                    PdfLabel = "Account number / Agreement number",
                    Kind = "text",
                    Status = "blank",
                    Note = "No account or agreement number was provided in Excel.",
                    ExcelCell = $"{answer.Sheet}!{answer.Cell}"
                }
            };
        }

        var parts = Regex.Split(value, @"\s*(?:/|;|\||,)\s*")
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToList();
        var actions = new List<FillAction>();

        if (parts.Count >= 2 && account is not null && agreement is not null)
        {
            var targets = new[] { account.Value, agreement.Value };
            for (var i = 0; i < 2; i++)
            {
                used.Add(targets[i].Index);
                actions.Add(ActionFromTarget(
                    answer,
                    targets[i].Target,
                    "filled",
                    parts[i],
                    "Excel label 'Account/Agreement' contained two values, split between the two PDF fields."));
            }

            return actions;
        }

        var startsWithAgr = value.StartsWith("AGR", StringComparison.OrdinalIgnoreCase);
        var chosen = startsWithAgr ? agreement : account;
        var other = startsWithAgr ? account : agreement;
        if (chosen is null)
        {
            return new List<FillAction>
            {
                new()
                {
                    Section = answer.Section,
                    ExcelLabel = answer.Label,
                    ExcelValue = value,
                    Kind = "text",
                    Status = "unmatched",
                    Note = "The PDF has no account or agreement field for the combined Excel value.",
                    ExcelCell = $"{answer.Sheet}!{answer.Cell}"
                }
            };
        }

        used.Add(chosen.Value.Index);
        var note = startsWithAgr
            ? "Excel combines account and agreement in 'Account/Agreement'. " +
              "The value starts with AGR, so it was placed in the agreement number field."
            : "Excel combines account and agreement in 'Account/Agreement'. " +
              "The value does not start with AGR, so it was placed in the account number field.";
        actions.Add(ActionFromTarget(answer, chosen.Value.Target, "filled", value, note));

        if (other is not null)
        {
            used.Add(other.Value.Index);
            actions.Add(new FillAction
            {
                Section = answer.Section,
                ExcelLabel = answer.Label,
                ExcelValue = value,
                PdfLabel = other.Value.Target.Label,
                Kind = "text",
                Status = "blank",
                Page = other.Value.Target.Page,
                Note = "Left blank because Excel supplied one combined account/agreement value.",
                ExcelCell = $"{answer.Sheet}!{answer.Cell}"
            });
        }

        return actions;
    }

    private static FillAction MapCheckboxChoice(
        ExcelAnswer answer,
        List<(int Index, PdfTarget Target)> checkboxes,
        HashSet<int> used,
        string value)
    {
        if (value.Length == 0 || IsNotApplicable(value) || Negative.Contains(Normalize(value)))
        {
            foreach (var item in checkboxes)
            {
                used.Add(item.Index);
            }

            var shown = value.Length == 0 ? "blank" : value;
            return new FillAction
            {
                Section = answer.Section,
                ExcelLabel = answer.Label,
                ExcelValue = value,
                PdfLabel = "Tick box options",
                Kind = "checkbox",
                Status = value.Length > 0 ? "not_applicable" : "blank",
                Note = $"Excel answer is '{shown}', so no tick box in this section was ticked.",
                ExcelCell = $"{answer.Sheet}!{answer.Cell}"
            };
        }

        var scored = checkboxes
            .Where(item => !used.Contains(item.Index))
            .Select(item => (item.Index, item.Target, Score: Similarity(value, item.Target.OptionLabel)))
            .Where(item => item.Score >= 0.72)
            .OrderByDescending(item => item.Score)
            .ToList();

        if (scored.Count == 0)
        {
            var options = string.Join("; ", checkboxes.Select(item => item.Target.OptionLabel));
            return new FillAction
            {
                Section = answer.Section,
                ExcelLabel = answer.Label,
                ExcelValue = value,
                Kind = "checkbox",
                Status = "unmatched",
                Note = $"Answer '{value}' did not match a tick box option. Options: {options}.",
                ExcelCell = $"{answer.Sheet}!{answer.Cell}"
            };
        }

        var selected = scored[0];
        foreach (var item in checkboxes)
        {
            used.Add(item.Index);
        }

        return ActionFromTarget(
            answer,
            selected.Target,
            "filled",
            "ticked",
            $"Ticked the option matching '{value}' (score {selected.Score.ToString("0.00", CultureInfo.InvariantCulture)}).",
            selected.Target.OptionLabel);
    }
}
