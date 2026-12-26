using System.Diagnostics;
using System.Text;
using ImageMagick;
using Switch.Core.Conversion;

namespace Switch.Core.Tests;

/// <summary>Conversions that work on any PC, without Microsoft Office.</summary>
public sealed class DocumentConverterTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly DocumentConverter _converter = new(new Engines(false, false, false, Engines.Installed.Edge));

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void Pdf_pages_become_pictures()
    {
        var result = Convert(Write("report.pdf", Samples.Pdf("First", "Second")), OutputFormat.Png);
        Assert.Equal(["report - page 1.png", "report - page 2.png"], Names(result));
        using var page = new MagickImage(result.Outputs[0]);
        Assert.Equal((1000u, 500u), (page.Width, page.Height)); // 5 x 2.5 inches at 200 DPI
        Assert.False(page.HasAlpha);
        Assert.True(IsWhite(page, 5, 5));
        Assert.True(HasInk(page));
        Assert.Equal(200, page.Density.ChangeUnits(DensityUnit.PixelsPerInch).X, 0.5);
    }

    [Fact]
    public void One_page_keeps_the_plain_name() =>
        Assert.Equal(["report.jpg"], Names(Convert(Write("report.pdf", Samples.Pdf("Only")), OutputFormat.Jpg)));

    [Fact]
    public void Long_pdfs_get_their_own_folder()
    {
        var source = Write("book.pdf", Samples.Pdf([.. Enumerable.Range(1, 12).Select(i => $"Page {i}")]));
        var first = Convert(source, OutputFormat.Jpg);
        Assert.Equal(12, first.Outputs.Count);
        Assert.Equal(_folder.File(@"book - pages\book - page 01.jpg"), first.Outputs[0]);
        Assert.Equal(_folder.File(@"book (2) - pages\book - page 12.jpg"), Convert(source, OutputFormat.Jpg).Outputs[^1]);
        Assert.Equal(["book.pdf"], _folder.Names());
    }

    [Fact]
    public void Pdf_text_is_extracted()
    {
        var result = Convert(Write("report.pdf", Samples.Pdf("Hello there", "Second page")), OutputFormat.Txt);
        Assert.Equal("Hello there\r\n\r\nSecond page", File.ReadAllText(result.Outputs[0]));
    }

    [Fact]
    public void Problem_pdfs_say_what_is_wrong()
    {
        Fails(Write("scan.pdf", Samples.Pdf("")), OutputFormat.Txt, "This PDF has no text, only pictures");
        Fails(Write("locked.pdf", Samples.ProtectedPdf()), OutputFormat.Png, "The PDF has a password");
        Fails(Write("cut.pdf", "%PDF-1.7 and nothing else"u8.ToArray()), OutputFormat.Png, "The PDF is damaged");
        Fails(Write("fake.pdf", "plain text"u8.ToArray()), OutputFormat.Png, "This isn't a document Switch can read");
        Fails(Write("empty.pdf", []), OutputFormat.Png, "The file is empty");
        Fails(_folder.File("gone.pdf"), OutputFormat.Png, "The file is no longer there");
        Assert.All(_folder.Names(), n => Assert.EndsWith(".pdf", n));
    }

    [Fact]
    public void Word_documents_become_pdf_text_and_pictures_without_word()
    {
        NeedsEdge();
        var body = "<w:p><w:pPr><w:pStyle w:val=\"Heading1\"/></w:pPr><w:r><w:t>Quarterly report</w:t></w:r></w:p>" +
            Samples.Paragraph("Price: ₦5,000 – café &amp; &lt;b&gt;tags&lt;/b&gt;");
        var source = Write("Ọ̀rọ̀ report.docx", Samples.Docx(body));

        var pdf = Convert(source, OutputFormat.Pdf);
        Assert.Equal(["Ọ̀rọ̀ report.pdf"], Names(pdf));
        var text = File.ReadAllText(Convert(pdf.Outputs[0], OutputFormat.Txt).Outputs[0]);
        Assert.Contains("Quarterly report", text);
        Assert.Contains("₦5,000 – café & <b>tags</b>", text);

        Assert.Equal("Quarterly report\r\nPrice: ₦5,000 – café & <b>tags</b>", File.ReadAllText(Convert(source, OutputFormat.Txt).Outputs[0]));
        using var picture = new MagickImage(Convert(source, OutputFormat.Png).Outputs[0]);
        Assert.True(HasInk(picture));
    }

    [Fact]
    public void Problem_word_documents_say_what_is_wrong()
    {
        Fails(Write("broken.docx", [.. "PK\x03\x04"u8, 1, 2, 3, 4, 5, 6, 7, 8]), OutputFormat.Txt, "The document is damaged");
        Fails(Write("old.docx", [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0]), OutputFormat.Txt, "The document has a password");
        Fails(Write("renamed.docx", "MZ this is really a program"u8.ToArray()), OutputFormat.Txt, "This isn't a document Switch can read");
        Assert.Equal(3, _folder.Names().Length);
    }

    [Fact]
    public void Markdown_becomes_pdf_with_its_pictures_and_nothing_from_outside()
    {
        NeedsEdge();
        using (var red = new MagickImage(MagickColors.Red, 200, 100)) red.Write(_folder.File("my pic.png"));
        var source = Write("notes.md", Encoding.UTF8.GetBytes(
            "# Title\n\nSome **bold** text.\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n![pic](my%20pic.png)\n\n" +
            "![x](https://example.com/x.png)\n\n<script>document.write('ran')</script>"));

        var pdf = Convert(source, OutputFormat.Pdf).Outputs[0];
        var text = File.ReadAllText(Convert(pdf, OutputFormat.Txt).Outputs[0]);
        Assert.Contains("Some bold text.", text);
        Assert.Contains("<script>", text); // shown as text, never run
        using var page = new MagickImage(Convert(pdf, OutputFormat.Png).Outputs[0]);
        Assert.True(Any(page, (r, g, b) => r > 240 && g < 20 && b < 20), "the picture is missing");
    }

    [Fact]
    public void Markdown_cannot_pull_in_files_from_elsewhere()
    {
        using (var red = new MagickImage(MagickColors.Red, 20, 10)) red.Write(_folder.File("private.png"));
        var inner = Directory.CreateDirectory(_folder.File("inner")).FullName;
        foreach (var url in new[] { "../private.png", _folder.File("private.png").Replace('\\', '/'), "//server/share/a.png", "%2e%2e/private.png" })
            Assert.DoesNotContain("base64", WebPage.FromMarkdown($"![x]({url})", inner));
        Assert.Contains("base64", WebPage.FromMarkdown("![x](private.png)", _folder.Path));
    }

    [Fact]
    public void Text_files_keep_their_characters_and_lines()
    {
        NeedsEdge();
        Assert.Contains("naïve ₦ <b>", TextThroughPdf("utf8.txt", Encoding.UTF8.GetBytes("naïve ₦ <b>\n\nnext")));
        Assert.Contains("naïve", TextThroughPdf("utf16.txt", [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes("naïve")]));
        Assert.Contains("naïve €", TextThroughPdf("old.txt", [(byte)'n', (byte)'a', 0xEF, (byte)'v', (byte)'e', (byte)' ', 0x80]));
        Fails(Write("binary.txt", [1, 0, 2, 0, 0, 0]), OutputFormat.Pdf, "This isn't a text file");
    }

    [Fact]
    public void Originals_stay_untouched_and_names_are_never_reused()
    {
        var bytes = Samples.Pdf("Hello");
        var source = Write("a.pdf", bytes);
        Write("a.txt", "mine"u8.ToArray());
        using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.Equal(["a (2).txt"], Names(Convert(source, OutputFormat.Txt)));
        Assert.Equal(bytes, File.ReadAllBytes(source));
        Assert.Equal("mine", File.ReadAllText(_folder.File("a.txt")));
        Assert.Equal(["a (2).txt", "a.pdf", "a.txt"], _folder.Names());
    }

    [Fact]
    public void Cancelling_leaves_nothing_behind()
    {
        var source = Write("a.pdf", Samples.Pdf("Hello"));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => _converter.Convert(source, OutputFormat.Png, cancel.Token));
        Assert.Equal(["a.pdf"], _folder.Names());
    }

    [Fact]
    public void Formats_this_pc_cannot_make_are_skipped() =>
        Assert.Equal(ConversionStatus.Unsupported, _converter.Convert(Write("a.rtf", "{\\rtf1 hi}"u8.ToArray()), OutputFormat.Pdf).Status);

    private string TextThroughPdf(string name, byte[] content)
    {
        var pdf = Convert(Write(name, content), OutputFormat.Pdf).Outputs[0];
        return File.ReadAllText(Convert(pdf, OutputFormat.Txt).Outputs[0]);
    }

    private static void NeedsEdge() => Assert.SkipWhen(Engines.Installed.Edge is null, "Microsoft Edge isn't installed");

    private string Write(string name, byte[] content)
    {
        File.WriteAllBytes(_folder.File(name), content);
        return _folder.File(name);
    }

    private ConversionResult Convert(string path, OutputFormat format)
    {
        var result = _converter.Convert(path, format);
        Assert.Null(result.Error);
        Assert.Equal(ConversionStatus.Converted, result.Status);
        return result;
    }

    private void Fails(string path, OutputFormat format, string message) =>
        Assert.Equal(message, _converter.Convert(path, format).Error);

    private static string[] Names(ConversionResult result) => [.. result.Outputs.Select(o => Path.GetFileName(o))];

    private static bool IsWhite(MagickImage image, int x, int y) => image.GetPixels().GetPixel(x, y).ToColor()! is { R: 255, G: 255, B: 255 };

    private static bool HasInk(MagickImage image) => Any(image, (r, g, b) => r < 90 && g < 90 && b < 90);

    private static bool Any(MagickImage image, Func<byte, byte, byte, bool> match)
    {
        var pixels = image.GetPixels().ToByteArray(PixelMapping.RGB)!;
        for (var i = 0; i < pixels.Length; i += 3)
        {
            if (match(pixels[i], pixels[i + 1], pixels[i + 2])) return true;
        }

        return false;
    }
}

/// <summary>Conversions done by Microsoft Office. Skipped on PCs without it, such as GitHub's.</summary>
public sealed class OfficeTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly DocumentConverter _converter = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void Word_converts_documents()
    {
        Needs(Engines.Installed.Word, "Word");
        var before = Process.GetProcessesByName("WINWORD").Length;
        var rtf = Write("letter.rtf", @"{\rtf1\ansi Dear reader\par Goodbye}"u8.ToArray());
        Assert.Contains("Dear reader", PdfText(rtf));
        Assert.StartsWith("Dear reader", File.ReadAllText(Convert(rtf, OutputFormat.Txt)));
        var docx = Convert(rtf, OutputFormat.Docx);
        Assert.Contains("Goodbye", PdfText(docx));
        NothingLeft("WINWORD", before);
    }

    [Fact]
    public void Password_protected_word_files_fail_instead_of_waiting_for_a_password()
    {
        Needs(Engines.Installed.Word, "Word");
        var before = Process.GetProcessesByName("WINWORD").Length;
        var file = _folder.File("locked.doc");
        MakeLockedDoc(file);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Assert.Equal("The document has a password", _converter.Convert(file, OutputFormat.Pdf).Error);
        Assert.Equal(["locked.doc"], _folder.Names());
        NothingLeft("WINWORD", before);
    }

    [Fact]
    public void Office_is_stopped_when_it_gets_stuck()
    {
        Needs(Engines.Installed.Word, "Word");
        var before = Process.GetProcessesByName("WINWORD").Length;
        var normal = OfficeApp.Limit;
        OfficeApp.Limit = TimeSpan.FromSeconds(1.5);
        try
        {
            Assert.Equal("Word took too long", _converter.Convert(Write("a.rtf", @"{\rtf1 hi}"u8.ToArray()), OutputFormat.Pdf).Error);
        }
        finally
        {
            OfficeApp.Limit = normal;
        }

        Assert.Equal(["a.rtf"], _folder.Names());
        NothingLeft("WINWORD", before);
    }

    [Fact]
    public void Word_opens_documents_made_from_pdfs()
    {
        Needs(Engines.Installed.Word, "Word");
        var before = Process.GetProcessesByName("WINWORD").Length;
        var docx = Convert(Write("report.pdf", PdfToWordTests.Report()), OutputFormat.Docx);
        var text = PdfText(docx);
        Assert.Contains("Yearly report", text);
        Assert.Contains("Lagos", text);
        Assert.Contains("Page 2", text);
        NothingLeft("WINWORD", before);
    }

    [Fact]
    public void Word_saves_markdown_as_docx()
    {
        Needs(Engines.Installed.Word, "Word");
        var docx = Convert(Write("notes.md", "# Title\n\nSome **bold** text"u8.ToArray()), OutputFormat.Docx);
        Assert.Contains("Some bold text", new Mammoth.DocumentConverter().ExtractRawText(docx).Value);
        Assert.Contains("<h1>", new Mammoth.DocumentConverter().ConvertToHtml(docx).Value);
    }

    [Fact]
    public void Excel_converts_spreadsheets()
    {
        Needs(Engines.Installed.Excel, "Excel");
        var before = Process.GetProcessesByName("EXCEL").Length;
        var row = """<row r="1"><c r="A1" t="inlineStr"><is><t>Total sales</t></is></c><c r="B1"><v>42</v></c></row>""";
        Assert.Contains("Total sales", PdfText(Write("sales.xlsx", Samples.Xlsx(row))));
        Assert.Equal("The spreadsheet is empty", _converter.Convert(Write("blank.xlsx", Samples.Xlsx("")), OutputFormat.Pdf).Error);
        NothingLeft("EXCEL", before);
    }

    [Fact]
    public void PowerPoint_converts_presentations()
    {
        Needs(Engines.Installed.PowerPoint, "PowerPoint");
        var before = Process.GetProcessesByName("POWERPNT").Length;
        var file = _folder.File("deck.pptx");
        MakeDeck(file, "Big idea", quit: before == 0);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        NothingLeft("POWERPNT", before);

        Assert.Contains("Big idea", PdfText(file));
        NothingLeft("POWERPNT", before);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void MakeDeck(string file, string title, bool quit)
    {
        dynamic app = Activator.CreateInstance(Type.GetTypeFromProgID("PowerPoint.Application")!)!;
        var deck = app.Presentations.Add(0);
        deck.Slides.Add(1, 1).Shapes[1].TextFrame.TextRange.Text = title;
        deck.SaveAs(file);
        deck.Close();
        if (quit) app.Quit();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void MakeLockedDoc(string file)
    {
        dynamic app = Activator.CreateInstance(Type.GetTypeFromProgID("Word.Application")!)!;
        app.DisplayAlerts = 0;
        var document = app.Documents.Add();
        document.Content.Text = "secret";
        document.SaveAs2(FileName: file, FileFormat: 0, Password: "abc", AddToRecentFiles: false);
        document.Close(0);
        app.Quit();
    }

    private static void Needs(bool installed, string app) => Assert.SkipUnless(installed, $"Microsoft {app} isn't installed");

    private static void NothingLeft(string process, int before)
    {
        for (var i = 0; i < 100 && Process.GetProcessesByName(process).Length > before; i++) Thread.Sleep(100);
        Assert.Equal(before, Process.GetProcessesByName(process).Length);
    }

    private string Write(string name, byte[] content)
    {
        File.WriteAllBytes(_folder.File(name), content);
        return _folder.File(name);
    }

    private string PdfText(string path) => File.ReadAllText(Convert(Convert(path, OutputFormat.Pdf), OutputFormat.Txt));

    private string Convert(string path, OutputFormat format)
    {
        var result = _converter.Convert(path, format);
        Assert.Null(result.Error);
        return Assert.Single(result.Outputs);
    }
}
