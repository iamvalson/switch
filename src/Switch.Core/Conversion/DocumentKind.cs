namespace Switch.Core.Conversion;

/// <summary>Document types Switch can read.</summary>
public enum DocumentKind
{
    Pdf,
    Docx,
    Doc,
    Rtf,
    Odt,
    PowerPoint,
    Excel,
    Text,
    Markdown,
}

public static class DocumentKinds
{
    private static readonly Dictionary<string, DocumentKind> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = DocumentKind.Pdf,
        [".docx"] = DocumentKind.Docx,
        [".doc"] = DocumentKind.Doc,
        [".rtf"] = DocumentKind.Rtf,
        [".odt"] = DocumentKind.Odt,
        [".pptx"] = DocumentKind.PowerPoint,
        [".ppt"] = DocumentKind.PowerPoint,
        [".xlsx"] = DocumentKind.Excel,
        [".xls"] = DocumentKind.Excel,
        [".txt"] = DocumentKind.Text,
        [".md"] = DocumentKind.Markdown,
        [".markdown"] = DocumentKind.Markdown,
    };

    private static ReadOnlySpan<byte> Zip => "PK\x03\x04"u8;

    private static ReadOnlySpan<byte> OldOffice => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    /// <summary>Guesses the kind from the file name only, without touching the disk.</summary>
    public static DocumentKind? FromPath(string path) =>
        ByExtension.TryGetValue(Path.GetExtension(path), out var kind) ? kind : null;

    /// <summary>
    /// Checks that a file's first bytes fit its extension, so a mislabelled file is never handed to a program
    /// that might guess what else it could be. Throws with a message for the user if they don't.
    /// </summary>
    internal static void Check(string path, DocumentKind kind, ReadOnlySpan<byte> header)
    {
        var modern = Path.GetExtension(path).EndsWith('x') || Path.GetExtension(path).EndsWith('X');
        if (kind is DocumentKind.Docx or DocumentKind.PowerPoint or DocumentKind.Excel && modern && header.StartsWith(OldOffice))
            throw new ConversionException("The document has a password"); // Office wraps encrypted files this way

        var fits = kind switch
        {
            DocumentKind.Pdf => header.IndexOf("%PDF-"u8) >= 0,
            DocumentKind.Docx or DocumentKind.Odt => header.StartsWith(Zip),
            DocumentKind.PowerPoint or DocumentKind.Excel => header.StartsWith(modern ? Zip : OldOffice),
            DocumentKind.Doc => header.StartsWith(OldOffice),
            DocumentKind.Rtf => header.StartsWith("{\\rtf"u8),
            _ => true,
        };
        if (!fits) throw new ConversionException("This isn't a document Switch can read");
    }
}
