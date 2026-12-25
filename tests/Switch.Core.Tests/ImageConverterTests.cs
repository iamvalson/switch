using System.Text;
using System.Text.RegularExpressions;
using ImageMagick;
using Switch.Core.Conversion;

namespace Switch.Core.Tests;

public sealed class ImageConverterTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly ImageConverter _converter = new();

    public static TheoryData<string, string> EveryPair()
    {
        var pairs = new TheoryData<string, string>();
        foreach (var from in new[] { "png", "jpg", "webp", "gif", "bmp", "ico", "tiff", "avif" })
        {
            foreach (var to in OutputFormat.For([$"a.{from}"])) pairs.Add(from, to.Label);
        }

        return pairs;
    }

    public void Dispose() => _folder.Dispose();

    [Theory]
    [MemberData(nameof(EveryPair))]
    public void Converts_every_offered_pair(string from, string to)
    {
        var source = Picture($"photo.{from}", 40, 24);
        var original = File.ReadAllBytes(source);

        var output = Assert.Single(Converted(source, Format(to)));

        Assert.Equal(_folder.File("photo" + Format(to).Extension), output);
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(2, _folder.Names().Length);
        if (to == "PDF")
        {
            Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(File.ReadAllBytes(output), 0, 5));
            return;
        }

        Assert.Equal(Format(to).Kind, ImageKinds.FromHeader(File.ReadAllBytes(output)));
        using var result = new MagickImage(output);
        if (to != "ICO") Assert.Equal((40u, 24u), (result.Width, result.Height));
        using var pixels = result.GetPixels();
        var colour = pixels.GetPixel((int)result.Width / 2, (int)result.Height / 2).ToColor()!;
        Assert.True(colour.R > 150 && colour.G < 110 && colour.B < 110, $"Expected red, got {colour}");
    }

    [Theory]
    [InlineData("JPG")]
    [InlineData("BMP")]
    public void Transparent_areas_become_white_not_black(string to)
    {
        using (var clear = new MagickImage(MagickColors.Transparent, 20, 20)) clear.Write(_folder.File("logo.png"));

        using var result = new MagickImage(Assert.Single(Converted(_folder.File("logo.png"), Format(to))));

        using var pixels = result.GetPixels();
        Assert.True(pixels.GetPixel(10, 10).ToColor()!.R > 250);
    }

    [Fact]
    public void Transparency_survives_webp()
    {
        using (var clear = new MagickImage(MagickColors.Transparent, 20, 20)) clear.Write(_folder.File("logo.png"));

        using var result = new MagickImage(Assert.Single(Converted(_folder.File("logo.png"), OutputFormat.Webp)));

        using var pixels = result.GetPixels();
        Assert.Equal(0, pixels.GetPixel(10, 10).ToColor()!.A);
    }

    [Fact]
    public void Sideways_phone_photos_come_out_upright()
    {
        using (var photo = new MagickImage(MagickColors.Red, 60, 30))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            photo.SetProfile(exif);
            photo.Orientation = Orientation.RightTop;
            photo.Write(_folder.File("phone.jpg"));
        }

        using var result = new MagickImage(Assert.Single(Converted(_folder.File("phone.jpg"), OutputFormat.Png)));

        Assert.Equal((30u, 60u), (result.Width, result.Height));
        Assert.True(result.Orientation is Orientation.TopLeft or Orientation.Undefined);
    }

    [Fact]
    public void Print_colours_are_converted_for_screens()
    {
        using (var print = new MagickImage(MagickColors.Red, 20, 20))
        {
            print.ColorSpace = ColorSpace.CMYK;
            print.Write(_folder.File("print.jpg"));
        }

        using var result = new MagickImage(Assert.Single(Converted(_folder.File("print.jpg"), OutputFormat.Png)));

        Assert.Equal(ColorSpace.sRGB, result.ColorSpace);
    }

    [Fact]
    public void Animated_gif_stays_animated_as_webp()
    {
        Frames("dance.gif", MagickFormat.Gif, 3);
        using var result = new MagickImageCollection(Assert.Single(Converted(_folder.File("dance.gif"), OutputFormat.Webp)));
        Assert.Equal(3, result.Count);
    }

    [Theory]
    [InlineData("PNG")]
    [InlineData("PDF")]
    public void Animated_gif_gives_one_still_elsewhere(string to)
    {
        Frames("dance.gif", MagickFormat.Gif, 3);
        Assert.Single(Converted(_folder.File("dance.gif"), Format(to)));
    }

    [Fact]
    public void Every_tiff_page_is_kept()
    {
        Frames("scan.tiff", MagickFormat.Tiff, 3);

        Assert.Equal(
            ["scan - page 1.png", "scan - page 2.png", "scan - page 3.png"],
            Converted(_folder.File("scan.tiff"), OutputFormat.Png).Select(Path.GetFileName));

        var pdf = Encoding.Latin1.GetString(File.ReadAllBytes(Assert.Single(Converted(_folder.File("scan.tiff"), OutputFormat.Pdf))));
        Assert.Matches(new Regex(@"/Count 3\b"), pdf);
    }

    [Theory]
    [InlineData(1000, 400, new[] { 16, 24, 32, 48, 64, 128, 256 })]
    [InlineData(50, 50, new[] { 16, 24, 32, 48 })]
    [InlineData(5, 5, new[] { 16 })]
    public void Icons_are_square_and_never_enlarged(int width, int height, int[] sizes)
    {
        var source = Picture("logo.png", (uint)width, (uint)height);
        using var icon = new MagickImageCollection(Assert.Single(Converted(source, OutputFormat.Ico)));
        Assert.Equal(sizes, icon.Select(i => (int)i.Width).Order());
        Assert.All(icon, i => Assert.Equal(i.Width, i.Height));
    }

    [Fact]
    public void The_largest_icon_size_is_used()
    {
        var icon = Assert.Single(Converted(Picture("logo.png", 200, 200), OutputFormat.Ico));
        File.Delete(_folder.File("logo.png"));
        using var result = new MagickImage(Assert.Single(Converted(icon, OutputFormat.Png)));
        Assert.Equal(128u, result.Width);
    }

    [Fact]
    public void Existing_files_are_never_replaced()
    {
        var source = Picture("photo.png", 10, 10);
        File.WriteAllText(_folder.File("photo.jpg"), "precious");
        Directory.CreateDirectory(_folder.File("photo (2).jpg"));

        Assert.Equal(_folder.File("photo (3).jpg"), Assert.Single(Converted(source, OutputFormat.Jpg)));
        Assert.Equal("precious", File.ReadAllText(_folder.File("photo.jpg")));
    }

    [Theory]
    [InlineData("фото 写真 🎉.png")]
    [InlineData("archive.tar.v1.png")]
    [InlineData("100% [final] #2 & more.PNG")]
    [InlineData(".png.png")]
    public void Awkward_names_work(string name)
    {
        var output = Assert.Single(Converted(Picture(name, 10, 10), OutputFormat.Jpg));
        Assert.Equal(Path.GetFileNameWithoutExtension(name) + ".jpg", Path.GetFileName(output));
    }

    [Fact]
    public void Paths_longer_than_260_characters_work()
    {
        var deep = _folder.File(Path.Combine(new string('a', 120), new string('b', 120)));
        Directory.CreateDirectory(deep);
        File.Move(Picture("photo.png", 10, 10), Path.Combine(deep, "photo.png"));
        Assert.Single(Converted(Path.Combine(deep, "photo.png"), OutputFormat.Jpg));
    }

    [Fact]
    public void Read_only_originals_work()
    {
        var source = Picture("photo.png", 10, 10);
        File.SetAttributes(source, FileAttributes.ReadOnly);
        var output = Assert.Single(Converted(source, OutputFormat.Jpg));
        Assert.Equal((FileAttributes)0, File.GetAttributes(output) & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Temporary));
        File.SetAttributes(source, FileAttributes.Normal);
    }

    [Fact]
    public void A_png_named_jpg_can_become_a_real_jpg()
    {
        File.Move(Picture("photo.png", 10, 10), _folder.File("photo.jpg"));
        var output = Assert.Single(Converted(_folder.File("photo.jpg"), OutputFormat.Jpg));
        Assert.Equal(ImageKind.Jpeg, ImageKinds.FromHeader(File.ReadAllBytes(output)));
    }

    [Fact]
    public void Files_already_in_the_format_are_left_alone()
    {
        var result = _converter.Convert(Picture("photo.png", 10, 10), OutputFormat.Png);
        Assert.Equal(ConversionStatus.AlreadyInFormat, result.Status);
        Assert.Equal(["photo.png"], _folder.Names());
    }

    [Fact]
    public void Folders_and_other_types_are_unsupported()
    {
        Directory.CreateDirectory(_folder.File("album.png"));
        File.WriteAllText(_folder.File("notes.txt"), "hello");
        Assert.Equal(ConversionStatus.Unsupported, _converter.Convert(_folder.File("album.png"), OutputFormat.Jpg).Status);
        Assert.Equal(ConversionStatus.Unsupported, _converter.Convert(_folder.File("notes.txt"), OutputFormat.Jpg).Status);
    }

    [Fact]
    public void Problems_are_explained_and_leave_nothing_behind()
    {
        File.WriteAllBytes(_folder.File("empty.png"), []);
        File.WriteAllText(_folder.File("text.png"), "this is not a picture at all");
        var whole = File.ReadAllBytes(Picture("whole.png", 300, 300, noise: true));
        File.WriteAllBytes(_folder.File("half.png"), whole[..(whole.Length / 2)]);
        var jpg = File.ReadAllBytes(Picture("whole.jpg", 300, 300, noise: true));
        File.WriteAllBytes(_folder.File("half.jpg"), jpg[..(jpg.Length / 2)]);
        File.WriteAllBytes(_folder.File("header.png"), whole[..20]);
        var before = _folder.Names();

        AssertFails("empty.png", "The file is empty");
        AssertFails("text.png", "This isn't an image Switch can read");
        AssertFails("half.png", "The image is damaged");
        AssertFails("header.png", "The image is damaged");
        AssertFails("half.jpg", "The image is damaged", OutputFormat.Png);
        AssertFails("missing.png", "The file is no longer there");
        Assert.Equal(before, _folder.Names());
    }

    [Fact]
    public void Files_locked_by_another_app_are_explained()
    {
        var source = Picture("photo.png", 10, 10);
        using var locked = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None);
        AssertFails("photo.png", "The file is in use by another app");
    }

    [Fact]
    public void A_script_disguised_as_an_image_is_never_run()
    {
        var target = _folder.File("stolen.png").Replace('\\', '/');
        File.WriteAllText(_folder.File("evil.png"),
            $"<?xml version=\"1.0\"?><image><read filename=\"xc:red\"/><write filename=\"{target}\"/></image>");
        AssertFails("evil.png", "This isn't an image Switch can read");
        Assert.Equal(["evil.png"], _folder.Names());
    }

    [Fact]
    public void Tiny_files_claiming_huge_sizes_are_rejected_before_decoding()
    {
        var png = File.ReadAllBytes(Picture("bomb.png", 10, 10));
        // Rewrite the header to claim 60000 x 60000, with a matching checksum.
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), 60000);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20), 60000);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(29), Crc(png.AsSpan(12, 17)));
        File.WriteAllBytes(_folder.File("bomb.png"), png);
        AssertFails("bomb.png", "The image is too large");
    }

    [Fact]
    public void Images_too_wide_for_webp_are_explained()
    {
        Picture("panorama.png", 17000, 4);
        AssertFails("panorama.png", "The image is too large for WEBP", OutputFormat.Webp);
        Assert.Equal(["panorama.png"], _folder.Names());
    }

    [Fact]
    public void Cancelling_leaves_nothing_behind()
    {
        var source = Picture("photo.png", 10, 10);
        using var cancel = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() =>
            OutputFile.Save(_folder.Path, "photo", ".jpg", _ => cancel.Cancel(), cancel.Token));
        Assert.Throws<OperationCanceledException>(() => _converter.Convert(source, OutputFormat.Jpg, cancel.Token));
        Assert.Equal(["photo.png"], _folder.Names());
    }

    [Fact]
    public void Very_long_names_are_shortened_to_fit()
    {
        var name = OutputFile.Name(new string('x', 251), 2, ".webp");
        Assert.Equal(255, name.Length);
        Assert.EndsWith("x (2).webp", name);
        Assert.False(char.IsHighSurrogate(OutputFile.Name(string.Concat(Enumerable.Repeat("🎉", 127)), 1, ".webp")[^6]));
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFF;
        foreach (var value in data)
        {
            crc ^= value;
            for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
        }

        return ~crc;
    }

    private static OutputFormat Format(string label) => OutputFormat.Images.Single(f => f.Label == label);

    private IReadOnlyList<string> Converted(string source, OutputFormat format)
    {
        var result = _converter.Convert(source, format);
        Assert.True(result.Status == ConversionStatus.Converted, $"{result.Status}: {result.Error}");
        return result.Outputs;
    }

    private void AssertFails(string name, string message, OutputFormat? format = null)
    {
        var result = _converter.Convert(_folder.File(name), format ?? OutputFormat.Jpg);
        Assert.Equal((ConversionStatus.Failed, message), (result.Status, result.Error));
    }

    private string Picture(string name, uint width, uint height, bool noise = false)
    {
        var path = _folder.File(name);
        using var image = new MagickImage(MagickColors.Red, width, height);
        if (noise) image.AddNoise(NoiseType.Random);
        // Written through a stream so odd names aren't read as ImageMagick patterns.
        using var stream = File.Create(path);
        image.Write(stream, Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".png" => MagickFormat.Png,
            ".jpg" => MagickFormat.Jpeg,
            ".webp" => MagickFormat.WebP,
            ".gif" => MagickFormat.Gif,
            ".bmp" => MagickFormat.Bmp,
            ".ico" => MagickFormat.Ico,
            ".tiff" => MagickFormat.Tiff,
            ".avif" => MagickFormat.Avif,
            _ => throw new ArgumentException(name),
        });
        return path;
    }

    private void Frames(string name, MagickFormat format, int count)
    {
        using var frames = new MagickImageCollection();
        for (var i = 0; i < count; i++)
        {
            frames.Add(new MagickImage(new MagickColor((byte)(80 * i), 40, 90), 20, 20) { AnimationDelay = 10 });
        }

        frames.Write(_folder.File(name), format);
    }
}
