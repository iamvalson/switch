using System.Text.RegularExpressions;

namespace Switch.Core.Conversion.PdfToWord;

/// <summary>Finds headers, footers and page numbers: what repeats at the same place on many pages.</summary>
internal static partial class StripReader
{
    private const double Zone = 0.14;

    private sealed record Row(string Key, string Text, double Baseline, List<Piece> Pieces);

    private sealed class Repeated
    {
        public Dictionary<int, Row> Rows { get; } = [];
        public Dictionary<int, object> Drawn { get; } = [];
        public required Box Box { get; init; }
        public int? Offset { get; set; }
        public IEnumerable<int> Pages => Rows.Keys.Concat(Drawn.Keys);
    }

    /// <summary>Takes the headers and footers out of the pages.</summary>
    public static Strips Take(List<PageContent> pages)
    {
        var strips = new Strips();
        if (pages.Count < 2) return strips;
        var repeated = FindText(pages);
        if (pages.Count > 2) repeated.AddRange(FindDrawn(pages));
        repeated.RemoveAll(r => !IsCommon(r));
        if (repeated.Count == 0) return strips;

        // Whatever else is on the page mustn't show up in the pictures of a header.
        var sources = pages.ConvertAll(p => p.Pieces.Select(x => x.Source).Concat(p.Rules.Select(x => x.Source)).Concat(p.Fills.Select(x => x.Source)).Concat(p.Shapes.Select(x => x.Source)).ToHashSet());
        var first = repeated.FindAll(r => r.Pages.Contains(0));
        var odd = repeated.FindAll(r => Share(r, 0) >= 0.5);
        var even = repeated.FindAll(r => Share(r, 1) >= 0.5);
        strips.Even = pages.Count > 3 && !odd.ToHashSet().SetEquals(even);
        strips.First = !odd.ToHashSet().SetEquals(first);
        strips.StartAt = repeated.Select(r => r.Offset).FirstOrDefault(o => o is not null) ?? 1;
        if (strips.StartAt < 0) strips.StartAt = 1;

        (strips.Header, strips.Footer) = (Make(odd, 0, true), Make(odd, 0, false));
        if (strips.Even) (strips.EvenHeader, strips.EvenFooter) = (Make(even, 1, true), Make(even, 1, false));
        if (strips.First) (strips.FirstHeader, strips.FirstFooter) = (Make(first, null, true), Make(first, null, false));

        foreach (var item in repeated)
        {
            foreach (var (page, row) in item.Rows)
            {
                pages[page].Pieces.RemoveAll(row.Pieces.Contains);
                foreach (var piece in row.Pieces) pages[page].Used.Add(piece.Source);
            }

            foreach (var (page, drawn) in item.Drawn)
            {
                pages[page].Used.Add(drawn switch { Rule r => r.Source, Fill f => f.Source, Shape s => s.Source, _ => -1 });
                pages[page].Rules.RemoveAll(r => ReferenceEquals(r, drawn));
                pages[page].Fills.RemoveAll(f => ReferenceEquals(f, drawn));
                pages[page].Shapes.RemoveAll(s => ReferenceEquals(s, drawn));
            }
        }

        return strips;

        // Counts odd (0) or even (1) pages. The first page often looks different, so it doesn't count when there are enough.
        double Share(Repeated r, int side)
        {
            var own = Enumerable.Range(0, pages.Count).Where(i => i % 2 == side && (i > 0 || pages.Count < 4)).ToHashSet();
            return own.Count == 0 ? 0 : (double)r.Pages.Distinct().Count(own.Contains) / own.Count;
        }

        bool IsCommon(Repeated r)
        {
            var count = r.Pages.Distinct().Count();
            if (count < 2) return false;
            var numbers = r.Rows.Where(x => x.Value.Key.Contains('#')).ToList();
            if (numbers.Count > 0 && r.Rows.Values.Select(x => x.Text).Distinct().Count() > 1)
            {
                // Numbers that change have to be page numbers.
                var offsets = numbers.SelectMany(x => Digits().Matches(x.Value.Text).Select(m => int.Parse(m.Value) - x.Key).Distinct()).GroupBy(o => o).MaxBy(g => g.Count())!;
                if (offsets.Count() < numbers.Count * 0.8) return false;
                r.Offset = offsets.Key;
            }

            return count >= pages.Count * 0.6 || pages.Count > 3 && (Share(r, 0) >= 0.7 || Share(r, 1) >= 0.7);
        }

        Strip? Make(List<Repeated> items, int? side, bool top)
        {
            items = items.FindAll(r => r.Box.CenterY < pages[0].Height / 2 == top);
            if (items.Count == 0) return null;
            var page = side is null ? 0 : Enumerable.Range(0, pages.Count).Where(i => i % 2 == side).MaxBy(i => items.Count(r => r.Pages.Contains(i)) * 2 - (i == 0 ? 1 : 0));
            var source = pages[page];
            var strip = new PageContent(page, source.Width, source.Height) { Turn = source.Turn };
            var keep = new HashSet<int>();
            foreach (var item in items.Where(r => r.Pages.Contains(page)))
            {
                if (item.Rows.TryGetValue(page, out var row))
                    strip.Pieces.AddRange(item.Offset is { } offset ? Mark(row.Pieces, (page + offset).ToString()) : row.Pieces);
                if (!item.Drawn.TryGetValue(page, out var drawn)) continue;
                if (drawn is Rule rule) strip.Rules.Add(rule);
                if (drawn is Fill fill)
                {
                    strip.Fills.Add(fill);
                    keep.Add(fill.Source);
                }

                if (drawn is Shape shape)
                {
                    strip.Shapes.Add(shape);
                    keep.Add(shape.Source);
                }
            }

            var pieces = strip.Pieces.ToList();
            var lines = PageReader.LinesOf(pieces);
            var margin = PageReader.LinesOf(source.Pieces);
            var left = lines.Count + margin.Count == 0 ? 36 : lines.Concat(margin).Min(l => l.Box.Left);
            var right = lines.Count + margin.Count == 0 ? source.Width - 36 : Math.Max(source.Width - left, lines.Concat(margin).Max(l => l.Box.Right));
            var layout = PageReader.ReadStrip(strip, left, right);
            foreach (var id in sources[page].Where(id => !keep.Contains(id))) strip.Used.Add(id);

            // Logos keep their exact place instead of becoming part of the text.
            foreach (var picture in layout.Blocks.OfType<Picture>())
            {
                picture.Behind = true;
                layout.Floating.Add(picture);
            }

            layout.Blocks.RemoveAll(b => b is Picture);
            return new(strip, layout.Blocks, layout.Floating);
        }
    }

    private static List<Piece> Mark(List<Piece> pieces, string number)
    {
        var at = pieces.FindLastIndex(p => Digits().Matches(p.Text).Any(m => m.Value == number));
        return at < 0 ? pieces : [.. pieces.Select((p, i) => i == at ? p with { PageNumber = number } : p)];
    }

    private static List<Repeated> FindText(List<PageContent> pages)
    {
        var found = new List<Repeated>();
        foreach (var page in pages)
        {
            var rows = page.Pieces.Where(p => p.Baseline < page.Height * Zone || p.Baseline > page.Height * (1 - Zone))
                .GroupBy(p => Math.Round(p.Baseline * 2)).Select(g =>
                {
                    var pieces = g.OrderBy(p => p.Box.Left).ToList();
                    var text = string.Join(' ', pieces.Select(p => p.Text));
                    return new Row(Digits().Replace(text, "#"), text, pieces[0].Baseline, pieces);
                });
            foreach (var row in rows)
            {
                var match = found.Find(r => !r.Rows.ContainsKey(page.Index) && r.Rows.Values.First() is var other && other.Key == row.Key && Math.Abs(other.Baseline - row.Baseline) < 4);
                if (match is null) found.Add(match = new() { Box = Box.Around(row.Pieces.Select(p => p.Box)) });
                match.Rows[page.Index] = row;
            }
        }

        return found;
    }

    private static List<Repeated> FindDrawn(List<PageContent> pages)
    {
        const int MostParts = 400; // more than that is a drawing, not a letterhead
        var found = new Dictionary<(string, long, long, long, long), Repeated>();
        foreach (var page in pages)
        {
            if (page.Shapes.Count + page.Fills.Count > MostParts) continue;
            var zone = page.Rules.Where(r => r.Horizontal && r.Length > 30 && (r.Y1 < page.Height * Zone || r.Y1 > page.Height * (1 - Zone)));
            foreach (var (item, box, kind) in zone.Select(r => ((object)r, r.Box, "line"))
                .Concat(page.Fills.Where(f => f.Color != 0xFFFFFF).Select(f => ((object)f, f.Box, $"fill{f.Color}")))
                .Concat(page.Shapes.Select(s => ((object)s, s.Box, s.Kind.ToString()))))
            {
                var key = (kind, (long)Math.Round(box.Left / 2), (long)Math.Round(box.Top / 2), (long)Math.Round(box.Right / 2), (long)Math.Round(box.Bottom / 2));
                if (!found.TryGetValue(key, out var match)) found[key] = match = new() { Box = box };
                match.Drawn.TryAdd(page.Index, item);
            }
        }

        return [.. found.Values];
    }

    [GeneratedRegex(@"(?<!\d)\d{1,4}(?!\d)")]
    private static partial Regex Digits();
}
