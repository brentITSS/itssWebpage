namespace email_processor_function.Services.PdfForm;

public readonly record struct PdfRect(double X0, double Y0, double X1, double Y1)
{
    public double Width => X1 - X0;
    public double Height => Y1 - Y0;
    public double Cy => (Y0 + Y1) / 2;
}

public sealed class TextLine
{
    public int Page { get; init; }
    public string Text { get; set; } = "";
    public PdfRect Rect { get; set; }
    public double Size { get; init; }
    public string Font { get; init; } = "";
    public bool Bold { get; init; }
}

public sealed class PdfTarget
{
    public string Section { get; init; } = "";
    public string SectionTitle { get; init; } = "";
    public string Label { get; init; } = "";
    public string Kind { get; init; } = "";
    public int Page { get; init; }
    public List<PdfRect> Boxes { get; init; } = new();
    public string OptionLabel { get; init; } = "";
}

public sealed class PdfFormDocument
{
    public int PageCount { get; init; }
    public string FormType { get; set; } = "flat";
    public Dictionary<string, string> Sections { get; } = new();
    public List<PdfTarget> Targets { get; } = new();
}

public sealed class ExcelAnswer
{
    public string Section { get; init; } = "";
    public string SectionTitle { get; init; } = "";
    public string Label { get; init; } = "";
    public string DisplayValue { get; init; } = "";
    public int Row { get; init; }
    public string Sheet { get; init; } = "";
    public string Cell { get; init; } = "";
}

public sealed class ExcelSection
{
    public string Number { get; init; } = "";
    public string Title { get; init; } = "";
    public int Row { get; init; }
    public string Sheet { get; init; } = "";
}

public sealed class ExcelAnswerDocument
{
    public string Sheet { get; init; } = "";
    public string Layout { get; init; } = "";
    public List<ExcelSection> Sections { get; init; } = new();
    public List<ExcelAnswer> Answers { get; init; } = new();
}

public sealed class FillAction
{
    public string Section { get; init; } = "";
    public string ExcelLabel { get; init; } = "";
    public string ExcelValue { get; init; } = "";
    public string PdfLabel { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Status { get; init; } = "";
    public int? Page { get; init; }
    public List<PdfRect> Boxes { get; init; } = new();
    public string WrittenValue { get; set; } = "";
    public string Note { get; init; } = "";
    public string ExcelCell { get; init; } = "";
}

public sealed class PdfFormCompletionResult
{
    public byte[] PdfBytes { get; init; } = Array.Empty<byte>();
    public string FormType { get; init; } = "";
    public string ExcelLayout { get; init; } = "";
    public List<FillAction> Actions { get; init; } = new();
    public List<string> PdfUnanswered { get; init; } = new();

    public int FilledCount => Actions.Count(action => action.Status == "filled");
    public int UnmatchedCount => Actions.Count(action => action.Status == "unmatched");
}
