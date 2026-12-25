using System.Globalization;
using System.Net;
using System.Text;
using Markdig;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Switch.Core.Conversion;

/// <summary>Turns text, Markdown and Word documents into a self-contained page ready to print.</summary>
internal static class WebPage
{
    private const long MaxPicture = 30_000_000;

    // The page can't run scripts or load anything: whatever it shows is inside it.
    private const string Head = """
        <!doctype html><html><head><meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; style-src 'unsafe-inline'">
        <style>
        @page { size: PAPER; margin: 20mm }
        body { font: 11pt/1.5 "Segoe UI", sans-serif; color: #1a1a1a; margin: 0; overflow-wrap: anywhere }
        h1, h2, h3, h4, h5, h6 { line-height: 1.25; margin: 1.2em 0 .4em; break-after: avoid }
        body > :first-child { margin-top: 0 }
        p { margin: 0 0 .7em }
        img { max-width: 100% }
        table { border-collapse: collapse; margin: 0 0 1em }
        th, td { border: 1px solid #b8b8b8; padding: .3em .6em; text-align: left; vertical-align: top }
        pre, code { font-family: Consolas, monospace; font-size: .92em }
        pre { white-space: pre-wrap; background: #f4f4f4; padding: .7em .9em }
        pre.plain { background: none; padding: 0; margin: 0; font-size: 10pt; line-height: 1.4; tab-size: 4 }
        blockquote { margin: 0 0 1em; padding-left: 1em; border-left: 3px solid #b8b8b8; color: #444 }
        </style></head><body>
        """;

    private static readonly MarkdownPipeline Markdown = new MarkdownPipelineBuilder()
        .UsePipeTables().UseGridTables().UseTaskLists().UseEmphasisExtras().UseAutoLinks().UseFootnotes().UseYamlFrontMatter()
        .DisableHtml().Build();

    public static string FromText(string text) => Page($"<pre class=\"plain\">{WebUtility.HtmlEncode(text)}</pre>");

    /// <param name="folder">Where the Markdown file is, for the pictures it shows.</param>
    public static string FromMarkdown(string text, string folder)
    {
        var document = Markdig.Markdown.Parse(text, Markdown);
        foreach (var link in document.Descendants<LinkInline>().Where(l => l.IsImage).ToList())
        {
            if (Embed(link.Url, folder) is { } data) link.Url = data;
            else link.Url = "data:,";
        }

        return Page(document.ToHtml(Markdown));
    }

    public static string FromDocx(string path) => Page(new Mammoth.DocumentConverter().ConvertToHtml(path).Value);

    private static string Page(string body) => new StringBuilder(Head).Replace("PAPER", RegionInfo.CurrentRegion.IsMetric ? "A4" : "letter").Append(body).Append("</body></html>").ToString();

    /// <summary>Copies a picture into the page. Only pictures beside or below the document are read.</summary>
    private static string? Embed(string? url, string folder)
    {
        if (string.IsNullOrEmpty(url) || url.Contains(':')) return null;
        try
        {
            var root = Path.GetFullPath(folder + Path.DirectorySeparatorChar);
            var path = Path.GetFullPath(Path.Combine(root, Uri.UnescapeDataString(url)));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MaxPicture) return null;
            var bytes = File.ReadAllBytes(path);
            var type = ImageKinds.FromHeader(bytes) switch
            {
                ImageKind.Png => "png",
                ImageKind.Jpeg => "jpeg",
                ImageKind.Gif => "gif",
                ImageKind.Webp => "webp",
                ImageKind.Bmp => "bmp",
                _ => null,
            };
            return type is null ? null : $"data:image/{type};base64,{Convert.ToBase64String(bytes)}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
