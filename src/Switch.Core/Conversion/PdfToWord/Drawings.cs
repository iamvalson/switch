using System.Text.RegularExpressions;

namespace Switch.Core.Conversion.PdfToWord;

/// <summary>Makes sense of what is drawn on a page: bullets, underlines, highlights and pictures.</summary>
internal static partial class Drawings
{
    private const double Cell = 3;

    /// <summary>Turns small dots and squares in front of text into real bullets.</summary>
    public static void FindBullets(PageContent page)
    {
        var found = new List<Piece>();
        foreach (var (box, kind, source) in page.Shapes.Select(s => (s.Box, s.Kind, s.Source)).Concat(page.Fills.Select(f => (f.Box, (ShapeKind)(-1), f.Source))).ToList())
        {
            if (kind is ShapeKind.Image or ShapeKind.Text || box.Width is < 1.2 or > 9 || box.Height < 1.2 || Math.Abs(box.Width - box.Height) > 0.8) continue;
            var next = page.Pieces
                .Where(p => p.Box.Left >= box.Right - 0.5 && p.Box.Left - box.Right < p.Style.Size * 3 && box.Height < p.Style.Size * 0.8 &&
                    box.CenterY > p.Baseline - p.Style.Size * 0.75 && box.CenterY < p.Baseline + p.Style.Size * 0.1)
                .MinBy(p => p.Box.Left);
            if (next is null || page.Pieces.Any(p => p.Box.Right <= box.Left + 1 && box.Left - p.Box.Right < p.Style.Size * 2 && Math.Abs(p.Baseline - next.Baseline) < 1)) continue;
            var text = (int)kind == -1 ? "▪" : kind == ShapeKind.Outline ? "◦" : "•";
            found.Add(new(text, box, next.Baseline, next.Style with { Underline = false, Link = null, Bold = false, Italic = false }));
            page.Used.Add(source);
        }

        page.Shapes.RemoveAll(s => page.Used.Contains(s.Source) && s.Box.Width <= 9 && found.Any(f => f.Box == s.Box));
        page.Fills.RemoveAll(f => page.Used.Contains(f.Source) && found.Any(b => b.Box == f.Box));
        page.Pieces.AddRange(found);
        foreach (var bullet in found)
        {
            var next = page.Pieces.FindIndex(p => p.Box.Left > bullet.Box.Left && Math.Abs(p.Baseline - bullet.Baseline) < 0.5 && p.Box.Left - bullet.Box.Right < p.Style.Size * 3);
            if (next >= 0) page.Pieces[next] = page.Pieces[next] with { SpaceBefore = true };
        }
    }

    /// <summary>Turns lines under or through words, and coloured strips behind them, into formatting.</summary>
    public static void FindMarks(PageContent page)
    {
        foreach (var rule in page.Rules.Where(r => r.Horizontal && r.Thickness <= 2.5).ToList())
        {
            var on = page.Pieces.FindAll(p => rule.Y1 > p.Baseline - p.Style.Size * 0.45 && rule.Y1 < p.Baseline + p.Style.Size * 0.3 &&
                Math.Min(p.Box.Right, rule.X2) - Math.Max(p.Box.Left, rule.X1) > Math.Min(p.Box.Width * 0.3, 3));
            if (on.Count == 0) continue;
            var words = Box.Around(on.Select(p => p.Box));
            var size = on[0].Style.Size;
            if (rule.X1 < words.Left - size || rule.X2 > words.Right + size) continue; // a line across the page
            Mark(on, rule.X1, rule.X2, p => rule.Y1 > p.Baseline - p.Style.Size * 0.05 ? p.Style with { Underline = true } : p.Style with { Strike = true });
            page.Used.Add(rule.Source);
            page.Rules.Remove(rule);
        }

        foreach (var fill in page.Fills.Where(f => f.Color != 0xFFFFFF).ToList())
        {
            var on = page.Pieces.FindAll(p => fill.Box.Overlaps(p.Box) && fill.Box.Top < p.Baseline - p.Style.Size * 0.3 && fill.Box.Bottom > p.Baseline - p.Style.Size * 0.3);
            if (on.Count == 0 || !Grids.IsHighlight(fill, on)) continue;
            Mark(on, fill.Box.Left, fill.Box.Right, p => p.Style with { Highlight = fill.Color });
            page.Used.Add(fill.Source);
            page.Fills.Remove(fill);
        }

        void Mark(List<Piece> on, double from, double to, Func<Piece, TextStyle> style)
        {
            foreach (var piece in on)
            {
                var at = page.Pieces.IndexOf(piece);
                page.Pieces.RemoveAt(at);
                page.Pieces.InsertRange(at, piece.Split(from, to).Select(x => x.Covered ? x.Piece with { Style = style(x.Piece) } : x.Piece));
            }
        }
    }

    /// <summary>
    /// Groups everything still drawn on the page into pictures. Labels inside a chart or on a photo stay
    /// part of the picture and are taken out of the text.
    /// </summary>
    public static List<Picture> FindPictures(PageContent page)
    {
        var fills = page.Fills.Where(f => f.Color != 0xFFFFFF).ToList();
        var stubs = page.Rules.Where(r => !r.Horizontal || r.Length < 30).ToList();
        var parts = page.Shapes.Select(s => (s.Box, s.Kind))
            .Concat(fills.Select(f => (f.Box, ShapeKind.Drawing)))
            .Concat(stubs.Select(r => (r.Box.Grow(Math.Max(0.2, r.Thickness / 2)), ShapeKind.Outline))).ToList();
        var pictures = new List<Picture>();
        foreach (var group in Cluster(page, parts))
        {
            var box = Box.Around(group.Select(g => g.Box)).Intersect(page.Bounds);
            if (box.Width < 1 || box.Height < 1) continue;
            var drawing = group.Count(g => g.Kind is ShapeKind.Drawing or ShapeKind.Outline);
            var images = group.Any(g => g.Kind == ShapeKind.Image);

            // The long lines of a chart belong to it.
            if (drawing > 0)
            {
                foreach (var rule in page.Rules.Where(r => r.Horizontal && r.Length >= 30 && r.Box.Grow(0.1).Overlaps(box.Grow(2)) &&
                    r.X1 > box.Left - box.Width * 0.3 && r.X2 < box.Right + box.Width * 0.3).ToList())
                {
                    if (drawing < 2 && !images) break;
                    box = box.Union(rule.Box);
                    page.Rules.Remove(rule);
                }
            }

            var inside = page.Pieces.Where(p => box.Holds(p.Box)).ToList();
            if (inside.Count > 0)
            {
                var lines = inside.GroupBy(p => Math.Round(p.Baseline / 3)).Count();
                var letters = inside.Sum(p => p.Text.Length);
                var labels = letters < 500 && letters < lines * 30 && box.Area < page.Bounds.Area * 0.6 && (drawing >= 3 || images);
                if (labels)
                {
                    page.Pieces.RemoveAll(inside.Contains);
                    if (drawing >= 3) box = TakeLabels(page, box);
                }
            }
            else if (drawing >= 3 && box.Width > 60 && box.Height > 40) box = TakeLabels(page, box);

            pictures.Add(new() { Box = box, Page = page.Index, Turn = page.Turn, Behind = page.Pieces.Any(p => box.Holds(p.Box)) });
        }

        page.Rules.RemoveAll(r => !r.Horizontal || r.Length < 30 || pictures.Any(p => !p.Behind && p.Box.Grow(1).Holds(r.Box)));
        return pictures;
    }

    /// <summary>Adds the short texts around a chart, such as the numbers along its sides.</summary>
    private static Box TakeLabels(PageContent page, Box box)
    {
        for (var round = 0; round < 2; round++)
        {
            var near = page.Pieces.GroupBy(p => Math.Round(p.Baseline / 2)).SelectMany(row =>
            {
                // Words next to each other are one label.
                var labels = new List<List<Piece>>();
                foreach (var p in row.OrderBy(p => p.Box.Left))
                {
                    if (labels.Count > 0 && p.Box.Left - labels[^1][^1].Box.Right < p.Style.Size) labels[^1].Add(p);
                    else labels.Add([p]);
                }

                return labels;
            }).Where(label =>
            {
                var area = Box.Around(label.Select(p => p.Box));
                var text = string.Join(' ', label.Select(p => p.Text));
                return text.Length <= 25 && !Caption().IsMatch(text) && area.Overlaps(box.Grow(9)) &&
                    area.Left > box.Left - 70 && area.Right < box.Right + 70;
            }).ToList();
            if (near.Count < 2) break;
            foreach (var label in near)
            {
                box = box.Union(Box.Around(label.Select(p => p.Box)));
                page.Pieces.RemoveAll(label.Contains);
            }
        }

        return box.Intersect(page.Bounds);
    }

    /// <summary>Puts parts that touch or nearly touch together. Outlines only count along their edge.</summary>
    private static IEnumerable<List<(Box Box, ShapeKind Kind)>> Cluster(PageContent page, List<(Box Box, ShapeKind Kind)> parts)
    {
        int columns = (int)(page.Width / Cell) + 3, rows = (int)(page.Height / Cell) + 3;
        if ((long)columns * rows > 20_000_000) return [parts];
        var owner = new int[columns * rows];
        var parent = Enumerable.Range(0, parts.Count + 1).ToArray();
        for (var i = 0; i < parts.Count; i++)
        {
            var b = parts[i].Box.Grow(1);
            int left = Column(b.Left), right = Column(b.Right), top = Row(b.Top), bottom = Row(b.Bottom);
            var hollow = parts[i].Kind == ShapeKind.Outline;
            for (var y = top; y <= bottom; y++)
            {
                for (var x = left; x <= right; x++)
                {
                    if (hollow && y > top && y < bottom && x > left && x < right)
                    {
                        x = right - 1;
                        continue;
                    }

                    ref var cell = ref owner[y * columns + x];
                    if (cell == 0) cell = i + 1;
                    else parent[Root(cell)] = Root(i + 1);
                }
            }
        }

        return parts.Select((p, i) => (Part: p, Root: Root(i + 1))).GroupBy(p => p.Root).Select(g => g.Select(p => p.Part).ToList());

        int Column(double x) => Math.Clamp((int)(x / Cell) + 1, 0, columns - 1);
        int Row(double y) => Math.Clamp((int)(y / Cell) + 1, 0, rows - 1);
        int Root(int i)
        {
            while (parent[i] != i) i = parent[i] = parent[parent[i]];
            return i;
        }
    }

    [GeneratedRegex(@"^(Fig|Table|Chart|Source|Note|Image|Photo)", RegexOptions.IgnoreCase)]
    private static partial Regex Caption();
}
