using System.Text;
using ImageMagick;
using Switch.Core.Conversion.PdfToWord;

namespace Switch.Core.Conversion;

/// <summary>
/// Converts one document, saving the result next to the original. Uses Microsoft Office when it's
/// installed, because it keeps layouts exact, and built-in engines otherwise.
/// </summary>
public sealed class DocumentConverter(Engines? engines = null)
{
    /// <summary>With more pages than this, pictures go in their own folder instead of flooding the current one.</summary>
    public const int MaxLoosePages = 10;

    private const long MaxFile = 500_000_000;
    private const long MaxText = 20_000_000;
    private const int MaxWorkName = 60;

    private readonly Engines _engines = engines ?? Engines.Installed;

    public ConversionResult Convert(string path, OutputFormat format, CancellationToken cancel = default)
    {
        try
        {
            if (Directory.Exists(path) || DocumentKinds.FromPath(path) is not { } kind)
                return new(path, ConversionStatus.Unsupported, []);
            if (kind == format.Document) return new(path, ConversionStatus.AlreadyInFormat, []);
            if (!OutputFormat.For([path], _engines).Contains(format)) return new(path, ConversionStatus.Unsupported, []);

            using var work = new WorkFolder();
            var copy = Copy(path, kind, work);
            cancel.ThrowIfCancellationRequested();
            return new(path, ConversionStatus.Converted, Write(path, copy, kind, format, work, cancel));
        }
        catch (ConversionException e)
        {
            return ConversionResult.Failed(path, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or MagickException)
        {
            return ConversionResult.Failed(path, ImageConverter.Describe(e));
        }
    }

    /// <summary>
    /// Works on a copy, so Office never leaves lock files next to the original and long paths or a file
    /// that's open elsewhere aren't a problem.
    /// </summary>
    private static string Copy(string path, DocumentKind kind, WorkFolder work)
    {
        using var source = ImageConverter.OpenSource(path);
        if (source.Length == 0) throw new ConversionException("The file is empty");
        if (source.Length > (kind is DocumentKind.Text or DocumentKind.Markdown ? MaxText : MaxFile))
            throw new ConversionException("The file is too large");

        Span<byte> header = stackalloc byte[1024];
        var read = source.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        DocumentKinds.Check(path, kind, header[..read]);
        source.Position = 0;

        // The name can appear in the document itself, in a header for example.
        var name = Path.GetFileNameWithoutExtension(path);
        if (name.Length > MaxWorkName) name = name[..MaxWorkName];
        var copy = work.File(name.TrimEnd(' ', '.') + "_" + Path.GetExtension(path));
        copy = File.Exists(copy) ? work.File("document" + Path.GetExtension(path)) : copy;
        using var target = new FileStream(copy, FileMode.CreateNew, FileAccess.Write);
        source.CopyTo(target);
        return copy;
    }

    private List<string> Write(
        string path, string copy, DocumentKind kind, OutputFormat format, WorkFolder work, CancellationToken cancel)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var name = Path.GetFileNameWithoutExtension(path);

        if (format == OutputFormat.Txt)
        {
            var text = Encoding.UTF8.GetBytes(ToText(copy, kind, work, cancel));
            return [OutputFile.Save(folder, name, format.Extension, s => s.Write(text), cancel)];
        }

        if (format == OutputFormat.Docx && kind == DocumentKind.Pdf)
        {
            using var source = new PdfFile(File.ReadAllBytes(copy));
            return [OutputFile.Save(folder, name, format.Extension, s => PdfToWordConverter.Convert(source, s, cancel), cancel)];
        }

        if (format == OutputFormat.Docx)
        {
            var document = work.File("result.docx");
            OfficeApp.Word(kind is DocumentKind.Text or DocumentKind.Markdown ? ToPage(path, copy, kind, work) : copy, document, format, cancel);
            return [Save(document, folder, name, format, cancel)];
        }

        var pdf = kind == DocumentKind.Pdf ? copy : ToPdf(path, copy, kind, work, cancel);
        return format == OutputFormat.Pdf ? [Save(pdf, folder, name, format, cancel)] : ToPictures(pdf, folder, name, format, cancel);
    }

    private static string Save(string result, string folder, string name, OutputFormat format, CancellationToken cancel)
    {
        using var source = File.OpenRead(result);
        return OutputFile.Save(folder, name, format.Extension, source.CopyTo, cancel);
    }

    private string ToPdf(string path, string copy, DocumentKind kind, WorkFolder work, CancellationToken cancel)
    {
        var pdf = work.File("result.pdf");
        switch (kind)
        {
            case DocumentKind.Excel:
                OfficeApp.ExcelToPdf(copy, pdf, cancel);
                return pdf;
            case DocumentKind.PowerPoint:
                OfficeApp.PowerPointToPdf(copy, pdf, cancel);
                return pdf;
            case DocumentKind.Doc or DocumentKind.Rtf or DocumentKind.Odt:
                OfficeApp.Word(copy, pdf, OutputFormat.Pdf, cancel);
                return pdf;
            case DocumentKind.Docx when _engines.Word:
                try
                {
                    OfficeApp.Word(copy, pdf, OutputFormat.Pdf, cancel);
                    return pdf;
                }
                catch (ConversionException) when (_engines.Edge is not null)
                {
                    // Word can be installed but unusable, for example when it isn't activated.
                    File.Delete(pdf);
                    break;
                }
        }

        var page = ToPage(path, copy, kind, work);
        if (_engines.Edge is { } edge) EdgePrinter.Print(edge, page, pdf, work, cancel);
        else OfficeApp.Word(page, pdf, OutputFormat.Pdf, cancel);
        return pdf;
    }

    /// <summary>Writes the document as a web page and returns its path.</summary>
    private static string ToPage(string path, string copy, DocumentKind kind, WorkFolder work)
    {
        var page = work.File("page.html");
        File.WriteAllText(page, kind switch
        {
            DocumentKind.Text => WebPage.FromText(ReadText(copy)),
            DocumentKind.Markdown => WebPage.FromMarkdown(ReadText(copy), Path.GetDirectoryName(Path.GetFullPath(path))!),
            _ => ReadDocx(() => WebPage.FromDocx(copy)),
        }, Encoding.UTF8);
        return page;
    }

    private static string ToText(string copy, DocumentKind kind, WorkFolder work, CancellationToken cancel)
    {
        if (kind == DocumentKind.Docx)
            return ReadDocx(() => new Mammoth.DocumentConverter().ExtractRawText(copy).Value).Replace("\n\n", "\n").ReplaceLineEndings().TrimEnd();

        if (kind != DocumentKind.Pdf)
        {
            var result = work.File("result.txt");
            OfficeApp.Word(copy, result, OutputFormat.Txt, cancel);
            return File.ReadAllText(result);
        }

        using var pdf = new PdfFile(File.ReadAllBytes(copy));
        var pages = new List<string>(pdf.PageCount);
        for (var i = 0; i < pdf.PageCount; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var text = pdf.Text(i);
            pages.Add(string.IsNullOrWhiteSpace(text) ? PdfToWordConverter.ReadScan(pdf, i, cancel) : text);
        }

        return pages.All(string.IsNullOrWhiteSpace)
            ? throw new ConversionException(TextRecognizer.Available || !HasScans() ? "This PDF has no text, only pictures" : TextRecognizer.Missing)
            : string.Join(Environment.NewLine + Environment.NewLine, pages);

        bool HasScans() => Enumerable.Range(0, pdf.PageCount).Any(i => ScanReader.Suits(pdf.Content(i)));
    }

    private static List<string> ToPictures(string path, string folder, string name, OutputFormat format, CancellationToken cancel)
    {
        using var pdf = new PdfFile(File.ReadAllBytes(path));
        if (pdf.PageCount == 0) throw new ConversionException("The document has no pages");
        if (pdf.PageCount > MaxLoosePages) folder = NewFolder(folder, name);

        var digits = pdf.PageCount.ToString().Length;
        var outputs = new List<string>(pdf.PageCount);
        for (var i = 0; i < pdf.PageCount; i++)
        {
            cancel.ThrowIfCancellationRequested();
            using var page = pdf.Render(i);
            var pageName = pdf.PageCount == 1 ? name : $"{name} - page {(i + 1).ToString().PadLeft(digits, '0')}";
            outputs.Add(OutputFile.Save(folder, pageName, format.Extension, s => ImageConverter.WriteImage(page, format, s), cancel));
        }

        return outputs;
    }

    private static string NewFolder(string parent, string name)
    {
        for (var n = 1; ; n++)
        {
            var folder = Path.Combine(parent, OutputFile.Name(name, n, " - pages"));
            if (Path.Exists(folder)) continue;
            Directory.CreateDirectory(folder);
            return folder;
        }
    }

    /// <summary>Reads UTF-8 or UTF-16, and falls back to the old Windows encoding for older files.</summary>
    private static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
        string text;
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes), strict, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            text = CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(bytes);
        }

        return text.Contains('\0') ? throw new ConversionException("This isn't a text file") : text;
    }

    private static string ReadDocx(Func<string> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is not (OutOfMemoryException or UnauthorizedAccessException))
        {
            // The library reports broken files with many kinds of exception.
            throw new ConversionException("The document is damaged", e);
        }
    }
}
