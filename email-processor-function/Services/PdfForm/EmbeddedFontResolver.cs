using System.Reflection;
using PdfSharpCore.Fonts;

namespace email_processor_function.Services.PdfForm;

/// <summary>
/// Supplies the bundled Bitstream Vera font so PDF text can be drawn on Linux,
/// where Arial and other desktop fonts are not installed.
/// </summary>
public sealed class EmbeddedFontResolver : IFontResolver
{
    public const string FamilyName = "Vera";
    private const string FaceName = "Vera#Regular";
    private static readonly Lazy<byte[]> FontBytes = new(LoadFont);

    public string DefaultFontName => FamilyName;

    public byte[] GetFont(string faceName) => FontBytes.Value;

    public FontResolverInfo ResolveTypeface(string familyName, bool isBold, bool isItalic)
    {
        return new FontResolverInfo(FaceName);
    }

    private static byte[] LoadFont()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith("Vera.ttf", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("The embedded font Vera.ttf was not found.");

        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("The embedded font Vera.ttf could not be opened.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
