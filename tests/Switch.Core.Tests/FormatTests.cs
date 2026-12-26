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
    public void Mixed_drops_offer_every_format() => Assert.Equal(6, Labels("a.png", "b.jpg", "c.mp3").Length);

    [Fact]
    public void Documents_offer_what_this_pc_can_make()
    {
        var none = new Engines(false, false, false, null);
        var edge = none with { Edge = "msedge.exe" };
        var office = new Engines(true, true, true, "msedge.exe");

        Assert.Equal(["DOCX", "JPG", "PNG", "TXT"], Labels(none, "a.pdf"));
        Assert.Equal(["TXT"], Labels(none, "a.docx"));
        Assert.Equal(["PDF", "JPG", "PNG", "TXT"], Labels(edge, "a.DOCX"));
        Assert.Empty(Labels(edge, "a.doc", "b.xlsx", "c.pptx"));
        Assert.Equal(["PDF", "JPG", "PNG"], Labels(edge, "a.txt"));
        Assert.Equal(["PDF", "DOCX", "JPG", "PNG", "TXT"], Labels(office, "a.doc"));
        Assert.Equal(["PDF", "JPG", "PNG"], Labels(office, "a.xlsx"));
        Assert.Equal(["PDF", "DOCX", "JPG", "PNG"], Labels(office, "a.md"));
    }

    [Fact]
    public void Mixed_files_offer_what_works_for_all_of_them()
    {
        var edge = new Engines(false, false, false, "msedge.exe");
        Assert.Equal(["PDF", "JPG", "PNG"], Labels(edge, "a.pdf", "b.webp"));
        Assert.Equal(["PDF", "DOCX", "JPG", "PNG", "TXT"], Labels(edge, "a.pdf", "b.docx"));
        Assert.Equal(["PDF", "JPG", "PNG"], Labels(edge, "a.docx", "b.png", "c.xlsx"));
    }

    [Fact]
    public void Says_which_app_is_missing()
    {
        var none = new Engines(false, false, false, null);
        Assert.Equal("Microsoft Word", none.Missing("a.rtf"));
        Assert.Equal("Microsoft Excel", none.Missing("a.xls"));
        Assert.Null(none.Missing("a.pdf"));
        Assert.Null(none.Missing("a.mp3"));
        Assert.Null((none with { Word = true }).Missing("a.rtf"));
    }

    [Fact]
    public void Unsupported_drops_offer_nothing()
    {
        Assert.Empty(Labels());
        Assert.Empty(Labels("a.mp3", "noextension", "photo.png.exe", "png"));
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

    private static string[] Labels(Engines engines, params string[] files) => [.. OutputFormat.For(files, engines).Select(f => f.Label)];
}
