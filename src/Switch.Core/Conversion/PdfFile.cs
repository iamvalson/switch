using System.Runtime.InteropServices;
using System.Text;
using ImageMagick;

namespace Switch.Core.Conversion;

/// <summary>Reads PDF pages as pictures or text with PDFium, the engine Chrome uses.</summary>
internal sealed unsafe partial class PdfFile : IDisposable
{
    private const string Library = "pdfium";
    private const int PasswordError = 4;
    private const int ShowAnnotations = 1;
    private const double Dpi = 200;
    private const double MaxSide = 10_000;
    private const double MaxPagePixels = 50_000_000;

    // PDFium can only do one thing at a time.
    private static readonly Lock Gate = new();
    private static bool _ready;

    private readonly void* _data;
    private readonly byte* _formInfo;
    private nint _document;
    private nint _form;

    public PdfFile(ReadOnlySpan<byte> data)
    {
        lock (Gate)
        {
            if (!_ready) InitLibrary();
            _ready = true;
            // PDFium reads from this memory for as long as the document is open.
            _data = NativeMemory.Alloc((nuint)data.Length);
            data.CopyTo(new Span<byte>(_data, data.Length));
            _document = LoadDocument(_data, (nuint)data.Length, null);
            if (_document == 0)
            {
                var error = GetLastError();
                NativeMemory.Free(_data);
                throw new ConversionException(error == PasswordError ? "The PDF has a password" : "The PDF is damaged");
            }

            // Without this, what people typed into a form would be missing from the picture.
            _formInfo = (byte*)NativeMemory.AllocZeroed(512);
            *(int*)_formInfo = 1; // structure version
            _form = InitForm(_document, _formInfo);
            PageCount = GetPageCount(_document);
        }
    }

    public int PageCount { get; }

    /// <summary>Draws a page on white, at 200 DPI unless that would make a gigantic picture.</summary>
    public MagickImage Render(int index)
    {
        byte[] pixels;
        int width, height;
        double scale;
        lock (Gate)
        {
            var page = Open(index);
            try
            {
                double w = GetPageWidth(page), h = GetPageHeight(page);
                if (!(w > 0 && h > 0)) throw new ConversionException("The PDF is damaged");
                scale = Math.Min(Dpi / 72, Math.Min(MaxSide / Math.Max(w, h), Math.Sqrt(MaxPagePixels / (w * h))));
                width = Math.Max(1, (int)Math.Round(w * scale));
                height = Math.Max(1, (int)Math.Round(h * scale));
                pixels = GC.AllocateUninitializedArray<byte>(width * height * 4);
                pixels.AsSpan().Fill(255);
                fixed (byte* p = pixels)
                {
                    var bitmap = CreateBitmap(width, height, 3, p, width * 4); // 3 = BGRx
                    if (bitmap == 0) throw new ConversionException("The page is too large");
                    RenderPage(bitmap, page, 0, 0, width, height, 0, ShowAnnotations);
                    if (_form != 0) DrawForm(_form, bitmap, page, 0, 0, width, height, 0, ShowAnnotations);
                    DestroyBitmap(bitmap);
                }
            }
            finally
            {
                ClosePage(page);
            }
        }

        var image = new MagickImage(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.BGRA));
        image.Alpha(AlphaAction.Off);
        image.Density = new Density(Math.Round(scale * 72), DensityUnit.PixelsPerInch);
        return image;
    }

    public string Text(int index)
    {
        lock (Gate)
        {
            var page = Open(index);
            var text = LoadText(page);
            try
            {
                var count = text == 0 ? 0 : CountChars(text);
                if (count <= 0) return "";
                var buffer = new char[count + 1];
                fixed (char* p = buffer)
                {
                    var written = GetText(text, 0, count, p);
                    return Clean(new ReadOnlySpan<char>(p, Math.Max(0, written - 1)));
                }
            }
            finally
            {
                if (text != 0) CloseText(text);
                ClosePage(page);
            }
        }
    }

    /// <summary>Drops the control characters PDFium uses, such as the mark for a word split across lines.</summary>
    private static string Clean(ReadOnlySpan<char> text)
    {
        var clean = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\uFFFE' or '\u0002') clean.Append('-');
            else if (c is '\n' or '\r' or '\t' || !char.IsControl(c)) clean.Append(c);
        }

        return clean.ToString().Trim('\r', '\n');
    }

    private nint Open(int index)
    {
        ObjectDisposedException.ThrowIf(_document == 0, this);
        var page = LoadPage(_document, index);
        return page != 0 ? page : throw new ConversionException($"Page {index + 1} is damaged");
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_document == 0) return;
            if (_form != 0) ExitForm(_form);
            CloseDocument(_document);
            (_document, _form) = (0, 0);
            NativeMemory.Free(_formInfo);
            NativeMemory.Free(_data);
        }
    }

    [LibraryImport(Library, EntryPoint = "FPDF_InitLibrary")]
    private static partial void InitLibrary();

    [LibraryImport(Library, EntryPoint = "FPDF_GetLastError")]
    private static partial uint GetLastError();

    [LibraryImport(Library, EntryPoint = "FPDF_LoadMemDocument64")]
    private static partial nint LoadDocument(void* data, nuint size, byte* password);

    [LibraryImport(Library, EntryPoint = "FPDF_CloseDocument")]
    private static partial void CloseDocument(nint document);

    [LibraryImport(Library, EntryPoint = "FPDF_GetPageCount")]
    private static partial int GetPageCount(nint document);

    [LibraryImport(Library, EntryPoint = "FPDFDOC_InitFormFillEnvironment")]
    private static partial nint InitForm(nint document, void* info);

    [LibraryImport(Library, EntryPoint = "FPDFDOC_ExitFormFillEnvironment")]
    private static partial void ExitForm(nint form);

    [LibraryImport(Library, EntryPoint = "FPDF_FFLDraw")]
    private static partial void DrawForm(nint form, nint bitmap, nint page, int x, int y, int width, int height, int rotate, int flags);

    [LibraryImport(Library, EntryPoint = "FPDF_LoadPage")]
    private static partial nint LoadPage(nint document, int index);

    [LibraryImport(Library, EntryPoint = "FPDF_ClosePage")]
    private static partial void ClosePage(nint page);

    [LibraryImport(Library, EntryPoint = "FPDF_GetPageWidthF")]
    private static partial float GetPageWidth(nint page);

    [LibraryImport(Library, EntryPoint = "FPDF_GetPageHeightF")]
    private static partial float GetPageHeight(nint page);

    [LibraryImport(Library, EntryPoint = "FPDFBitmap_CreateEx")]
    private static partial nint CreateBitmap(int width, int height, int format, void* pixels, int stride);

    [LibraryImport(Library, EntryPoint = "FPDFBitmap_Destroy")]
    private static partial void DestroyBitmap(nint bitmap);

    [LibraryImport(Library, EntryPoint = "FPDF_RenderPageBitmap")]
    private static partial void RenderPage(nint bitmap, nint page, int x, int y, int width, int height, int rotate, int flags);

    [LibraryImport(Library, EntryPoint = "FPDFText_LoadPage")]
    private static partial nint LoadText(nint page);

    [LibraryImport(Library, EntryPoint = "FPDFText_ClosePage")]
    private static partial void CloseText(nint text);

    [LibraryImport(Library, EntryPoint = "FPDFText_CountChars")]
    private static partial int CountChars(nint text);

    [LibraryImport(Library, EntryPoint = "FPDFText_GetText")]
    private static partial int GetText(nint text, int start, int count, char* result);
}
