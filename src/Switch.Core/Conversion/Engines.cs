using Microsoft.Win32;

namespace Switch.Core.Conversion;

/// <summary>Programs on this PC that can help convert documents.</summary>
/// <param name="Edge">Path of Microsoft Edge, which lays out pages when Word can't. Null if it was removed.</param>
public sealed record Engines(bool Word, bool PowerPoint, bool Excel, string? Edge)
{
    private static readonly Lazy<Engines> Found = new(Find);

    public static Engines Installed => Found.Value;

    /// <summary>True when text can be laid out on pages.</summary>
    public bool Layout => Word || Edge is not null;

    /// <summary>The app this PC would need before Switch could convert the file, or null if that isn't the problem.</summary>
    public string? Missing(string path) => DocumentKinds.FromPath(path) switch
    {
        DocumentKind.Doc or DocumentKind.Rtf or DocumentKind.Odt when !Word => "Microsoft Word",
        DocumentKind.PowerPoint when !PowerPoint => "Microsoft PowerPoint",
        DocumentKind.Excel when !Excel => "Microsoft Excel",
        DocumentKind.Text or DocumentKind.Markdown when !Layout => "Microsoft Edge",
        _ => null,
    };

    private static Engines Find() => new(
        Registered("Word.Application"), Registered("PowerPoint.Application"), Registered("Excel.Application"), FindEdge());

    private static bool Registered(string program)
    {
        using var key = Registry.ClassesRoot.OpenSubKey(program + @"\CLSID");
        return key is not null;
    }

    private static string? FindEdge()
    {
        const string AppPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe";
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            using var key = root.OpenSubKey(AppPath);
            if (key?.GetValue(null) is string path && File.Exists(path)) return path;
        }

        return null;
    }
}
