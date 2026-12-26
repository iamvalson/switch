using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Switch.Core.Conversion.PdfToWord;

/// <summary>Finds the installed font that fits a font in a PDF best, and measures text with it.</summary>
internal static unsafe partial class Fonts
{
    public const string Serif = "Times New Roman";
    public const string Sans = "Arial";
    public const string Mono = "Courier New";

    private const int Em = 1000;

    private static readonly Lazy<Dictionary<string, string>> Installed = new(FindInstalled);
    private static readonly ConcurrentDictionary<(string, bool, bool), Metrics> Measured = new();
    private static readonly ConcurrentDictionary<(string, bool, bool), Found> Matches = new();

    /// <summary>Common fonts that Windows doesn't have, with the Windows font made to the same measurements.</summary>
    private static readonly (string Start, string Font)[] Twins =
    [
        ("times", Serif), ("liberationserif", Serif), ("tinos", Serif), ("nimbusrom", Serif), ("termes", Serif), ("texgyretermes", Serif),
        ("cmr", Serif), ("cmb", Serif), ("cmti", Serif), ("cmsl", Serif), ("cmcsc", Serif), ("cmmi", Serif), ("lmroman", Serif), ("sfrm", Serif),
        ("helvetica", Sans), ("liberationsans", Sans), ("arimo", Sans), ("nimbussan", Sans), ("cmss", Sans), ("lmsans", Sans), ("arial", Sans),
        ("couriernew", Mono), ("courier", Mono), ("liberationmono", Mono), ("cousine", Mono), ("nimbusmon", Mono), ("cmtt", Mono), ("lmmono", Mono),
        ("carlito", "Calibri"), ("caladea", "Cambria"), ("symbol", Serif), ("wingdings", Sans),
    ];

    /// <param name="Exact">False when the text will come out wider or narrower than in the PDF.</param>
    public sealed record Found(string Font, bool Bold, bool Italic, bool Exact);

    private sealed record Metrics(int[] Widths, double LineHeight, double Ascent);

    public static Found Match(string pdfName, bool serif, bool fixedWidth) => Matches.GetOrAdd((pdfName, serif, fixedWidth), key =>
    {
        var name = Subset().Replace(key.Item1, "");
        var italic = Slanted().IsMatch(name);
        var bold = Heavy().IsMatch(name);
        var all = Squash(name);
        if (Installed.Value.TryGetValue(all, out var font)) return new(font, false, false, true); // such as Segoe UI Semibold

        var family = Squash(StyleWords().Replace(name, ""));
        var upright = Squash(Slanted().Replace(name, ""));
        if (Installed.Value.TryGetValue(upright, out font)) return new(font, false, italic, true);
        if (Installed.Value.TryGetValue(family, out font)) return new(font, bold, italic, true);
        foreach (var (start, twin) in Twins)
        {
            if (family.StartsWith(start, StringComparison.Ordinal))
                return new(twin, bold || all.StartsWith("cmb", StringComparison.Ordinal), italic || all.StartsWith("cmti", StringComparison.Ordinal),
                    !start.StartsWith("cm", StringComparison.Ordinal) && !start.StartsWith("lm", StringComparison.Ordinal) && !family.Contains("narrow"));
        }

        return new(key.Item3 ? Mono : key.Item2 ? Serif : Sans, bold, italic, false);
    });

    /// <summary>The meaning of a character in the Symbol or Wingdings fonts, or 0 if this is another font.</summary>
    public static uint Symbol(string pdfName, uint code)
    {
        const string Upper = "ΑΒΧΔΕΦΓΗΙϑΚΛΜΝΟΠΘΡΣΤΥςΩΞΨΖ", Lower = "αβχδεφγηιϕκλμνοπθρστυϖωξψζ";
        var low = code & 0xFF;
        if (code > 0xFF && code is < 0xF000 or > 0xF0FF) return 0;
        if (pdfName.Contains("Wingdings", StringComparison.OrdinalIgnoreCase))
        {
            return low switch
            {
                0x6C or 0x9F => '•',
                0x6E or 0xA7 => '▪',
                0x6F or 0x71 or 0x72 or 0xA8 => '☐',
                0x76 => '❖',
                0xD8 => '➢',
                0xFC => '✓',
                0xFB => '✗',
                0xFE => '☑',
                0xE0 or 0xE8 => '→',
                0xA1 => '○',
                0x75 => '◆',
                _ => '▪',
            };
        }

        if (!pdfName.Contains("Symbol", StringComparison.OrdinalIgnoreCase) || pdfName.Contains("Segoe", StringComparison.OrdinalIgnoreCase)) return 0;
        return low switch
        {
            0xB7 => '•',
            >= 'A' and <= 'Z' => Upper[(int)low - 'A'],
            >= 'a' and <= 'z' => Lower[(int)low - 'a'],
            0xB3 => '≥',
            0xA3 => '≤',
            0xB9 => '≠',
            0xB4 => '×',
            0xB1 => '±',
            0xAE => '→',
            0xA5 => '∞',
            0xB6 => '∂',
            0xD6 => '√',
            0xE5 => '∑',
            < 0x80 => low,
            _ => '•',
        };
    }

    /// <summary>How wide the text is, as a multiple of the font size.</summary>
    public static double Width(string font, bool bold, bool italic, string text)
    {
        var widths = Measure(font, bold, italic).Widths;
        double sum = 0;
        foreach (var c in text) sum += c < widths.Length ? widths[c] : Em / 2;
        return sum / Em;
    }

    /// <summary>The height of a normal line, as a multiple of the font size.</summary>
    public static double LineHeight(string font) => Measure(font, false, false).LineHeight;

    /// <summary>How far a line reaches above the letters' baseline, as a multiple of the font size.</summary>
    public static double Ascent(string font) => Measure(font, false, false).Ascent;

    private static string Squash(string name) => string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static Metrics Measure(string font, bool bold, bool italic) => Measured.GetOrAdd((font, bold, italic), key =>
    {
        const int Characters = 0x2200;
        var dc = CreateCompatibleDC(0);
        var handle = CreateFont(-Em, 0, 0, 0, key.Item2 ? 700 : 400, key.Item3 ? 1u : 0, 0, 0, 1, 0, 0, 0, 0, key.Item1);
        var before = SelectObject(dc, handle);
        try
        {
            var widths = new int[Characters];
            fixed (int* p = widths) GetCharWidth(dc, 0, Characters - 1, p);
            var metrics = stackalloc int[20];
            GetTextMetrics(dc, metrics); // height, ascent, descent, internal leading, external leading
            return new Metrics(widths, metrics[0] > 0 ? (double)(metrics[0] + metrics[4]) / Em : 1.17, metrics[1] > 0 ? (double)metrics[1] / Em : 0.9);
        }
        finally
        {
            SelectObject(dc, before);
            DeleteObject(handle);
            DeleteDC(dc);
        }
    });

    private static Dictionary<string, string> FindInstalled()
    {
        var names = new List<string>();
        var handle = GCHandle.Alloc(names);
        var dc = CreateCompatibleDC(0);
        try
        {
            var any = stackalloc byte[92]; // LOGFONTW
            new Span<byte>(any, 92).Clear();
            any[23] = 1; // every character set
            EnumFontFamilies(dc, any, &Add, GCHandle.ToIntPtr(handle), 0);
        }
        finally
        {
            DeleteDC(dc);
            handle.Free();
        }

        var fonts = new Dictionary<string, string>();
        foreach (var name in names.Where(n => n.Length > 0 && n[0] != '@')) fonts.TryAdd(Squash(name), name);
        return fonts;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Add(byte* font, void* metrics, uint type, nint state)
    {
        ((List<string>)GCHandle.FromIntPtr(state).Target!).Add(new string((char*)(font + 28)));
        return 1;
    }

    [GeneratedRegex("^[A-Z]{6}\\+")]
    private static partial Regex Subset();

    [GeneratedRegex("Italic|Oblique|(?<=[-,])It$", RegexOptions.IgnoreCase)]
    private static partial Regex Slanted();

    [GeneratedRegex("Bold|Black|Heavy|Demi|(?<=[-,])Bd|Medi$", RegexOptions.IgnoreCase)]
    private static partial Regex Heavy();

    [GeneratedRegex("PS(?=MT|-|,|$)|MT$|Semi|Demi|Extra|Ultra|Bold|Black|Heavy|Italic|Oblique|Regular|Roman$|Normal|Book$|Medium|Light|Thin|(?<=[-,])(It|Bd|Regu|Medi)$", RegexOptions.IgnoreCase)]
    private static partial Regex StyleWords();

    [LibraryImport("gdi32")]
    private static partial nint CreateCompatibleDC(nint dc);

    [LibraryImport("gdi32")]
    private static partial int DeleteDC(nint dc);

    [LibraryImport("gdi32")]
    private static partial nint SelectObject(nint dc, nint item);

    [LibraryImport("gdi32")]
    private static partial int DeleteObject(nint item);

    [LibraryImport("gdi32", EntryPoint = "CreateFontW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFont(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline,
        uint strike, uint charset, uint precision, uint clip, uint quality, uint pitch, string face);

    [LibraryImport("gdi32", EntryPoint = "GetCharWidth32W")]
    private static partial int GetCharWidth(nint dc, uint first, uint last, int* widths);

    [LibraryImport("gdi32", EntryPoint = "GetTextMetricsW")]
    private static partial int GetTextMetrics(nint dc, int* metrics);

    [LibraryImport("gdi32", EntryPoint = "EnumFontFamiliesExW")]
    private static partial int EnumFontFamilies(nint dc, byte* font, delegate* unmanaged[Stdcall]<byte*, void*, uint, nint, int> each, nint state, uint flags);
}
