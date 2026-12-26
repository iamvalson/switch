namespace Switch.Core.Conversion.PdfToWord;

/// <summary>Finds tables by their lines or shading.</summary>
internal static class Grids
{
    private const double Near = 3;
    private const int MaxColumns = 60;
    private const int MaxRows = 2000;

    /// <summary>Pieces of line on the same axis, joined together.</summary>
    private sealed record Track(double Position, double From, double To, List<Rule> Parts)
    {
        /// <summary>Part of the range that lines cover, from 0 to 1.</summary>
        public double Cover(double from, double to, bool visible) => to <= from ? 0 : Parts
            .Where(p => !visible || p.Thickness > 0)
            .Select(p => p.Horizontal ? (p.X1, p.X2) : (p.Y1, p.Y2))
            .Sum(p => Math.Max(0, Math.Min(p.Item2, to) - Math.Max(p.Item1, from))) / (to - from);
    }

    public static List<Table> Find(PageContent page)
    {
        var rules = page.Rules.ToList();
        var shading = new List<Fill>();
        foreach (var fill in page.Fills)
        {
            // Shading with text on it can outline a table too, even without lines.
            if (fill.Color == 0xFFFFFF || fill.Box.Height > page.Height * 0.4 || fill.Box.Height < 6 || fill.Box.Width < 12) continue;
            var inside = page.Pieces.Where(p => fill.Box.Holds(p.Box)).ToList();
            if (inside.Count == 0 || IsHighlight(fill, inside) || HasGaps(inside)) continue;
            shading.Add(fill);
            var b = fill.Box;
            rules.Add(new(b.Left, b.Top, b.Right, b.Top, 0, 0, -1));
            rules.Add(new(b.Left, b.Bottom, b.Right, b.Bottom, 0, 0, -1));
            rules.Add(new(b.Left, b.Top, b.Left, b.Bottom, 0, 0, -1));
            rules.Add(new(b.Right, b.Top, b.Right, b.Bottom, 0, 0, -1));
        }

        var across = Join(rules.Where(r => r.Horizontal && r.Length > 4));
        var down = Join(rules.Where(r => !r.Horizontal && r.Length > 4));
        var tables = new List<Table>();
        if ((long)across.Count * down.Count > 4_000_000) return tables;
        foreach (var (h, v) in Connected(across, down))
        {
            if (Build(page, h, v) is not { } table) continue;
            tables.Add(table);
            foreach (var rule in h.Concat(v).SelectMany(t => t.Parts)) page.Used.Add(rule.Source);
            page.Rules.RemoveAll(r => r.Horizontal ? h.Any(t => t.Parts.Contains(r)) : v.Any(t => t.Parts.Contains(r)));
        }

        // A box inside another table's cell can use the same shading, so colours come last.
        foreach (var table in tables)
        {
            foreach (var cell in table.Cells)
            {
                foreach (var fill in page.Fills)
                {
                    if (fill.Box.Intersect(cell.Box) is not { Width: > 0, Height: > 0 } shared || shared.Area < cell.Box.Area * 0.75) continue;
                    if (fill.Box.Area > table.Box.Grow(Near).Area) continue;
                    cell.Fill = fill.Color == 0xFFFFFF ? null : fill.Color;
                }
            }
        }

        page.Fills.RemoveAll(f =>
        {
            var used = tables.Any(t => t.Box.Grow(Near).Holds(f.Box.Left, f.Box.Top) && t.Box.Grow(Near).Holds(f.Box.Right, f.Box.Bottom) &&
                t.Cells.Any(c => f.Box.Intersect(c.Box) is { Width: > 0, Height: > 0 } shared && shared.Area >= c.Box.Area * 0.75));
            if (used) page.Used.Add(f.Source);
            return used;
        });
        return tables;
    }

    /// <summary>A coloured strip no bigger than the words on it, like a marker pen.</summary>
    public static bool IsHighlight(Fill fill, List<Piece> inside)
    {
        var size = inside.Max(p => p.Style.Size);
        return fill.Box.Height <= size * 1.45 && inside.Max(p => p.Baseline) - inside.Min(p => p.Baseline) < size * 0.3 &&
            fill.Box.Width <= Box.Around(inside.Select(p => p.Box)).Width + size * 0.6;
    }

    /// <summary>Whether words on one line are so far apart that they must be in different columns.</summary>
    private static bool HasGaps(List<Piece> pieces) =>
        pieces.GroupBy(p => Math.Round(p.Baseline)).Any(row =>
        {
            var words = row.OrderBy(p => p.Box.Left).ToList();
            return words.Zip(words.Skip(1)).Any(p => p.Second.Box.Left - p.First.Box.Right > p.First.Style.Size * 1.5);
        });

    private static List<Track> Join(IEnumerable<Rule> rules)
    {
        const double SameAxis = 1.6;
        var tracks = new List<Track>();
        List<Rule> axis = [];
        double start = 0;
        foreach (var rule in rules.OrderBy(Position))
        {
            if (axis.Count > 0 && Position(rule) - start > SameAxis) Flush();
            if (axis.Count == 0) start = Position(rule);
            axis.Add(rule);
        }

        Flush();
        return tracks;

        void Flush()
        {
            List<Rule> parts = [];
            double from = 0, to = 0;
            foreach (var rule in axis.OrderBy(From))
            {
                if (parts.Count > 0 && From(rule) > to + Near) Add();
                if (parts.Count == 0) (from, to) = (From(rule), To(rule));
                parts.Add(rule);
                to = Math.Max(to, To(rule));
            }

            Add();
            axis = [];

            void Add()
            {
                if (parts.Count > 0) tracks.Add(new(parts.Average(Position), from, to, parts));
                parts = [];
            }
        }

        static double Position(Rule r) => r.Horizontal ? r.Y1 : r.X1;
        static double From(Rule r) => r.Horizontal ? r.X1 : r.Y1;
        static double To(Rule r) => r.Horizontal ? r.X2 : r.Y2;
    }

    /// <summary>Groups lines that touch each other.</summary>
    private static IEnumerable<(List<Track> Across, List<Track> Down)> Connected(List<Track> across, List<Track> down)
    {
        var parent = Enumerable.Range(0, across.Count + down.Count).ToArray();
        for (var i = 0; i < across.Count; i++)
        {
            for (var k = 0; k < down.Count; k++)
            {
                var (h, v) = (across[i], down[k]);
                if (v.Position >= h.From - Near && v.Position <= h.To + Near && h.Position >= v.From - Near && h.Position <= v.To + Near)
                    parent[Root(i)] = Root(across.Count + k);
            }
        }

        return Enumerable.Range(0, parent.Length).GroupBy(Root)
            .Select(g => (g.Where(i => i < across.Count).Select(i => across[i]).ToList(), g.Where(i => i >= across.Count).Select(i => down[i - across.Count]).ToList()))
            .Where(g => g.Item1.Count >= 2 && g.Item2.Count >= 1).ToList();

        int Root(int i)
        {
            while (parent[i] != i) i = parent[i] = parent[parent[i]];
            return i;
        }
    }

    private static Table? Build(PageContent page, List<Track> h, List<Track> v)
    {
        // Tables are often open at the sides, so the ends of the lines count as edges.
        var x = Merge(v.Select(t => t.Position).Append(h.Min(t => t.From)).Append(h.Max(t => t.To)));
        var y = Merge(h.Select(t => t.Position).Append(v.Min(t => t.From)).Append(v.Max(t => t.To)));
        int columns = x.Length - 1, rows = y.Length - 1;
        if (columns < 1 || rows < 1 || columns > MaxColumns || rows > MaxRows) return null;
        var box = new Box(x[0], y[0], x[^1], y[^1]);

        // Where a line is missing, the cells on both sides are one.
        var wall = new bool[rows, columns + 1];
        var floor = new bool[rows + 1, columns];
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c <= columns; c++) wall[r, c] = c == 0 || c == columns || v.Any(t => Is(t, x[c]) && t.Cover(y[r], y[r + 1], false) >= 0.6);
        }

        for (var r = 0; r <= rows; r++)
        {
            for (var c = 0; c < columns; c++) floor[r, c] = r == 0 || r == rows || h.Any(t => Is(t, y[r]) && t.Cover(x[c], x[c + 1], false) >= 0.6);
        }

        var cells = new List<Cell>();
        var taken = new bool[rows, columns];
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < columns; c++)
            {
                if (taken[r, c]) continue;
                int w = 1, d = 1;
                while (!wall[r, c + w] && !taken[r, c + w]) w++;
                while (r + d < rows && Same(r + d, c, w)) d++;
                for (var i = 0; i < d; i++)
                {
                    for (var k = 0; k < w; k++) taken[r + i, c + k] = true;
                }

                var area = new Box(x[c], y[r], x[c + w], y[r + d]);
                cells.Add(new()
                {
                    Row = r,
                    Column = c,
                    Rows = d,
                    Columns = w,
                    Box = area,
                    Left = Edge(v, area.Left, area.Top, area.Bottom),
                    Right = Edge(v, area.Right, area.Top, area.Bottom),
                    Top = Edge(h, area.Top, area.Left, area.Right),
                    Bottom = Edge(h, area.Bottom, area.Left, area.Right),
                });
            }
        }

        return IsTable() ? new() { X = x, Y = y, Cells = cells, Box = box } : null;

        bool Same(int r, int c, int w)
        {
            if (taken[r, c] || !(c + w == columns || wall[r, c + w]) || !(c == 0 || wall[r, c])) return false;
            for (var k = 0; k < w; k++)
            {
                if (floor[r, c + k] || taken[r, c + k] || k > 0 && wall[r, c + k]) return false;
            }

            return true;
        }

        bool IsTable()
        {
            var inside = page.Pieces.Where(p => box.Holds(p.Box)).ToList();
            var filled = 0;
            var crossing = 0;
            foreach (var cell in cells)
            {
                var own = inside.Where(p => cell.Box.Holds(p.Box)).ToList();
                if (own.Count > 0) filled++;
                crossing += own.Count(p => p.Box.Left < cell.Box.Left - 2 || p.Box.Right > cell.Box.Right + 2);
            }

            if (inside.Count > 0 && crossing > inside.Count * 0.15) return false;
            if (cells.Count == 1) return filled == 1 && box.Area < page.Bounds.Area * 0.5 && box.Height > 8;

            // The lines of a chart look like a table, but with something drawn over them.
            if (page.Shapes.Any(s => s.Kind is ShapeKind.Drawing or ShapeKind.Outline && box.Holds(s.Box) && Math.Max(s.Box.Width, s.Box.Height) > 12)) return false;
            if (filled >= cells.Count * 0.3) return true;
            var header = cells.Where(c => c.Row == 0).All(c => inside.Any(p => c.Box.Holds(p.Box)));
            return filled > 0 && (header || cells.Count == rows * columns);
        }

        static bool Is(Track track, double position) => Math.Abs(track.Position - position) <= Near;

        static Border? Edge(List<Track> tracks, double position, double from, double to)
        {
            foreach (var track in tracks.Where(t => Is(t, position)))
            {
                if (track.Cover(from, to, true) < 0.6) continue;
                var part = track.Parts.Where(p => p.Thickness > 0).MaxBy(p => Math.Min(to, p.Horizontal ? p.X2 : p.Y2) - Math.Max(from, p.Horizontal ? p.X1 : p.Y1))!;
                return new(part.Thickness, part.Color);
            }

            return null;
        }
    }

    private static double[] Merge(IEnumerable<double> positions)
    {
        var merged = new List<double>();
        foreach (var p in positions.Order())
        {
            if (merged.Count == 0 || p - merged[^1] > Near) merged.Add(p);
        }

        return [.. merged];
    }
}
