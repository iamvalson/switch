using Switch.Core.Conversion;

namespace Switch.Core.Tests;

public class FormatTests
{
    [Fact]
    public void Offers_everything_but_the_current_format()
    {
        Assert.Equal(["JPG", "WEBP", "ICO", "BMP", "PDF"], Labels("a.png"));
        Assert.Equal(["PNG", "WEBP", "ICO", "BMP", "PDF"], Labels("a.JPEG", "b.jpg"));
        Assert.Equal(["JPG", "PNG", "WEBP", "ICO", "BMP", "PDF"], Labels("a.heic"));
    }

    [Fact]
    public void Mixed_drops_offer_every_format() => Assert.Equal(6, Labels("a.png", "b.jpg", "c.txt").Length);

    [Fact]
    public void Unsupported_drops_offer_nothing()
    {
        Assert.Empty(Labels());
        Assert.Empty(Labels("a.txt", "noextension", "photo.png.exe", "png"));
    }

    [Theory]
    [InlineData("ftypavif", ImageKind.Avif)]
    [InlineData("ftypmif1\0\0\0\0avif", ImageKind.Avif)]
    [InlineData("ftypmif1\0\0\0\0heic", ImageKind.Heic)]
    [InlineData("ftypheic", ImageKind.Heic)]
    [InlineData("ftypmp42\0\0\0\0isom", null)]
    [InlineData("ftypqt  avif", null)] // the minor version is not a brand
    public void Tells_phone_photos_from_videos(string box, ImageKind? expected)
    {
        byte[] header = [0, 0, 0, (byte)(box.Length + 4), .. box.Select(c => (byte)c), .. new byte[8]];
        Assert.Equal(expected, ImageKinds.FromHeader(header));
    }

    [Fact]
    public void Every_header_length_is_safe()
    {
        byte[][] starts = [[0x89, 0x50], "RIFF"u8.ToArray(), "BM"u8.ToArray(), [0xFF, 0xFF, 0xFF, 0xFF, .. "ftypavif"u8]];
        foreach (var start in starts)
        {
            for (var length = 0; length <= 16; length++)
                _ = ImageKinds.FromHeader([.. start.Take(length), .. new byte[Math.Max(0, length - start.Length)]]);
        }
    }

    private static string[] Labels(params string[] files) => [.. OutputFormat.For(files).Select(f => f.Label)];
}
