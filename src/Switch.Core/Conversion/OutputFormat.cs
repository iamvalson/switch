namespace Switch.Core.Conversion;

/// <summary>A format Switch can write.</summary>
/// <param name="Kind">The matching image kind, if it's an image format.</param>
/// <param name="Document">The matching document kind, if it's a document format.</param>
public sealed record OutputFormat(string Label, string Extension, ImageKind? Kind = null, DocumentKind? Document = null)
{
    public static readonly OutputFormat Jpg = new("JPG", ".jpg", ImageKind.Jpeg);
    public static readonly OutputFormat Png = new("PNG", ".png", ImageKind.Png);
    public static readonly OutputFormat Webp = new("WEBP", ".webp", ImageKind.Webp);
    public static readonly OutputFormat Ico = new("ICO", ".ico", ImageKind.Ico);
    public static readonly OutputFormat Bmp = new("BMP", ".bmp", ImageKind.Bmp);
    public static readonly OutputFormat Pdf = new("PDF", ".pdf", null, DocumentKind.Pdf);
    public static readonly OutputFormat Docx = new("DOCX", ".docx", null, DocumentKind.Docx);
    public static readonly OutputFormat Txt = new("TXT", ".txt", null, DocumentKind.Text);

    /// <summary>What images can become, in the order it appears around the ring.</summary>
    public static readonly IReadOnlyList<OutputFormat> Images = [Jpg, Png, Webp, Ico, Bmp, Pdf];

    /// <summary>What documents can become, in the order it appears around the ring.</summary>
    public static readonly IReadOnlyList<OutputFormat> Documents = [Pdf, Docx, Jpg, Png, Txt];

    /// <summary>
    /// Formats worth offering for a set of dragged files. Unsupported files are ignored; the result is
    /// empty when none are supported. Every offered format works for all the supported files, and a format
    /// is hidden when every file is already in it.
    /// </summary>
    public static IReadOnlyList<OutputFormat> For(IEnumerable<string> paths, Engines? engines = null)
    {
        engines ??= Engines.Installed;
        var files = paths.Select(p => (Image: ImageKinds.FromPath(p), Document: DocumentKinds.FromPath(p)))
            .Distinct()
            .Select(k => (k.Image, k.Document, Formats: Reachable(k.Image, k.Document, engines)))
            .Where(f => f.Formats.Count > 0)
            .ToList();
        if (files.Count == 0) return [];

        var order = files.Any(f => f.Document is not null) ? Documents : Images;
        return
        [
            .. order.Where(format =>
                files.All(f => f.Formats.Contains(format)) &&
                !files.All(f => format.IsAlready(f.Image, f.Document))),
        ];
    }

    private bool IsAlready(ImageKind? image, DocumentKind? document) =>
        image is not null ? image == Kind : document == Document;

    /// <summary>The formats a kind of file can become on this PC, its own format included.</summary>
    private static IReadOnlyList<OutputFormat> Reachable(ImageKind? image, DocumentKind? document, Engines engines) => document switch
    {
        _ when image is not null => Images,
        DocumentKind.Pdf => [Pdf, Jpg, Png, Txt],
        DocumentKind.Docx => engines.Layout ? Documents : [Docx, Txt],
        DocumentKind.Doc or DocumentKind.Rtf or DocumentKind.Odt when engines.Word => Documents,
        DocumentKind.PowerPoint when engines.PowerPoint => [Pdf, Jpg, Png],
        DocumentKind.Excel when engines.Excel => [Pdf, Jpg, Png],
        DocumentKind.Text when engines.Layout => engines.Word ? Documents : [Pdf, Jpg, Png, Txt],
        DocumentKind.Markdown when engines.Layout => engines.Word ? [Pdf, Docx, Jpg, Png] : [Pdf, Jpg, Png],
        _ => [],
    };
}
