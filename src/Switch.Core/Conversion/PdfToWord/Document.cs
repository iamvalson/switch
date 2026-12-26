using System.Text.RegularExpressions;

namespace Switch.Core.Conversion.PdfToWord;

/// <summary>The page size, and the area the text takes up.</summary>
internal sealed record Paper(double Width, double Height, double Left, double Top, double Right, double Bottom);

/// <summary>A header or footer.</summary>
internal sealed record Strip(PageContent Content, List<Block> Blocks, List<Picture> Floating);

/// <summary>The headers and footers of a document. Null where a kind of page has none.</summary>
internal sealed class Strips
{
    public Strip? Header { get; set; }
    public Strip? Footer { get; set; }
    public Strip? FirstHeader { get; set; }
    public Strip? FirstFooter { get; set; }
    public Strip? EvenHeader { get; set; }
    public Strip? EvenFooter { get; set; }

    /// <summary>The first page is different, for example without a page number.</summary>
    public bool First { get; set; }

    /// <summary>Left and right pages are different.</summary>
    public bool Even { get; set; }

    /// <summary>The number printed on the first page.</summary>
    public int StartAt { get; set; } = 1;
}

/// <summary>A numbered or bulleted list.</summary>
internal sealed record ListStyle(Marker Marker, double Left, double Hanging, TextStyle Style);

/// <summary>A whole PDF, understood well enough to write it as a Word document.</summary>
internal sealed partial class Document
{
    private readonly HashSet<string> _words = new(StringComparer.OrdinalIgnoreCase);

    public List<PageLayout> Pages { get; } = [];
    public Dictionary<PageLayout, Paper> Papers { get; } = [];
    public Strips Strips { get; private set; } = new();
    public List<ListStyle> Lists { get; } = [];
    public TextStyle Body { get; private set; } = new(Fonts.Sans, 11);

    /// <summary>How the title (0) and each level of heading look.</summary>
    public SortedDictionary<int, TextStyle> Headings { get; } = [];

    public static Document Read(PdfFile pdf, CancellationToken cancel)
    {
        var pages = new List<PageContent>();
        for (var i = 0; i < pdf.PageCount; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var page = pdf.Content(i);
            pages.Add(ScanReader.Suits(page) ? ScanReader.Read(pdf, page, cancel) ?? page : page);
        }

        if (pages.TrueForAll(p => p.Pieces.Count == 0))
        {
            if (!TextRecognizer.Available && pages.Exists(ScanReader.Suits)) throw new ConversionException(TextRecognizer.Missing);
            if (pages.TrueForAll(p => p.Shapes.Count + p.Cuttings.Count + p.Rules.Count == 0)) throw new ConversionException("The PDF is empty");
        }

        var document = new Document();
        FixWidths(pages);
        document.Strips = StripReader.Take(pages);
        foreach (var group in pages.GroupBy(p => (Math.Round(p.Width), Math.Round(p.Height))).ToList())
        {
            var paper = Measure([.. group]);
            foreach (var page in group)
            {
                cancel.ThrowIfCancellationRequested();
                document.Papers[document.Add(PageReader.Read(page, paper.Left, paper.Right))] = paper;
            }
        }

        document.Pages.Sort((a, b) => a.Content.Index.CompareTo(b.Content.Index));
        document.CollectWords();
        document.JoinPages();
        document.JustifyShort();
        document.FindHeadings();
        document.FindLists();
        return document;
    }

    /// <summary>Where a hyphen at the end of a line only split the word, the word without it.</summary>
    public bool DropsHyphen(string before, string after)
    {
        before = before[(before.LastIndexOfAny(['(', '"', '“', '/']) + 1)..].TrimEnd('-');
        after = Letters().Match(after).Value;
        if (after.Length == 0 || !char.IsLower(after[0]) || before.Length == 0 || !char.IsLetter(before[^1])) return false;
        return _words.Contains(before + after) || !_words.Contains($"{before}-{after}");
    }

    private PageLayout Add(PageLayout page)
    {
        Pages.Add(page);
        return page;
    }

    /// <summary>
    /// Works out how much to stretch the fonts that stand in for ones this PC doesn't have, so lines stay the same length.
    /// </summary>
    private static void FixWidths(List<PageContent> pages)
    {
        var stretch = pages.SelectMany(p => p.Pieces).Where(p => p.Style.Stretch == 0).GroupBy(p => (p.Style.Font, p.Style.Bold, p.Style.Italic)).ToDictionary(g => g.Key, g =>
        {
            var normal = g.Sum(p => Fonts.Width(p.Style.Font, p.Style.Bold, p.Style.Italic, p.Text) * p.Style.Size);
            var percent = normal > 0 ? g.Sum(p => p.Box.Width) / normal * 100 : 100;
            return Math.Abs(percent - 100) < 1.5 ? 100 : (int)Math.Clamp(Math.Round(percent), 75, 130);
        });
        foreach (var page in pages)
        {
            for (var i = 0; i < page.Pieces.Count; i++)
            {
                var style = page.Pieces[i].Style;
                if (style.Stretch == 0) page.Pieces[i] = page.Pieces[i] with { Style = style with { Stretch = stretch[(style.Font, style.Bold, style.Italic)] } };
            }
        }
    }

    internal static Paper Measure(List<PageContent> pages)
    {
        var (width, height) = (pages[0].Width, pages[0].Height);
        var lines = pages.SelectMany(p => PageReader.LinesOf(p.Pieces)).ToList();
        var boxes = pages.SelectMany(p => p.Shapes.Where(s => s.Box.Area < p.Bounds.Area * 0.5).Select(s => s.Box).Concat(p.Cuttings.Select(c => c.Box))
            .Concat(p.Fills.Where(f => f.Color != 0xFFFFFF && f.Box.Area < p.Bounds.Area * 0.5).Select(f => f.Box)).Concat(p.Rules.Select(r => r.Box)))
            .Where(b => b.Left > 2 && b.Top > 2 && b.Right < width - 2 && b.Bottom < height - 2).ToList(); // backgrounds run off the page
        if (lines.Count == 0)
        {
            var area = boxes.Count == 0 ? new Box(0, 0, width, height) : Box.Around(boxes).Intersect(new(0, 0, width, height));
            return new(width, height, area.Left, area.Top, area.Right, area.Bottom);
        }

        // The text starts where many lines do. The odd thing further out hangs into the margin.
        var starts = lines.GroupBy(l => Math.Round(l.Box.Left / 2)).Select(g => (Left: g.Min(l => l.Box.Left), Weight: g.Sum(l => l.Length))).ToList();
        var most = starts.Max(s => s.Weight);
        var left = starts.Where(s => s.Weight >= most * 0.25).Min(s => s.Left);
        var rights = lines.Select(l => l.Box.Right).Order().ToList();
        var right = rights[lines.Count < 30 ? ^1 : (int)(lines.Count * 0.98)];
        var full = rights.Count(r => Math.Abs(r - right) < width * 0.03);
        if (full < 6) right = Math.Max(right, width - left);
        right = Math.Clamp(right, left + 50, Math.Max(left + 50, width));
        var top = Math.Max(0, Math.Min(lines.Min(l => l.Box.Top), boxes.Select(b => b.Top).DefaultIfEmpty(height).Min()));
        var bottom = Math.Min(height, Math.Max(lines.Max(l => l.Box.Bottom), boxes.Select(b => b.Bottom).DefaultIfEmpty(0).Max()));
        return new(width, height, Math.Max(0, left), top, right, bottom);
    }

    private void CollectWords()
    {
        foreach (var paragraph in Paragraphs())
        {
            foreach (var line in paragraph.Lines)
            {
                foreach (Match word in Words().Matches(line.Text)) _words.Add(word.Value);
            }
        }
    }

    public IEnumerable<Paragraph> Paragraphs() => Pages.SelectMany(p => p.Zones).SelectMany(z => z.Columns).SelectMany(c => Inside(c.Blocks));

    private static IEnumerable<Paragraph> Inside(IEnumerable<Block> blocks) => blocks.SelectMany(b => b switch
    {
        Paragraph p => [p],
        Table t => t.Cells.SelectMany(c => Inside(c.Blocks)),
        _ => Enumerable.Empty<Paragraph>(),
    });

    /// <summary>Joins paragraphs and tables that a page break cut in two.</summary>
    private void JoinPages()
    {
        // Where the text continues, even over several pages, it's added to the block that started it.
        for (var i = 1; i < Pages.Count; i++)
        {
            var (before, page) = (Pages[i - 1], Pages[i]);
            if (before.Zones.Count == 0 || page.Zones.Count == 0) continue;
            var (from, to) = (before.Zones[^1], page.Zones[0]);
            if (from.Columns.Count != to.Columns.Count || Papers[before] != Papers[page]) continue;
            var (last, first) = (LastOf(from), to.Columns[0].Blocks.FirstOrDefault());
            if (last is Paragraph a && first is Paragraph b && Continues(a, b, from.Columns[^1].Right))
            {
                // The longer part shows better what the whole looks like.
                if (a.Lines.Count < 3 && b.Lines.Count > 1) (a.Align, a.Pitch) = (b.Align, b.Pitch);
                a.Lines.AddRange(b.Lines);
            }
            else if (last is Table t && first is Table more && SameColumns(t, more)) Append(t, more);
            else continue;
            to.Columns[0].Blocks.RemoveAt(0);
            page.Rest = first;
            if (last is Paragraph && to.Columns.Count == 1 && to.Columns[0].Blocks.Count == 0 && page.Zones.Count == 1) _carried[page] = last;
        }

        Block? LastOf(Zone zone) => zone.Columns[^1].Blocks.LastOrDefault() ?? (Pages.Find(p => p.Zones.Contains(zone)) is { } page ? _carried.GetValueOrDefault(page) : null);
    }

    private readonly Dictionary<PageLayout, Block> _carried = [];

    private static bool Continues(Paragraph a, Paragraph b, double right)
    {
        if (b.Marker is not null || a.Below is not null || b.Above is not null || Math.Abs(a.Size - b.Size) > 0.6) return false;
        if (a.Align is Alignment.Center or Alignment.Right || b.Align is Alignment.Center or Alignment.Right) return false;
        var (end, start) = (a.Lines[^1], b.Lines[0]);
        if (end.Pieces.Exists(p => p.Tab is not null) || start.Pieces.Exists(p => p.Tab is not null) || end.Bold != start.Bold) return false;
        var room = Math.Min(a.Right, right) - end.Box.Right;
        var (letter, first) = (end.Pieces[^1].Text[^1], start.Pieces[0].Text.First(c => !"\"'“‘(".Contains(c) || start.Pieces[0].Text.Length == 1));
        if (b.FirstLine > a.Size * 0.7) return false;

        // The next word would have fitted, so the line ended on purpose, unless it's clearly the middle of a sentence.
        var unfinished = char.IsLower(first) && (char.IsLetter(letter) || letter == ',') && a.Lines.Count > 1 && room < (a.Right - a.Left) * 0.25;
        if (room > start.FirstWord + end.Size && !unfinished) return false;
        return char.IsLower(first) || !".!?:;”\"".Contains(letter) && a.Lines.Count > 1;
    }

    /// <summary>Two lines can't show whether they're justified, so they follow the rest of the document.</summary>
    private void JustifyShort()
    {
        var others = Paragraphs().Where(p => p.Lines.Count > 2).ToList();
        if (others.Where(p => p.Align == Alignment.Justify).Sum(p => p.Length) < others.Sum(p => p.Length) * 0.6) return;
        foreach (var p in Paragraphs().Where(p => p.Align == Alignment.Left && p.Lines.Count > 1))
        {
            if (p.Lines.SkipLast(1).All(l => Math.Abs(l.Box.Right - p.Right) < 2.5)) p.Align = Alignment.Justify;
        }
    }

    private static bool SameColumns(Table a, Table b) =>
        a.X.Length == b.X.Length && a.X.Length > 2 && a.X.Zip(b.X).All(x => Math.Abs(x.First - x.Second) < 4);

    private static void Append(Table table, Table more)
    {
        var rows = table.Y.Length - 1;
        var skip = 0;
        if (RowText(table, 0) is { Length: > 0 } header && header == RowText(more, 0) && more.Cells.TrueForAll(c => c.Row > 0 || c.Rows == 1))
        {
            table.RepeatHeader = true;
            skip = 1;
        }

        foreach (var cell in more.Cells.Where(c => c.Row >= skip))
        {
            cell.Row += rows - skip;
            table.Cells.Add(cell);
        }

        // Keeps the heights of the rows. The positions no longer mean anything on the new page.
        var shift = table.Y[^1] - more.Y[skip];
        table.Y = [.. table.Y, .. more.Y.Skip(skip + 1).Select(y => y + shift)];

        static string RowText(Table t, int row) => string.Join('|', t.Cells.Where(c => c.Row == row).SelectMany(c => c.Blocks).OfType<Paragraph>().Select(p => p.Text));
    }

    /// <summary>Marks the title and headings, which stand out by size or by being bold on their own.</summary>
    private void FindHeadings()
    {
        var all = Paragraphs().ToList();
        if (all.Count == 0) return;
        var pieces = all.SelectMany(p => p.Pieces).ToList();
        Body = Usual(pieces);
        var total = pieces.Sum(p => p.Text.Length);
        var bodyBold = pieces.Where(p => p.Style.Bold).Sum(p => p.Text.Length) > total * 0.4;

        var candidates = Pages.SelectMany(p => p.Zones).SelectMany(z => z.Columns).SelectMany(c => c.Blocks).OfType<Paragraph>()
            .Where(p => p.Marker is not { Bullet: true } && p.Lines.Count <= 3 && p.Length is > 1 and <= 160 && p.Text.Any(char.IsLetter) && !p.Pieces.Any(x => x.Tab is { Dots: true })).ToList();
        var large = candidates.FindAll(p => p.Size >= Body.Size * 1.12);
        var bold = bodyBold ? [] : candidates.FindAll(p => p.Size < Body.Size * 1.12 && p.Size >= Body.Size * 0.95 && p.Lines.TrueForAll(l => l.Bold) &&
            p.Lines.Count <= 2 && p.Length <= 100 && !".,;:".Contains(p.Lines[^1].Pieces[^1].Text[^1]) && !p.Pieces.Any(x => x.Tab is not null));
        if (large.Sum(p => p.Length) + bold.Sum(p => p.Length) > total * 0.6) return; // a poster or form, not a text with headings

        // Many large lines in a row are a list or large text, not headings.
        var following = all.Select((p, i) => (p, i)).Where(x => large.Contains(x.p)).ToList();
        foreach (var run in following.GroupBy(x => (x.p.Size, x.i - following.FindIndex(f => f.i == x.i))).Where(g => g.Count() > 3).ToList())
            large.RemoveAll(p => run.Any(x => x.p == p));

        var sizes = new List<double>();
        foreach (var size in large.Select(p => p.Size).Distinct().OrderDescending())
        {
            if (sizes.Count == 0 || sizes[^1] - size > sizes[^1] * 0.06) sizes.Add(size);
        }

        // One line that's bigger than all the others at the start is the title.
        var title = sizes.Count > 1 && large.Count(p => LevelOf(p) == 0) == 1 && Pages[0].Zones.Take(2).Any(z => z.Columns.Exists(c => c.Blocks.Exists(b => b is Paragraph p && large.Contains(p) && LevelOf(p) == 0)));
        foreach (var p in large) p.Heading = Math.Min(6, LevelOf(p) + (title ? 0 : 1));
        var next = Math.Min(6, sizes.Count + (title ? 0 : 1));
        foreach (var p in bold) p.Heading = next;
        foreach (var level in large.Concat(bold).GroupBy(p => p.Heading!.Value))
        {
            Headings[level.Key] = Usual(level.SelectMany(p => p.Pieces));
            foreach (var p in level) p.Marker = null; // "1. Introduction" keeps its number as text
        }

        int LevelOf(Paragraph p) => sizes.FindIndex(s => p.Size >= s * 0.94);
    }

    private static TextStyle Usual(IEnumerable<Piece> pieces)
    {
        var style = pieces.GroupBy(p => new TextStyle(p.Style.Font, p.Style.Size, p.Style.Bold, p.Style.Italic, p.Style.Color) { Stretch = p.Style.Stretch }).MaxBy(g => g.Sum(p => p.Text.Length))!.Key;
        return style;
    }

    /// <summary>Turns typed bullets and numbers into real lists. Numbers only count if they follow each other.</summary>
    private void FindLists()
    {
        var open = new List<(int List, Marker Last, double Left, List<Paragraph> Items)>();
        var stack = new List<double>();
        Paragraph? before = null;
        foreach (var p in Paragraphs().ToList())
        {
            if (p.Marker is not { } marker)
            {
                if (p.Heading is not null) stack.Clear();
                before = p;
                continue;
            }

            var left = p.Left + p.FirstLine;
            if (before?.Item is null) stack.Clear();
            while (stack.Count > 0 && left < stack[^1] - 4) stack.RemoveAt(stack.Count - 1);
            if (stack.Count == 0 || left > stack[^1] + 4) stack.Add(left);
            var level = Math.Min(8, stack.Count - 1);

            var i = marker.Bullet ? open.FindIndex(o => o.Last.Bullet && o.Last.Pattern == marker.Pattern && Math.Abs(o.Left - left) < 4)
                : open.FindLastIndex(o => Follows(o.Last, marker) && Math.Abs(o.Left - left) < 6);
            if (i < 0 && Markers.AsLetter(marker) is { } letter && open.FindLastIndex(o => Follows(o.Last, letter) && Math.Abs(o.Left - left) < 6) is >= 0 and var k)
                (i, marker) = (k, letter);
            if (i < 0)
            {
                Lists.Add(new(marker, p.Left, Math.Max(0, -p.FirstLine), p.Pieces.First().Style));
                open.Add((Lists.Count, marker, left, []));
                i = open.Count - 1;
            }

            open[i].Items.Add(p);
            open[i] = open[i] with { Last = marker };
            p.Marker = marker;
            p.Item = (open[i].List, level);
            before = p;
        }

        // A number on its own, such as "12)" at the start of a sentence, stays as it is.
        foreach (var (_, last, _, items) in open)
        {
            if (!last.Bullet && items.Count < 2) items[0].Item = null;
        }

        static bool Follows(Marker a, Marker b) => a.Format == b.Format && a.Pattern == b.Pattern && b.Number == a.Number + 1;
    }

    [GeneratedRegex(@"^\p{L}+")]
    private static partial Regex Letters();

    [GeneratedRegex(@"\p{L}+(?:-\p{L}+)*")]
    private static partial Regex Words();
}
