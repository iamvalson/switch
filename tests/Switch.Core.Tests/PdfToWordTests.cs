using System.IO.Compression;
using System.Xml.Linq;
using ImageMagick;
using Switch.Core.Conversion;
using Switch.Core.Conversion.PdfToWord;
using static Switch.Core.Tests.Samples;

namespace Switch.Core.Tests;

public sealed class PdfToWordTests : IDisposable
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private readonly TempFolder _folder = new();
    private readonly DocumentConverter _converter = new(new Engines(false, false, false, null));

    public void Dispose() => _folder.Dispose();

    /// <summary>Two pages with a heading, a paragraph over the page break, a list, a table and page numbers.</summary>
    internal static byte[] Report() => DrawnPdf(
        Text(60, 90, "Yearly report", 24, bold: true) +
        Text(60, 130, "The committee looked at the results of the survey in March and then agreed that all of the work") +
        Text(60, 145, "should go on for another year, with partners in every region of the country.") +
        Text(60, 180, "People", 14, bold: true) +
        Text(60, 205, "1. Choose new trainers") + Text(60, 220, "2. Agree on the dates") + Text(60, 235, "3. Order the books") +
        string.Concat(Enumerable.Range(0, 3).Select(i => Line(60, 260 + i * 20, 360, 260 + i * 20) + Line(60 + i * 150, 260, 60 + i * 150, 300))) +
        Text(66, 274, "City", bold: true) + Text(216, 274, "Visitors", bold: true) + Text(66, 294, "Lagos") + Text(216, 294, "1,204") +
        Text(60, 735, "Everyone who took part in the first year said that the training was clear and practical, but some") +
        Text(60, 750, "of them had asked us for more time to practise their new skills well before the last test and") +
        Text(270, 810, "Page 1", 9),
        Text(60, 90, "they would like to meet again next year, because talking to people from other places helped") +
        Text(60, 105, "them a lot.") +
        Text(270, 810, "Page 2", 9));

    [Fact]
    public void Text_becomes_paragraphs_headings_lists_and_tables()
    {
        var body = Body(Report());
        var paragraphs = body.Elements(W + "p").Where(p => TextOf(p).Length > 0).ToList();

        Assert.Equal("Yearly report", TextOf(paragraphs[0]));
        Assert.Equal("Title", Style(paragraphs[0]));
        Assert.EndsWith("agreed that all of the work should go on for another year, with partners in every region of the country.", TextOf(paragraphs[1]));
        Assert.Null(Style(paragraphs[1]));
        Assert.Equal("Heading1", Style(paragraphs[2]));

        // Real list items, without a typed number.
        Assert.Equal(["Choose new trainers", "Agree on the dates", "Order the books"], paragraphs.Skip(3).Take(3).Select(TextOf));
        Assert.All(paragraphs.Skip(3).Take(3), p => Assert.Single(p.Descendants(W + "numPr")));

        var table = Assert.Single(body.Elements(W + "tbl"));
        Assert.Equal(["City", "Visitors", "Lagos", "1,204"], table.Descendants(W + "tc").Select(TextOf));
        Assert.Equal(2, table.Elements(W + "tr").Count());
    }

    [Fact]
    public void A_paragraph_goes_on_after_a_page_break()
    {
        var body = Body(Report());
        Assert.Contains(body.Elements(W + "p"), p => TextOf(p).Contains("well before the last test and they would like to meet again"));
    }

    [Fact]
    public void Page_numbers_move_to_the_footer()
    {
        var file = Convert(Report());
        Assert.DoesNotContain("Page 1", TextOf(Part(file, "word/document.xml")));
        var footer = Part(file, "word/footer1.xml");
        Assert.StartsWith("Page ", TextOf(footer));
        Assert.Contains(footer.Descendants(W + "instrText"), i => i.Value.Contains("PAGE"));
    }

    [Fact]
    public void Columns_are_read_one_after_the_other()
    {
        const string Words = "words that fill up a narrow column of";
        var lines = Enumerable.Range(1, 20).ToList();
        var body = Body(DrawnPdf(string.Concat(lines.Select(i => Text(60, 80 + i * 14, $"left {i} {Words}", 10) + Text(320, 80 + i * 14, $"right {i} {Words}", 10)))));
        var text = TextOf(body);
        Assert.True(text.IndexOf("left 20", StringComparison.Ordinal) < text.IndexOf("right 1 ", StringComparison.Ordinal), text);
        Assert.Equal("2", body.Descendants(W + "cols").Single().Attribute(W + "num")?.Value);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(270)]
    public void Turned_pages_come_out_upright(int turn)
    {
        // The text runs up or down the sheet, which is shown turned.
        var page = turn == 90 ? "BT /F1 14 Tf 0 1 -1 0 200 100 Tm (Upright words) Tj ET" : "BT /F1 14 Tf 0 -1 1 0 200 500 Tm (Upright words) Tj ET";
        var body = Body(TurnedPdf(turn, page));
        Assert.Contains("Upright words", TextOf(body));
        var size = body.Descendants(W + "pgSz").Single();
        Assert.True((int)size.Attribute(W + "h")! > (int)size.Attribute(W + "w")!);
    }

    [Fact]
    public void Pictures_without_text_are_kept()
    {
        using (var photo = new MagickImage("gradient:red-blue", new MagickReadSettings { Width = 600, Height = 400 })) photo.Write(_folder.File("photo.png"));
        var pdf = Assert.Single(new ImageConverter().Convert(_folder.File("photo.png"), OutputFormat.Pdf).Outputs);
        using var zip = ZipFile.OpenRead(Convert(File.ReadAllBytes(pdf)));
        var media = Assert.Single(zip.Entries, e => e.FullName.StartsWith("word/media/", StringComparison.Ordinal));
        using var stream = media.Open();
        using var picture = new MagickImage(stream);
        Assert.InRange((double)picture.Width / picture.Height, 1.45, 1.55);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(90)]
    [InlineData(180)]
    public void Scanned_pages_become_text(int turn)
    {
        Assert.SkipUnless(TextRecognizer.Available, "Windows has no language to recognise text in");
        var scan = Scan(Report(), turn);

        var body = Body(scan);
        var text = TextOf(body);
        Assert.Contains("Yearly report", text);
        Assert.Contains("should go on for another year", text);
        var table = Assert.Single(body.Elements(W + "tbl"));
        Assert.Equal(["City", "Visitors", "Lagos", "1,204"], table.Descendants(W + "tc").Select(TextOf));

        var plain = _converter.Convert(Write("scan.pdf", scan), OutputFormat.Txt);
        Assert.Contains("agreed that all of the work", File.ReadAllText(Assert.Single(plain.Outputs)));
    }

    [Theory]
    [InlineData("1,5OO.OO", "1,500.00")]
    [InlineData("l2.O5", "12.05")]
    [InlineData("N3,OOO", "N3,000")]
    [InlineData("O.K.", "O.K.")]
    [InlineData("Oil", "Oil")]
    [InlineData("H2O", "H2O")]
    [InlineData("100", "100")]
    public void Misread_digits_are_corrected(string read, string expected) => Assert.Equal(expected, ScanReader.FixNumber(read));

    [Fact]
    public void Every_part_of_the_file_is_there()
    {
        using var zip = ZipFile.OpenRead(Convert(Report()));
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Equal(names.Distinct(), names);
        var types = Load(zip, "[Content_Types].xml").Elements().Select(e => (string?)e.Attribute("PartName") ?? "." + (string?)e.Attribute("Extension")).ToList();
        foreach (var name in names.Where(n => n != "[Content_Types].xml"))
        {
            Assert.True(types.Contains("/" + name) || types.Contains(Path.GetExtension(name)), $"{name} has no type");
            if (!name.EndsWith(".rels", StringComparison.Ordinal)) continue;
            var folder = name.Replace("_rels/", "", StringComparison.Ordinal);
            folder = folder[..(folder.LastIndexOf('/') + 1)];
            foreach (var link in Load(zip, name).Elements().Where(e => (string?)e.Attribute("TargetMode") != "External"))
                Assert.Contains(folder + (string?)link.Attribute("Target"), names);
        }
    }

    [Fact]
    public void Problem_pdfs_say_what_is_wrong()
    {
        Fails(DrawnPdf(""), "The PDF is empty");
        Fails(ProtectedPdf(), "The PDF has a password");
        Fails("%PDF-1.7 and nothing else"u8.ToArray(), "The PDF is damaged");
        Assert.Equal(["a.pdf"], _folder.Names());
    }

    [Fact]
    public void An_empty_page_stays_between_the_others()
    {
        var body = Body(DrawnPdf(Text(60, 90, "First page"), "", Text(60, 90, "Third page")));
        Assert.Equal(2, body.Descendants(W + "pageBreakBefore").Count());
    }

    [Fact]
    public void Cancelling_leaves_nothing_behind()
    {
        var source = Write("a.pdf", Report());
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => _converter.Convert(source, OutputFormat.Docx, cancel.Token));
        Assert.Equal(["a.pdf"], _folder.Names());
    }

    /// <summary>A PDF that only has a picture of the first page, a little blurred and turned.</summary>
    private byte[] Scan(byte[] pdf, int turn)
    {
        var page = _converter.Convert(Write("page.pdf", pdf), OutputFormat.Png).Outputs[0];
        using var picture = new MagickImage(page) { BackgroundColor = MagickColors.White };
        picture.Blur(0, 0.6);
        picture.Rotate(turn);
        picture.ResetPage();
        picture.Density = new Density(200);
        return picture.ToByteArray(MagickFormat.Pdf);
    }

    private string Write(string name, byte[] content)
    {
        File.WriteAllBytes(_folder.File(name), content);
        return _folder.File(name);
    }

    private string Convert(byte[] pdf)
    {
        var result = _converter.Convert(Write("a.pdf", pdf), OutputFormat.Docx);
        Assert.Null(result.Error);
        return Assert.Single(result.Outputs);
    }

    private void Fails(byte[] pdf, string message) => Assert.Equal(message, _converter.Convert(Write("a.pdf", pdf), OutputFormat.Docx).Error);

    private XElement Body(byte[] pdf) => Part(Convert(pdf), "word/document.xml").Element(W + "body")!;

    private static XElement Part(string file, string name)
    {
        using var zip = ZipFile.OpenRead(file);
        return Load(zip, name);
    }

    private static XElement Load(ZipArchive zip, string name)
    {
        using var stream = zip.GetEntry(name)!.Open();
        return XElement.Load(stream);
    }

    private static string TextOf(XElement element) => string.Concat(element.Descendants(W + "t").Select(t => t.Value));

    private static string? Style(XElement paragraph) => paragraph.Descendants(W + "pStyle").FirstOrDefault()?.Attribute(W + "val")?.Value;
}
