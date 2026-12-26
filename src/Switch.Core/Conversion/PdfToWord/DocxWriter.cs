using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Switch.Core.Conversion.PdfToWord;

/// <summary>Writes a document in Word's format, which is a zip file with XML in it.</summary>
internal sealed class DocxWriter
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Pic = "http://schemas.openxmlformats.org/drawingml/2006/picture";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Types = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string RelType = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
    private const string WordType = "application/vnd.openxmlformats-officedocument.wordprocessingml.";

    /// <summary>Room left at the bottom of pages, so a slightly taller line doesn't push the last one to a new page.</summary>
    private const double Slack = 10;
    private const double MaxPage = 1584; // 22 inches, the most Word allows

    private readonly Document _document;
    private readonly Func<PageContent, Picture, byte[]> _draw;
    private readonly ZipArchive _zip;
    private readonly List<(string Path, string Type)> _parts = [];
    private readonly Dictionary<string, string> _media = [];
    private int _drawings;
    private double _headerAt = 20;
    private double _footerAt = 20;

    // The part being written: the body, a header or a footer.
    private Part _part = new("document");
    private List<Picture> _floating = [];
    private PageContent _page = null!;

    private sealed class Part(string name)
    {
        public string Name { get; } = name;
        public List<XElement> Relations { get; } = [];
        public Dictionary<string, string> Links { get; } = [];
        public string Relate(string type, string target, bool external = false)
        {
            var id = $"rId{Relations.Count + 1}";
            var relation = new XElement(Rel + "Relationship", new XAttribute("Id", id), new XAttribute("Type", RelType + type), new XAttribute("Target", target));
            if (external) relation.Add(new XAttribute("TargetMode", "External"));
            Relations.Add(relation);
            return id;
        }
    }

    /// <summary>The page size and columns that a stretch of the document shares.</summary>
    private sealed record Section(Paper Paper, Zone Zone, bool NewPage);

    private DocxWriter(Document document, Func<PageContent, Picture, byte[]> draw, ZipArchive zip) => (_document, _draw, _zip) = (document, draw, zip);

    /// <param name="draw">Makes the picture file for a picture on a page.</param>
    public static void Write(Document document, Func<PageContent, Picture, byte[]> draw, Stream target, CancellationToken cancel)
    {
        using var zip = new ZipArchive(target, ZipArchiveMode.Create, leaveOpen: true);
        new DocxWriter(document, draw, zip).Write(cancel);
    }

    private void Write(CancellationToken cancel)
    {
        var strips = WriteStrips();
        var body = WriteBody(strips, cancel);
        AddPart("word/document.xml", "document.main", new(W + "document", Names(), body));
        AddPart("word/styles.xml", "styles", Styles());
        AddPart("word/numbering.xml", "numbering", Numbering());
        AddPart("word/settings.xml", "settings", new(W + "settings", Names(),
            _document.Strips.Even ? new XElement(W + "evenAndOddHeaders") : null,
            new XElement(W + "compat", new XElement(W + "compatSetting", Val("name", "compatibilityMode"), Val("uri", "http://schemas.microsoft.com/office/word"), Val("val", 15)))));
        foreach (var name in new[] { "styles", "numbering", "settings" }) _part.Relate(name, name + ".xml");
        WriteRelations(_part);
        Save("_rels/.rels", new(Rel + "Relationships", new XElement(Rel + "Relationship",
            new XAttribute("Id", "rId1"), new XAttribute("Type", RelType + "officeDocument"), new XAttribute("Target", "word/document.xml"))));
        Save("[Content_Types].xml", new(Types + "Types",
            Default("rels", "application/vnd.openxmlformats-package.relationships+xml"), Default("xml", "application/xml"), Default("png", "image/png"), Default("jpg", "image/jpeg"),
            _parts.Select(p => new XElement(Types + "Override", new XAttribute("PartName", "/" + p.Path), new XAttribute("ContentType", p.Type)))));

        static XElement Default(string extension, string type) => new(Types + "Default", new XAttribute("Extension", extension), new XAttribute("ContentType", type));
    }

    private XElement WriteBody(List<XElement> strips, CancellationToken cancel)
    {
        var body = new XElement(W + "body");
        Section? section = null;
        foreach (var page in _document.Pages)
        {
            cancel.ThrowIfCancellationRequested();
            var paper = _document.Papers[page];
            (_page, _floating) = (page.Content, [.. page.Floating]);
            var cursor = page.Rest is { } rest ? BottomOf(rest) : paper.Top;
            var zones = page.Zones;
            if (zones.Count == 0) zones.Add(new(paper.Top, [new(paper.Left, paper.Right, [])]));
            for (var z = 0; z < zones.Count; z++)
            {
                var zone = zones[z];
                var breaks = false;
                if (section is null) section = new(paper, zone, true);
                else if (section.Paper != paper || z > 0 || !SameColumns(section.Zone, zone))
                {
                    EndSection(body, section, strips);
                    section = new(paper, zone, z == 0);
                }
                else breaks = page.Rest is null;

                for (var c = 0; c < zone.Columns.Count; c++)
                {
                    var column = zone.Columns[c];
                    // A page without anything new of its own still needs its break, or the pages after it would move up.
                    var elements = WriteBlocks(column.Blocks, column.Left, column.Right, c > 0 && z == 0 ? paper.Top : cursor, c == 0 && breaks, c > 0, c == 0 && z == 0 && page != _document.Pages[0] && page.Rest is null);
                    body.Add(elements);
                }

                cursor = zone.Columns.SelectMany(c => c.Blocks).Select(b => BottomOf(b)).DefaultIfEmpty(cursor).Max();
            }

            if (_floating.Count > 0)
            {
                // Nothing on the page to hold on to.
                var holder = Tiny();
                holder.Add(_floating.Select(p => new XElement(W + "r", Anchor(p))));
                _floating = [];
                body.Add(holder);
            }
        }

        if (body.Elements().LastOrDefault()?.Name != W + "p") body.Add(Tiny());
        body.Add(SectionProperties(section!, strips));
        return body;
    }

    private static bool SameColumns(Zone a, Zone b) => a.Columns.Count == b.Columns.Count &&
        (a.Columns.Count == 1 || a.Columns.Zip(b.Columns).All(c => Math.Abs(c.First.Left - c.Second.Left) < 8));

    private void EndSection(XElement body, Section section, List<XElement> strips)
    {
        var last = body.Elements().LastOrDefault();
        if (last?.Name != W + "p" || last.Element(W + "pPr")?.Element(W + "sectPr") is not null) body.Add(last = Tiny());
        var properties = last.Element(W + "pPr");
        if (properties is null) last.AddFirst(properties = new(W + "pPr"));
        properties.Add(SectionProperties(section, strips));
    }

    private XElement SectionProperties(Section section, List<XElement> strips)
    {
        var paper = section.Paper;
        var scale = Math.Min(1, MaxPage / Math.Max(paper.Width, paper.Height));
        var columns = section.Zone.Columns;
        var (start, end) = columns.Count > 1 ? (columns[0].Left, Math.Max(columns[^1].Right, columns[0].Left + 50)) : (paper.Left, paper.Right);
        var right = Math.Max(0, paper.Width - end - 1); // a point extra, so rounding never wraps a word
        var properties = new XElement(W + "sectPr", strips,
            new XElement(W + "type", Val("val", section.NewPage ? "nextPage" : "continuous")),
            new XElement(W + "pgSz", Val("w", Twips(paper.Width * scale)), Val("h", Twips(paper.Height * scale)), paper.Width > paper.Height ? Val("orient", "landscape") : null),
            new XElement(W + "pgMar", Val("top", Twips(paper.Top)), Val("right", Twips(right)), Val("bottom", Twips(Math.Max(0, paper.Height - paper.Bottom - Slack))),
                Val("left", Twips(start)), Val("header", Twips(_headerAt)), Val("footer", Twips(_footerAt)), Val("gutter", 0)));
        if (_document.Strips.StartAt is not 1 and var number && strips.Count > 0) properties.Add(new XElement(W + "pgNumType", Val("start", number)));
        if (columns.Count > 1)
        {
            var list = new XElement(W + "cols", Val("num", columns.Count), Val("equalWidth", 0), section.Zone.Divided ? Val("sep", 1) : null);
            for (var i = 0; i < columns.Count; i++)
            {
                var to = i == columns.Count - 1 ? end + 1 : Math.Min(columns[i].Right + 2, columns[i + 1].Left - 2);
                list.Add(new XElement(W + "col", Val("w", Twips(Math.Max(20, to - columns[i].Left))), i == columns.Count - 1 ? null : Val("space", Twips(Math.Max(0, columns[i + 1].Left - to)))));
            }

            properties.Add(list);
        }

        if (strips.Count > 0 && _document.Strips.First) properties.Add(new XElement(W + "titlePg"));
        strips.Clear(); // later sections use the same ones
        return properties;
    }

    private List<XElement> WriteStrips()
    {
        var strips = _document.Strips;
        var references = new List<XElement>();
        var body = _part;
        var number = 0;
        Add(strips.Header, "header", "default");
        Add(strips.EvenHeader, "header", "even");
        Add(strips.FirstHeader, "header", "first");
        Add(strips.Footer, "footer", "default");
        Add(strips.EvenFooter, "footer", "even");
        Add(strips.FirstFooter, "footer", "first");
        _part = body;
        return references;

        void Add(Strip? strip, string kind, string use)
        {
            if (strip is null) return;
            var paper = _document.Pages.Select(p => _document.Papers[p]).First();
            var top = strip.Blocks.Select(b => b.Box.Top).DefaultIfEmpty(20).Min();
            if (use == "default")
            {
                if (kind == "header") _headerAt = Math.Max(0, top);
                else _footerAt = Math.Max(0, strip.Content.Height - strip.Blocks.Select(BottomOf).DefaultIfEmpty(strip.Content.Height - 20).Max());
            }

            var name = $"{kind}{++number}";
            _part = new(name);
            (_page, _floating) = (strip.Content, [.. strip.Floating]);
            var content = WriteBlocks(strip.Blocks, paper.Left, Math.Max(paper.Right, strip.Blocks.Select(b => b.Box.Right).DefaultIfEmpty(0).Max()), top, false, false);
            if (content.Count == 0 || content[^1].Name != W + "p") content.Add(Tiny());
            if (_floating.Count > 0) content[^1].Add(_floating.Select(p => new XElement(W + "r", Anchor(p))));
            _floating = [];
            AddPart($"word/{name}.xml", kind, new(W + (kind == "header" ? "hdr" : "ftr"), Names(), content));
            WriteRelations(_part);
            references.Add(new(W + (kind + "Reference"), Val("type", use), new XAttribute(R + "id", body.Relate(kind, name + ".xml"))));
        }
    }

    /// <summary>Writes blocks below each other, with the space between them that the PDF has.</summary>
    private List<XElement> WriteBlocks(List<Block> blocks, double left, double right, double cursor, bool newPage, bool newColumn, bool atTop = false)
    {
        var result = new List<XElement>();
        if (blocks.Count == 0 && (newPage || newColumn)) return [Start(Tiny())];
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            XElement element;
            switch (block)
            {
                case Paragraph p:
                    // Word ignores the space before the first paragraph on a page.
                    if (result.Count == 0 && (newPage || newColumn || atTop) && TopOf(p) - cursor > 1)
                    {
                        result.Add(Start(Tiny(TopOf(p) - cursor)));
                        (newPage, newColumn, cursor) = (false, false, TopOf(p));
                    }

                    element = Write(p, left, right, Math.Max(0, TopOf(p) - cursor));
                    if (_floating.Count > 0)
                    {
                        // Pictures that keep their place belong to the first paragraph after them.
                        var ready = _floating.FindAll(f => f.Behind || f.Box.Top < p.Box.Bottom + 200);
                        _floating.RemoveAll(ready.Contains);
                        element.Add(ready.Select(f => new XElement(W + "r", Anchor(f))));
                    }

                    break;
                case Table t:
                    // Word can't put space before a table, and joins tables that touch.
                    var gap = t.Box.Top - cursor;
                    if (result.Count == 0 ? gap > 2 || newPage || newColumn : gap > 2 || result[^1].Name == W + "tbl")
                    {
                        result.Add(Start(Tiny(Math.Max(1, gap))));
                        (newPage, newColumn) = (false, false);
                    }

                    element = Write(t, left);
                    break;
                case Picture picture:
                    element = Write(picture, left, right, Math.Max(0, picture.Box.Top - cursor));
                    break;
                case Separator line:
                    element = Tiny(1, Math.Max(0, line.Rule.Y1 - cursor));
                    var properties = element.Element(W + "pPr")!;
                    properties.AddFirst(new XElement(W + "pBdr", Edge("bottom", new(line.Rule.Thickness, line.Rule.Color), 0)));
                    properties.Element(W + "spacing")!.AddAfterSelf(new XElement(W + "ind", Val("left", Twips(line.Rule.X1 - left)), Val("right", Twips(right - line.Rule.X2))));
                    break;
                default:
                    continue;
            }

            result.Add(Start(element));
            cursor = Math.Max(cursor, BottomOf(block));
        }

        return result;

        XElement Start(XElement element)
        {
            if (element.Name != W + "p" || !newPage && !newColumn) return element;
            var properties = element.Element(W + "pPr");
            if (properties is null) element.AddFirst(properties = new(W + "pPr"));
            if (newPage)
            {
                var style = properties.Element(W + "pStyle");
                var page = new XElement(W + "pageBreakBefore");
                if (style is null) properties.AddFirst(page);
                else style.AddAfterSelf(page);
            }
            else properties.AddAfterSelf(new XElement(W + "r", new XElement(W + "br", Val("type", "column"))));
            (newPage, newColumn) = (false, false);
            return element;
        }
    }

    private static double TopOf(Paragraph p) => p.Lines[0].Baseline - AscentOf(p);

    private static double AscentOf(Paragraph p) => Fonts.Ascent(FontOf(p.Lines[0])) * p.Lines[0].Size;

    private static string FontOf(Line line) => line.Pieces.MaxBy(p => p.Text.Length)!.Style.Font;

    private static double BottomOf(Block block)
    {
        if (block is not Paragraph p) return block.Box.Bottom;
        // Joined paragraphs end on the next page, so their own box is what counts.
        var last = p.Lines.FindLast(l => l.Baseline <= p.Box.Bottom + 0.5) ?? p.Lines[^1];
        var font = FontOf(last);
        return last.Baseline + (Spacing(p) * Fonts.LineHeight(font) - Fonts.Ascent(font)) * last.Size;
    }

    /// <summary>Line spacing as a multiple of the font's own.</summary>
    private static double Spacing(Paragraph p) => p.Pitch <= 0 ? 1 : Math.Clamp(p.Pitch / (Fonts.LineHeight(FontOf(p.Lines[0])) * p.Size), 0.6, 4);

    private XElement Write(Paragraph p, double left, double right, double before)
    {
        var heading = p.Heading;
        var basis = heading is { } level ? _document.Headings[level] : _document.Body;
        var properties = new XElement(W + "pPr");
        if (heading is { } h) properties.Add(new XElement(W + "pStyle", Val("val", h == 0 ? "Title" : $"Heading{h}")));
        else if (p.Item is not null) properties.Add(new XElement(W + "pStyle", Val("val", "ListParagraph")));
        if (p.Item is { } item)
            properties.Add(new XElement(W + "numPr", new XElement(W + "ilvl", Val("val", item.Level)), new XElement(W + "numId", Val("val", item.List))));
        if (p.Above is not null || p.Below is not null)
        {
            var above = p.Above is { } a ? Edge("top", new(a.Thickness, a.Color), Math.Max(0, p.Box.Top - a.Y1)) : null;
            var below = p.Below is { } b ? Edge("bottom", new(b.Thickness, b.Color), Math.Max(0, b.Y1 - BottomOf(p))) : null;
            properties.Add(new XElement(W + "pBdr", above, below));
        }

        var tabs = p.Pieces.Where(x => x.Tab is not null).Select(x => x.Tab!).DistinctBy(t => Twips(t.X)).OrderBy(t => t.X).ToList();
        var typedMarker = p.Marker is { } typed && p.Item is null ? typed : null;
        if (tabs.Count > 0 || typedMarker is not null)
        {
            properties.Add(new XElement(W + "tabs",
                typedMarker is null ? null : new XElement(W + "tab", Val("val", "left"), Val("pos", Twips(typedMarker.Left - left))),
                tabs.Select(t => new XElement(W + "tab", Val("val", t.Right ? "right" : "left"), t.Dots ? Val("leader", "dot") : null, Val("pos", Twips(t.X - left))))));
        }

        var rightToLeft = PageReader.IsRightToLeft(p.Text);
        if (rightToLeft) properties.Add(new XElement(W + "bidi"));
        properties.Add(new XElement(W + "spacing", Val("before", Twips(before)), Val("after", 0), Val("line", (int)Math.Round(Spacing(p) * 240)), Val("lineRule", "auto")));
        // Word measures text slightly differently, so lines that aren't justified may run on a little.
        var (indent, first, end) = (Twips(p.Left - left), Twips(p.FirstLine), Twips(right - p.Right));
        if (end == 0 && p.Align == Alignment.Left && p.Lines.Count > 1) end = -60;
        if (indent != 0 || first != 0 || end != 0 || p.Item is not null)
        {
            properties.Add(new XElement(W + "ind", Val("left", indent), end != 0 ? Val("right", end) : null,
                first < 0 ? Val("hanging", -first) : first > 0 || p.Item is not null ? Val("firstLine", first) : null));
        }

        var align = rightToLeft && p.Align is Alignment.Right or Alignment.Left ? "start" : p.Align switch
        {
            Alignment.Center => "center",
            Alignment.Right => "right",
            Alignment.Justify => "both",
            _ => null,
        };
        if (align is not null and not "start") properties.Add(new XElement(W + "jc", Val("val", align)));
        return new(W + "p", properties, WriteText(p, basis, typedMarker));
    }

    /// <summary>Writes the words, with one run for each stretch that looks the same.</summary>
    private List<XElement> WriteText(Paragraph p, TextStyle basis, Marker? typedMarker)
    {
        var result = new List<XElement>();
        var text = new StringBuilder();
        TextStyle? style = null;
        var skip = p.Item is null ? 0 : p.Marker!.Pieces;
        Piece? before = null;
        for (var l = 0; l < p.Lines.Count; l++)
        {
            var pieces = p.Lines[l].Pieces;
            for (var i = l == 0 ? skip : 0; i < pieces.Count; i++)
            {
                var piece = pieces[i];
                var gap = before is null ? "" : piece.SpaceBefore ? " " : "";
                if (i == 0 && before is not null)
                {
                    var next = string.Concat(pieces.TakeWhile((x, k) => k == 0 || !x.SpaceBefore).Select(x => x.Text));
                    var word = LastWord(p.Lines[l - 1]);
                    if (before.Hyphen && word.Length > 1 && word[^1] == '-') gap = "";
                    if (before.Hyphen && _document.DropsHyphen(word, next)) text.Length--;
                    else if (!before.Hyphen) gap = IsChinese(word[^1]) && IsChinese(piece.Text[0]) ? "" : " ";
                }

                if (piece.Tab is not null || typedMarker is not null && l == 0 && i == typedMarker.Pieces) gap = "\t";
                var now = piece.Style;
                if (style is not null && now != style)
                {
                    // The space goes with the plainer side, so underlines don't stick out.
                    if (gap == " " && !(style.Font != basis.Font && now.Font == basis.Font) && !(style.Underline || style.Highlight is not null || style.Link is not null)) (text, gap) = (text.Append(gap), "");
                    Flush();
                }

                style = now;
                text.Append(gap);
                if (piece.PageNumber is { } number && piece.Text.LastIndexOf(number, StringComparison.Ordinal) is >= 0 and var at)
                {
                    text.Append(piece.Text.AsSpan(0, at));
                    Flush();
                    foreach (var part in new[] { Field("begin"), new(W + "instrText", " PAGE "), Field("separate"), new(W + "t", number), Field("end") })
                        result.Add(new(W + "r", RunProperties(now, basis), part));
                    text.Append(piece.Text.AsSpan(at + number.Length));
                }
                else text.Append(piece.Text);
                before = piece;
            }
        }

        Flush();
        return result;

        static string LastWord(Line line)
        {
            var start = line.Pieces.Count - 1;
            while (start > 0 && !line.Pieces[start].SpaceBefore) start--;
            return string.Concat(line.Pieces.Skip(start).Select(x => x.Text));
        }

        static XElement Field(string part) => new(W + "fldChar", Val("fldCharType", part));

        void Flush()
        {
            if (text.Length == 0 || style is null) return;
            var run = new XElement(W + "r", RunProperties(style, basis));
            var parts = Clean(text.ToString()).Split('\t');
            for (var i = 0; i < parts.Length; i++)
            {
                if (i > 0) run.Add(new XElement(W + "tab"));
                if (parts[i].Length > 0) run.Add(new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), parts[i]));
            }

            text.Clear();
            if (style.Link is { } url)
            {
                if (!_part.Links.TryGetValue(url, out var id)) _part.Links[url] = id = _part.Relate("hyperlink", url, external: true);
                if (result.LastOrDefault() is { } last && last.Name == W + "hyperlink" && last.Attribute(R + "id")!.Value == id) last.Add(run);
                else result.Add(new(W + "hyperlink", new XAttribute(R + "id", id), run));
            }
            else result.Add(run);
        }

        static bool IsChinese(char c) => c is >= '\u2E80' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFFEF';
    }

    /// <summary>Only what differs from the paragraph's style, so changing the style changes the text.</summary>
    private static XElement? RunProperties(TextStyle style, TextStyle basis)
    {
        var p = new XElement(W + "rPr");
        if (style.Font != basis.Font) p.Add(FontsElement(style.Font));
        if (style.Bold != basis.Bold) p.Add(new XElement(W + "b", style.Bold ? null : Val("val", 0)), new XElement(W + "bCs", style.Bold ? null : Val("val", 0)));
        if (style.Italic != basis.Italic) p.Add(new XElement(W + "i", style.Italic ? null : Val("val", 0)), new XElement(W + "iCs", style.Italic ? null : Val("val", 0)));
        if (style.Strike) p.Add(new XElement(W + "strike"));
        if (style.Color != basis.Color) p.Add(new XElement(W + "color", Val("val", Hex(style.Color))));
        if (style.Stretch != basis.Stretch) p.Add(new XElement(W + "w", Val("val", style.Stretch)));
        if (Math.Abs(style.Size - basis.Size) > 0.01) p.Add(SizeElements(style.Size));
        if (style.Underline) p.Add(new XElement(W + "u", Val("val", "single")));
        if (style.Highlight is { } highlight) p.Add(new XElement(W + "shd", Val("val", "clear"), Val("color", "auto"), Val("fill", Hex(highlight))));
        if (style.Script != 0) p.Add(new XElement(W + "vertAlign", Val("val", style.Script > 0 ? "superscript" : "subscript")));
        return p.HasElements ? p : null;
    }

    private static XElement FontsElement(string font) =>
        new(W + "rFonts", Val("ascii", font), Val("hAnsi", font), Val("eastAsia", font), Val("cs", font));

    private static object[] SizeElements(double size)
    {
        var half = Math.Clamp((int)Math.Round(size * 2), 2, 3276);
        return [new XElement(W + "sz", Val("val", half)), new XElement(W + "szCs", Val("val", half))];
    }

    private XElement Write(Table table, double left)
    {
        var x = table.X;
        var grid = new XElement(W + "tblGrid", x.Zip(x.Skip(1), (a, b) => new XElement(W + "gridCol", Val("w", Twips(b) - Twips(a)))));
        var element = new XElement(W + "tbl", new XElement(W + "tblPr",
            new XElement(W + "tblW", Val("w", Twips(x[^1]) - Twips(x[0])), Val("type", "dxa")),
            new XElement(W + "tblInd", Val("w", Twips(x[0] - left)), Val("type", "dxa")),
            new XElement(W + "tblLayout", Val("type", "fixed")),
            new XElement(W + "tblCellMar", Margin("left", table.Padding), Margin("right", 0))), grid);
        for (var r = 0; r < table.Y.Length - 1; r++)
        {
            // Word adds the line below a row to its height.
            var line = table.Cells.Where(c => c.Row + c.Rows - 1 == r).Max(c => c.Bottom?.Thickness) ?? 0;
            var row = new XElement(W + "tr", new XElement(W + "trPr",
                new XElement(W + "trHeight", Val("val", Math.Max(1, Twips(table.Y[r + 1] - table.Y[r] - line))), Val("hRule", "atLeast")),
                r == 0 && table.RepeatHeader ? new XElement(W + "tblHeader") : null));
            foreach (var cell in table.Cells.Where(c => c.Row <= r && c.Row + c.Rows > r).OrderBy(c => c.Column))
            {
                var (from, to) = (x[cell.Column], x[cell.Column + cell.Columns]);
                foreach (var p in cell.Blocks.OfType<Paragraph>()) UseWholeCell(p, from, to);
                var content = cell.Row == r ? WriteBlocks(cell.Blocks, from + table.Padding, to, cell.Box.Top, false, false) : [];
                if (content.Count == 0 || content[^1].Name != W + "p") content.Add(Tiny());
                row.Add(new XElement(W + "tc", new XElement(W + "tcPr",
                    new XElement(W + "tcW", Val("w", Twips(x[cell.Column + cell.Columns]) - Twips(x[cell.Column])), Val("type", "dxa")),
                    cell.Columns > 1 ? new XElement(W + "gridSpan", Val("val", cell.Columns)) : null,
                    cell.Rows > 1 ? new XElement(W + "vMerge", cell.Row == r ? Val("val", "restart") : null) : null,
                    new XElement(W + "tcBorders", CellEdge("top", cell.Top), CellEdge("left", cell.Left), CellEdge("bottom", cell.Bottom), CellEdge("right", cell.Right)),
                    cell.Fill is { } fill ? new XElement(W + "shd", Val("val", "clear"), Val("color", "auto"), Val("fill", Hex(fill))) : null), content));
            }

            element.Add(row);
        }

        return element;

        static XElement Margin(string side, double width) => new(W + side, Val("w", Twips(width)), Val("type", "dxa"));

        // Cells are often exactly as wide as their text. All the room there is keeps words from wrapping.
        static void UseWholeCell(Paragraph p, double from, double to)
        {
            if (p.Align == Alignment.Left) p.Right = to;
            if (p.Align == Alignment.Right) (p.Left, p.Right) = (from, Math.Min(to, p.Lines.Max(l => l.Box.Right)));
            if (p.Align != Alignment.Center) return;
            var middle = p.Lines.Average(l => l.Box.CenterX);
            var half = Math.Min(middle - from, to - middle);
            (p.Left, p.Right) = (middle - half, middle + half);
        }

        static XElement CellEdge(string side, Border? border) => border is null ? new(W + side, Val("val", "nil")) : Edge(side, border, null);
    }

    private static XElement Edge(string side, Border border, double? space) => new(W + side,
        Val("val", "single"), Val("sz", Math.Clamp((int)Math.Round(border.Thickness * 8), 2, 96)),
        Val("space", space is { } s ? Math.Clamp((int)Math.Round(s), 0, 31) : 0), Val("color", Hex(border.Color)));

    private XElement Write(Picture picture, double left, double right, double before)
    {
        var box = picture.Box;
        var room = right - left + 1;
        var scale = Math.Min(1, Math.Max(room, 20) / box.Width);
        var (toLeft, toRight) = (box.Left - left, right - box.Right);
        var centered = Math.Abs(toLeft - toRight) < Math.Max(4, room * 0.03) && toLeft > 4;
        return new(W + "p", new XElement(W + "pPr",
            new XElement(W + "spacing", Val("before", Twips(before)), Val("after", 0), Val("line", 240), Val("lineRule", "auto")),
            !centered && toLeft > 1 && scale >= 1 ? new XElement(W + "ind", Val("left", Twips(toLeft))) : null,
            centered ? new XElement(W + "jc", Val("val", "center")) : null,
            new XElement(W + "rPr", SizeElements(1))),
            new XElement(W + "r", new XElement(W + "rPr", SizeElements(1)), new XElement(W + "drawing",
                new XElement(Wp + "inline", Zero("distT", "distB", "distL", "distR"), Graphic(picture, box.Width * scale, box.Height * scale)))));
    }

    /// <summary>A picture that keeps its exact place on the page.</summary>
    private XElement Anchor(Picture picture)
    {
        var box = picture.Box;
        const int Gap = 114300; // 9 points between it and the text
        return new(W + "drawing", new XElement(Wp + "anchor",
            new XAttribute("distT", 0), new XAttribute("distB", Emu(picture.Room)), new XAttribute("distL", Gap), new XAttribute("distR", Gap),
            new XAttribute("simplePos", 0), new XAttribute("relativeHeight", ++_drawings), new XAttribute("behindDoc", picture.Behind ? 1 : 0),
            new XAttribute("locked", 0), new XAttribute("layoutInCell", 0), new XAttribute("allowOverlap", 1),
            new XElement(Wp + "simplePos", new XAttribute("x", 0), new XAttribute("y", 0)),
            new XElement(Wp + "positionH", new XAttribute("relativeFrom", "page"), new XElement(Wp + "posOffset", Emu(box.Left))),
            new XElement(Wp + "positionV", new XAttribute("relativeFrom", "page"), new XElement(Wp + "posOffset", Emu(box.Top))),
            Graphic(picture, box.Width, box.Height)));
    }

    private object?[] Graphic(Picture picture, double width, double height)
    {
        var id = ++_drawings;
        var data = _draw(_page, picture);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
        if (!_media.TryGetValue(hash, out var name))
        {
            _media[hash] = name = $"media/image{_media.Count + 1}.{(data[0] == 0xFF ? "jpg" : "png")}";
            using var stream = _zip.CreateEntry("word/" + name, CompressionLevel.NoCompression).Open();
            stream.Write(data);
        }

        if (!_part.Links.TryGetValue(name, out var link)) _part.Links[name] = link = _part.Relate("image", name);
        object size = new object[] { new XAttribute("cx", Emu(width)), new XAttribute("cy", Emu(height)) };
        return
        [
            new XElement(Wp + "extent", size),
            new XElement(Wp + "effectExtent", new XAttribute("l", 0), new XAttribute("t", 0), new XAttribute("r", 0), new XAttribute("b", 0)),
            picture.Behind ? new XElement(Wp + "wrapNone") : picture.Beside ? new XElement(Wp + "wrapSquare", new XAttribute("wrapText", "bothSides")) : null,
            new XElement(Wp + "docPr", new XAttribute("id", id), new XAttribute("name", $"Picture {id}")),
            new XElement(Wp + "cNvGraphicFramePr", new XElement(A + "graphicFrameLocks", new XAttribute("noChangeAspect", 1))),
            new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", Pic.NamespaceName),
                new XElement(Pic + "pic",
                    new XElement(Pic + "nvPicPr", new XElement(Pic + "cNvPr", new XAttribute("id", id), new XAttribute("name", $"Picture {id}")), new XElement(Pic + "cNvPicPr")),
                    new XElement(Pic + "blipFill", new XElement(A + "blip", new XAttribute(R + "embed", link)), new XElement(A + "stretch", new XElement(A + "fillRect"))),
                    new XElement(Pic + "spPr",
                        new XElement(A + "xfrm", new XElement(A + "off", new XAttribute("x", 0), new XAttribute("y", 0)), new XElement(A + "ext", size)),
                        new XElement(A + "prstGeom", new XAttribute("prst", "rect"), new XElement(A + "avLst")))))),
        ];
    }

    /// <summary>An empty paragraph that takes up only the given height.</summary>
    private static XElement Tiny(double height = 1, double before = 0) => new(W + "p", new XElement(W + "pPr",
        new XElement(W + "spacing", Val("before", Twips(before)), Val("after", 0), Val("line", Math.Max(20, Twips(height))), Val("lineRule", "exact")),
        new XElement(W + "rPr", SizeElements(1))));

    private XElement Styles()
    {
        var body = _document.Body;
        var styles = new XElement(W + "styles", Names(),
            new XElement(W + "docDefaults",
                new XElement(W + "rPrDefault", new XElement(W + "rPr", FontsElement(body.Font), SizeElements(body.Size))),
                new XElement(W + "pPrDefault", new XElement(W + "pPr", new XElement(W + "spacing", Val("after", 0), Val("line", 240), Val("lineRule", "auto"))))),
            new XElement(W + "style", Val("type", "paragraph"), Val("default", 1), Val("styleId", "Normal"), Named("Normal"), new XElement(W + "qFormat"),
                new XElement(W + "pPr", new XElement(W + "widowControl", Val("val", 0))), Look(body)),
            new XElement(W + "style", Val("type", "paragraph"), Val("styleId", "ListParagraph"), Named("List Paragraph"), Based(), new XElement(W + "qFormat")));
        foreach (var (level, style) in _document.Headings)
        {
            styles.Add(new XElement(W + "style", Val("type", "paragraph"), Val("styleId", level == 0 ? "Title" : $"Heading{level}"),
                Named(level == 0 ? "Title" : $"heading {level}"), Based(), new XElement(W + "next", Val("val", "Normal")), new XElement(W + "qFormat"),
                new XElement(W + "pPr", new XElement(W + "keepNext"), level == 0 ? null : new XElement(W + "outlineLvl", Val("val", level - 1))), Look(style)));
        }

        return styles;

        static XElement Named(string name) => new(W + "name", Val("val", name));
        static XElement Based() => new(W + "basedOn", Val("val", "Normal"));
        static XElement Look(TextStyle s) => new(W + "rPr", FontsElement(s.Font),
            new XElement(W + "b", s.Bold ? null : Val("val", 0)), new XElement(W + "i", s.Italic ? null : Val("val", 0)),
            new XElement(W + "color", Val("val", Hex(s.Color))), s.Stretch == 100 ? null : new XElement(W + "w", Val("val", s.Stretch)), SizeElements(s.Size));
    }

    private XElement Numbering()
    {
        var numbering = new XElement(W + "numbering", Names());
        for (var i = 0; i < _document.Lists.Count; i++)
        {
            var (marker, left, hanging, style) = _document.Lists[i];
            var list = new XElement(W + "abstractNum", Val("abstractNumId", i), new XElement(W + "multiLevelType", Val("val", "hybridMultilevel")));
            for (var level = 0; level < 9; level++)
            {
                list.Add(new XElement(W + "lvl", Val("ilvl", level), new XElement(W + "start", Val("val", marker.Bullet ? 1 : marker.Number)), new XElement(W + "numFmt", Val("val", marker.Format)),
                    new XElement(W + "lvlText", Val("val", marker.Bullet ? marker.Pattern : marker.Pattern.Replace("%", $"%{level + 1}"))), new XElement(W + "lvlJc", Val("val", "left")),
                    new XElement(W + "pPr", new XElement(W + "ind", Val("left", Twips(left)), Val("hanging", Twips(hanging)))),
                    new XElement(W + "rPr", marker.Bullet ? FontsElement(style.Font) : null, new XElement(W + "b", style.Bold ? null : Val("val", 0)), new XElement(W + "color", Val("val", Hex(style.Color))))));
            }

            numbering.Add(list);
        }

        for (var i = 1; i <= _document.Lists.Count; i++)
            numbering.Add(new XElement(W + "num", Val("numId", i), new XElement(W + "abstractNumId", Val("val", i - 1))));
        return numbering;
    }

    private static object[] Names() =>
    [
        new XAttribute(XNamespace.Xmlns + "w", W), new XAttribute(XNamespace.Xmlns + "r", R), new XAttribute(XNamespace.Xmlns + "wp", Wp),
        new XAttribute(XNamespace.Xmlns + "a", A), new XAttribute(XNamespace.Xmlns + "pic", Pic),
    ];

    private void AddPart(string path, string type, XElement content)
    {
        _parts.Add((path, WordType + type + "+xml"));
        Save(path, content);
    }

    private void WriteRelations(Part part)
    {
        if (part.Relations.Count > 0) Save($"word/_rels/{part.Name}.xml.rels", new(Rel + "Relationships", part.Relations));
    }

    private void Save(string path, XElement content)
    {
        using var stream = _zip.CreateEntry(path).Open();
        using var writer = XmlWriter.Create(stream, new() { Encoding = new UTF8Encoding(false) });
        new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), content).Save(writer);
    }

    /// <summary>Leaves out characters that XML doesn't allow.</summary>
    private static string Clean(string text)
    {
        var clean = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (i + 1 < text.Length && char.IsSurrogatePair(text[i], text[i + 1])) clean.Append(text, i++, 2);
            else if (XmlConvert.IsXmlChar(text[i])) clean.Append(text[i]);
        }

        return clean.ToString();
    }

    private static object[] Zero(params string[] names) => [.. names.Select(n => new XAttribute(n, 0))];

    private static XAttribute Val(string name, object value) => new(W + name, Convert.ToString(value, CultureInfo.InvariantCulture)!);

    private static int Twips(double points) => (int)Math.Round(points * 20);

    private static long Emu(double points) => (long)Math.Round(points * 12700);

    private static string Hex(int color) => (color & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture);
}
