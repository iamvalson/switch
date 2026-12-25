namespace Switch.Core.Conversion;

/// <summary>A format Switch can write, in the order it appears around the ring.</summary>
public sealed record OutputFormat(string Label, string Extension, ImageKind? Kind)
{
    public static readonly OutputFormat Jpg = new("JPG", ".jpg", ImageKind.Jpeg);
    public static readonly OutputFormat Png = new("PNG", ".png", ImageKind.Png);
    public static readonly OutputFormat Webp = new("WEBP", ".webp", ImageKind.Webp);
    public static readonly OutputFormat Ico = new("ICO", ".ico", ImageKind.Ico);
    public static readonly OutputFormat Bmp = new("BMP", ".bmp", ImageKind.Bmp);
    public static readonly OutputFormat Pdf = new("PDF", ".pdf", null);

    public static readonly IReadOnlyList<OutputFormat> All = [Jpg, Png, Webp, Ico, Bmp, Pdf];

    /// <summary>
    /// Formats worth offering for a set of dragged files. Unsupported files are ignored; the result is
    /// empty when none are supported. A format is hidden only when every file is already in it.
    /// </summary>
    public static IReadOnlyList<OutputFormat> For(IEnumerable<string> paths)
    {
        var kinds = paths.Select(ImageKinds.FromPath).Where(k => k is not null).Distinct().ToList();
        if (kinds.Count == 0) return [];
        return kinds.Count == 1 ? [.. All.Where(f => f.Kind != kinds[0])] : All;
    }
}
