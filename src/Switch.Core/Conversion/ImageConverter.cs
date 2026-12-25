using ImageMagick;

namespace Switch.Core.Conversion;

/// <summary>Converts one image file, saving the result next to the original.</summary>
public sealed class ImageConverter
{
    /// <summary>Total pixels across all frames. Stops small files that unpack to many gigabytes.</summary>
    public const long MaxPixels = 300_000_000;

    private const uint WebpMaxSide = 16383;
    private const uint JpegMaxSide = 65500;
    private const double PdfMaxInches = 200;
    private static readonly uint[] IconSizes = [16, 24, 32, 48, 64, 128, 256];

    public ConversionResult Convert(string path, OutputFormat format, CancellationToken cancel = default)
    {
        try
        {
            if (Directory.Exists(path) || ImageKinds.FromPath(path) is null)
                return new(path, ConversionStatus.Unsupported, []);

            using var stream = OpenSource(path);
            var kind = Identify(stream);
            // A PNG misnamed "photo.jpg" is still worth converting to a real JPG, so both must match.
            if (kind == format.Kind && ImageKinds.FromPath(path) == format.Kind)
                return new(path, ConversionStatus.AlreadyInFormat, []);

            using var frames = Read(stream, kind);
            cancel.ThrowIfCancellationRequested();
            return new(path, ConversionStatus.Converted, Write(path, kind, frames, format, cancel));
        }
        catch (ConversionException e)
        {
            return ConversionResult.Failed(path, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or MagickException)
        {
            return ConversionResult.Failed(path, Describe(e));
        }
    }

    internal static FileStream OpenSource(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (UnauthorizedAccessException e)
        {
            throw new ConversionException("You don't have permission to open this file", e);
        }
    }

    private static ImageKind Identify(FileStream stream)
    {
        if (stream.Length == 0) throw new ConversionException("The file is empty");
        Span<byte> header = stackalloc byte[128];
        var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        stream.Position = 0;
        return ImageKinds.FromHeader(header[..read]) ?? throw new ConversionException("This isn't an image Switch can read");
    }

    private static MagickImageCollection Read(FileStream stream, ImageKind kind)
    {
        var settings = new MagickReadSettings { Format = ReadFormat(kind) };
        using (var info = new MagickImageCollection())
        {
            info.Ping(stream, settings);
            if (info.Count == 0) throw new ConversionException("The image is damaged");
            if (info.Sum(i => (long)i.Width * i.Height) > MaxPixels) throw new ConversionException("The image is too large");
        }

        stream.Position = 0;
        var frames = new MagickImageCollection();
        var truncated = false;
        frames.Warning += (_, e) => truncated |= e.Message.Contains("premature end", StringComparison.OrdinalIgnoreCase);
        try
        {
            frames.Read(stream, settings);
            if (truncated || frames.Count == 0) throw new ConversionException("The image is damaged");
            return frames;
        }
        catch
        {
            frames.Dispose();
            throw;
        }
    }

    private static List<string> Write(string path, ImageKind kind, MagickImageCollection frames, OutputFormat format, CancellationToken cancel)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var name = Path.GetFileNameWithoutExtension(path);

        if (format == OutputFormat.Webp && kind == ImageKind.Gif && frames.Count > 1)
        {
            frames.Coalesce();
            foreach (var frame in frames) PrepareWebp(frame);
            return [OutputFile.Save(folder, name, format.Extension, s => frames.Write(s, MagickFormat.WebP), cancel)];
        }

        var pages = Pages(kind, frames);
        foreach (var page in pages) Normalise(page);

        if (format == OutputFormat.Pdf)
        {
            foreach (var page in pages) PreparePdf(page, kind);
            using var pdf = new MagickImageCollection(pages.Select(p => p.Clone()));
            return [OutputFile.Save(folder, name, format.Extension, s => pdf.Write(s, MagickFormat.Pdf), cancel)];
        }

        var outputs = new List<string>(pages.Count);
        for (var i = 0; i < pages.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var page = pages[i];
            var pageName = pages.Count == 1 ? name : $"{name} - page {i + 1}";
            outputs.Add(OutputFile.Save(folder, pageName, format.Extension, s => WriteImage(page, format, s), cancel));
        }

        return outputs;
    }

    /// <summary>
    /// The frames that matter: every page of a TIFF, the largest size in an icon, otherwise the first frame.
    /// </summary>
    private static List<IMagickImage<byte>> Pages(ImageKind kind, MagickImageCollection frames) => kind switch
    {
        ImageKind.Tiff => [.. frames],
        ImageKind.Ico => [frames.MaxBy(f => (long)f.Width * f.Height)!],
        _ => [frames[0]],
    };

    private static void Normalise(IMagickImage<byte> image)
    {
        image.AutoOrient();
        image.ResetPage();
        if (image.ColorSpace == ColorSpace.CMYK && !image.TransformColorSpace(ColorProfiles.SRGB))
            image.ColorSpace = ColorSpace.sRGB;
    }

    internal static void WriteImage(IMagickImage<byte> image, OutputFormat format, Stream stream)
    {
        if (format == OutputFormat.Jpg)
        {
            if (Math.Max(image.Width, image.Height) > JpegMaxSide) throw new ConversionException("The image is too large for JPG");
            FlattenOnWhite(image);
            image.Quality = 92;
            image.Write(stream, MagickFormat.Jpeg);
        }
        else if (format == OutputFormat.Png)
        {
            image.Write(stream, MagickFormat.Png);
        }
        else if (format == OutputFormat.Webp)
        {
            PrepareWebp(image);
            image.Write(stream, MagickFormat.WebP);
        }
        else if (format == OutputFormat.Bmp)
        {
            FlattenOnWhite(image);
            image.Write(stream, MagickFormat.Bmp3);
        }
        else if (format == OutputFormat.Ico)
        {
            using var icon = Icon(image);
            icon.Write(stream, MagickFormat.Ico);
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(format), format.Label, "No writer for this format");
        }
    }

    private static void PrepareWebp(IMagickImage<byte> image)
    {
        if (Math.Max(image.Width, image.Height) > WebpMaxSide) throw new ConversionException("The image is too large for WEBP");
        image.Quality = 90;
    }

    private static void PreparePdf(IMagickImage<byte> image, ImageKind kind)
    {
        FlattenOnWhite(image);
        var photo = kind is ImageKind.Jpeg or ImageKind.Webp or ImageKind.Heic or ImageKind.Avif;
        image.Settings.Compression = photo ? CompressionMethod.JPEG : CompressionMethod.Zip;
        image.Quality = 92;
        image.Density = new Density(PdfDensity(image), DensityUnit.PixelsPerInch);
    }

    private static double PdfDensity(IMagickImage<byte> image)
    {
        var density = image.Density.ChangeUnits(DensityUnit.PixelsPerInch).X;
        if (image.Density.Units == DensityUnit.Undefined || double.IsNaN(density) || density is < 50 or > 1200) density = 96;
        return Math.Max(density, Math.Max(image.Width, image.Height) / PdfMaxInches);
    }

    private static void FlattenOnWhite(IMagickImage<byte> image)
    {
        image.BackgroundColor = MagickColors.White;
        if (image.HasAlpha) image.Alpha(AlphaAction.Remove);
    }

    /// <summary>A square icon at each standard size, padded with transparency and never enlarged.</summary>
    private static MagickImageCollection Icon(IMagickImage<byte> image)
    {
        var longest = Math.Max(image.Width, image.Height);
        var icon = new MagickImageCollection();
        foreach (var size in IconSizes.Where(s => s <= longest || s == IconSizes[0]))
        {
            var copy = image.Clone();
            copy.BackgroundColor = MagickColors.Transparent;
            if (longest > size) copy.Resize(size, size);
            copy.Extent(size, size, Gravity.Center, MagickColors.Transparent);
            copy.ResetPage();
            icon.Add(copy);
        }

        return icon;
    }

    private static MagickFormat ReadFormat(ImageKind kind) => kind switch
    {
        ImageKind.Png => MagickFormat.Png,
        ImageKind.Jpeg => MagickFormat.Jpeg,
        ImageKind.Webp => MagickFormat.WebP,
        ImageKind.Gif => MagickFormat.Gif,
        ImageKind.Bmp => MagickFormat.Bmp,
        ImageKind.Ico => MagickFormat.Ico,
        ImageKind.Tiff => MagickFormat.Tiff,
        ImageKind.Heic => MagickFormat.Heic,
        ImageKind.Avif => MagickFormat.Avif,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    internal static string Describe(Exception e) => e switch
    {
        FileNotFoundException or DirectoryNotFoundException => "The file is no longer there",
        UnauthorizedAccessException => "Switch can't save in this folder",
        IOException when (e.HResult & 0xFFFF) is 32 or 33 => "The file is in use by another app",
        IOException when (e.HResult & 0xFFFF) is 39 or 112 => "There isn't enough disk space",
        IOException => "The file couldn't be read or saved",
        MagickResourceLimitErrorException => "The image is too large",
        MagickException => "The image is damaged",
        _ => "Something went wrong",
    };
}
