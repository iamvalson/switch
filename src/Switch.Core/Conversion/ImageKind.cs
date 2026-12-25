namespace Switch.Core.Conversion;

/// <summary>Image types Switch can read.</summary>
public enum ImageKind
{
    Png,
    Jpeg,
    Webp,
    Gif,
    Bmp,
    Ico,
    Tiff,
    Heic,
    Avif,
}

public static class ImageKinds
{
    private static readonly Dictionary<string, ImageKind> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = ImageKind.Png,
        [".jpg"] = ImageKind.Jpeg,
        [".jpeg"] = ImageKind.Jpeg,
        [".jpe"] = ImageKind.Jpeg,
        [".jfif"] = ImageKind.Jpeg,
        [".webp"] = ImageKind.Webp,
        [".gif"] = ImageKind.Gif,
        [".bmp"] = ImageKind.Bmp,
        [".dib"] = ImageKind.Bmp,
        [".ico"] = ImageKind.Ico,
        [".tif"] = ImageKind.Tiff,
        [".tiff"] = ImageKind.Tiff,
        [".heic"] = ImageKind.Heic,
        [".heif"] = ImageKind.Heic,
        [".avif"] = ImageKind.Avif,
    };

    /// <summary>
    /// Guesses the kind from the file name only. Used while dragging, where touching the disk
    /// could stall the pointer on network drives or cloud files that are not downloaded yet.
    /// </summary>
    public static ImageKind? FromPath(string path) =>
        ByExtension.TryGetValue(Path.GetExtension(path), out var kind) ? kind : null;

    /// <summary>
    /// Identifies the kind from the file's first bytes. The decoder is only ever told to use one of
    /// these, so a file cannot pick a riskier decoder by lying about its extension.
    /// </summary>
    public static ImageKind? FromHeader(ReadOnlySpan<byte> h)
    {
        if (h.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return ImageKind.Png;
        if (h.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return ImageKind.Jpeg;
        if (h.StartsWith("GIF87a"u8) || h.StartsWith("GIF89a"u8)) return ImageKind.Gif;
        if (h.Length >= 12 && h.StartsWith("RIFF"u8) && h[8..].StartsWith("WEBP"u8)) return ImageKind.Webp;
        if (h.StartsWith((ReadOnlySpan<byte>)[0x49, 0x49, 0x2A, 0x00]) ||
            h.StartsWith((ReadOnlySpan<byte>)[0x4D, 0x4D, 0x00, 0x2A]) ||
            h.StartsWith((ReadOnlySpan<byte>)[0x49, 0x49, 0x2B, 0x00]) ||
            h.StartsWith((ReadOnlySpan<byte>)[0x4D, 0x4D, 0x00, 0x2B])) return ImageKind.Tiff;
        if (h.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x01, 0x00])) return ImageKind.Ico;
        if (h.Length >= 12 && h[4..].StartsWith("ftyp"u8)) return FromBrands(h);
        if (h.Length >= 14 && h.StartsWith("BM"u8)) return ImageKind.Bmp;
        return null;
    }

    private static ImageKind? FromBrands(ReadOnlySpan<byte> h)
    {
        var size = (int)Math.Min(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(h), (uint)h.Length);
        var heic = false;
        for (var i = 8; i + 4 <= size; i += 4)
        {
            if (i == 12) continue; // minor version, not a brand
            var brand = h.Slice(i, 4);
            if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8)) return ImageKind.Avif;
            heic |= brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) ||
                    brand.SequenceEqual("hevc"u8) || brand.SequenceEqual("mif1"u8);
        }

        return heic ? ImageKind.Heic : null;
    }
}
