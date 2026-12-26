using ImageMagick;

namespace Switch.Core.Conversion.PdfToWord;

/// <summary>Prepares pictures for the Word file.</summary>
internal static class Pictures
{
    private const double MinDpi = 200;
    private const double MaxDpi = 330;

    public static byte[] Draw(PdfFile pdf, PageContent page, Picture picture)
    {
        if (picture.Data is { } data) return data;
        var dpi = Math.Clamp(pdf.SharpestDpi(page.Index), MinDpi, MaxDpi);
        using var image = pdf.RenderPart(page.Index, page.Turn, picture.Box, dpi, page.Used);
        return Encode(image);
    }

    /// <summary>PNG keeps drawings crisp. For photos JPEG is much smaller.</summary>
    public static byte[] Encode(MagickImage image)
    {
        image.Strip();
        image.Format = MagickFormat.Png;
        var png = image.ToByteArray();
        if (png.Length < 60_000) return png;
        image.Format = MagickFormat.Jpeg;
        image.Quality = 90;
        var jpeg = image.ToByteArray();
        return jpeg.Length < png.Length * 0.6 ? jpeg : png;
    }
}
