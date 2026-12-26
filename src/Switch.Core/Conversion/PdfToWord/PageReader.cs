using System.Text.RegularExpressions;

namespace Switch.Core.Conversion.PdfToWord;

/// <summary>Works out how the things on a page belong together: tables, columns, paragraphs and pictures.</summary>
internal sealed partial class PageReader
{
    private readonly PageContent _page;
    private readonly PageLayout _layout;

    /// <summary>Coloured rows that may turn out to belong to a table without lines.</summary>
    private readonly List<Fill> _rowShading = [];

    /// <summary>Lines drawn between columns.</summary>
    private readonly List<Rule> _dividers = [];

    /// <summary>Normal distance between lines for each text size, as a multiple of the size.</summary>
    private readonly Dictionary<double, double> _pitches = [];

    private PageReader(PageContent page) => (_page, _layout) = (page, new(page));

    /// <param name="left">Where text on pages like this one starts.</param>
    /// <param name="right">Where text on pages like this one ends.</param>
    public static PageLayout Read(PageContent page, double left, double right)
    {
        var reader = new PageReader(page);
        var blocks = reader.FindBlocks();
        reader.AddZones(blocks, left, right);
        foreach (var fill in reader._rowShading)
            reader._layout.Floating.Add(new() { Box = fill.Box, Page = page.Index, Turn = page.Turn, Behind = true });
        foreach (var piece in page.Pieces) page.Used.Add(piece.Source);
        return reader._layout;
    }

    /// <summary>Reads a header or footer, which never has columns.</summary>
    public static (List<Block> Blocks, List<Picture> Floating) ReadStrip(PageContent page, double left, double right)
    {
        var reader = new PageReader(page);
        var blocks = reader.Flow(reader.FindBlocks(), left, right);
        foreach (var piece in page.Pieces) page.Used.Add(piece.Source);
        return (blocks, reader._layout.Floating);
    }

    private List<Block> FindBlocks()
    {
        Drawings.FindBullets(_page);
        var tables = Grids.Find(_page);
        Drawings.FindMarks(_page);
        foreach (var fill in _page.Fills.Where(f => f.Color != 0xFFFFFF && f.Box.Height < 60 && _page.Pieces.Any(p => f.Box.Holds(p.Box))).ToList())
        {
            _rowShading.Add(fill);
            _page.Fills.Remove(fill);
        }

        // A tall line with text on both sides separates columns.
        foreach (var rule in _page.Rules.Where(r => !r.Horizontal && r.Length > _page.Height / 8 && r.Thickness < 4).ToList())
        {
            var near = _page.Pieces.FindAll(p => p.Baseline > rule.Y1 && p.Baseline < rule.Y2);
            if (!near.Exists(p => p.Box.Right < rule.X1) || !near.Exists(p => p.Box.Left > rule.X1) || near.Exists(p => p.Box.Left < rule.X1 - 1 && p.Box.Right > rule.X1 + 1)) continue;
            _dividers.Add(rule);
            _page.Used.Add(rule.Source);
            _page.Rules.Remove(rule);
        }

        var pictures = Drawings.FindPictures(_page);
        pictures.AddRange(_page.Cuttings.Select(c => new Picture { Box = c.Box, Data = c.Data, Page = _page.Index }));
        _layout.Floating.AddRange(pictures.Where(p => p.Behind));
        MeasurePitches();

        var rest = _page.Pieces.ToList();
        var blocks = pictures.Where(p => !p.Behind).Cast<Block>().Concat(_page.Rules.Where(r => r.Horizontal).Select(r =>
        {
            _page.Used.Add(r.Source);
            return new Separator(r) { Box = r.Box };
        })).ToList();

        // Two lines right below each other are one, drawn to look raised.
        var lines = blocks.OfType<Separator>().OrderBy(s => s.Rule.Y1).ToList();
        foreach (var (a, b) in lines.Zip(lines.Skip(1)))
        {
            if (b.Rule.Y1 - a.Rule.Y1 < 2.5 && Math.Abs(a.Rule.X1 - b.Rule.X1) < 3 && Math.Abs(a.Rule.X2 - b.Rule.X2) < 3) blocks.Remove(b);
        }

        // Smallest first, so a table inside another table's cell is ready when that cell is filled.
        foreach (var table in tables.OrderBy(t => t.Box.Area))
        {
            var padding = double.MaxValue;
            var contents = new List<(Cell Cell, List<Block> Blocks)>();
            foreach (var cell in table.Cells)
            {
                var pieces = rest.FindAll(p => cell.Box.Holds(p.Box));
                rest.RemoveAll(p => cell.Box.Holds(p.Box));
                var own = blocks.FindAll(b => cell.Box.Holds(b.Box));
                blocks.RemoveAll(b => cell.Box.Holds(b.Box));
                own.AddRange(LinesOf(pieces));
                if (own.Count > 0) padding = Math.Min(padding, own.Min(b => b.Box.Left) - cell.Box.Left);
                contents.Add((cell, own));
            }

            table.Padding = Math.Clamp(padding, 0, 8);
            foreach (var (cell, own) in contents)
            {
                // Text that comes closer to the right side than the padding still has to fit.
                var end = own.Count == 0 ? 0 : own.Max(b => b.Box.Right);
                cell.Blocks = Flow(own, cell.Box.Left + table.Padding, Math.Max(end, cell.Box.Right - table.Padding));
            }

            AlignColumns(table);
            blocks.Add(table);
        }

        blocks.AddRange(LinesOf(rest));
        return blocks;
    }

    private void MeasurePitches()
    {
        foreach (var group in LinesOf(_page.Pieces).GroupBy(l => l.Size))
        {
            var lines = group.OrderBy(l => l.Baseline).ToList();
            var gaps = new List<double>();
            foreach (var line in lines)
            {
                var next = lines.Find(l => l.Baseline > line.Baseline + line.Size * 0.6 && l.Box.Left < line.Box.Right && l.Box.Right > line.Box.Left);
                if (next is not null && next.Baseline - line.Baseline < line.Size * 2.2) gaps.Add((next.Baseline - line.Baseline) / line.Size);
            }

            // Lines inside paragraphs are at least as close as separate ones, so the lower middle is right.
            if (gaps.Count > 0) _pitches[group.Key] = gaps.Order().ElementAt(gaps.Count * 2 / 5);
        }
    }

    /// <summary>Puts pieces on the same line together, except where a wide gap separates them.</summary>
    internal static List<Line> LinesOf(List<Piece> pieces)
    {
        var rows = new List<(double Baseline, double Size, List<Piece> Pieces)>();
        foreach (var piece in pieces.OrderByDescending(p => p.Style.Size).ThenBy(p => p.Baseline))
        {
            var size = piece.Style.Size;
            var best = -1;
            var distance = double.MaxValue;
            var script = false;
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var off = Math.Abs(piece.Baseline - row.Baseline);
                if (off >= distance) continue;
                var raised = size < row.Size * 0.85 && piece.Baseline > row.Baseline - row.Size * 0.65 && piece.Baseline < row.Baseline + row.Size * 0.35 &&
                    row.Pieces.Exists(p => (p.Style.Size * 0.85 > size || p.Style.Script != 0) && piece.Box.Left - p.Box.Right > -row.Size * 0.2 && piece.Box.Left - p.Box.Right < row.Size * 0.2);
                if (off <= Math.Min(size, row.Size) * 0.22 || raised) (best, distance, script) = (i, off, raised);
            }

            if (best < 0) rows.Add((piece.Baseline, size, [piece]));
            else
            {
                var off = rows[best].Baseline - piece.Baseline;
                var small = script && Math.Abs(off) > rows[best].Size * 0.08;
                rows[best].Pieces.Add(small
                    ? piece with { Style = piece.Style with { Script = off > 0 ? 1 : -1, Size = rows[best].Size } }
                    : piece);
            }
        }

        var lines = new List<Line>();
        foreach (var row in rows)
        {
            var sorted = row.Pieces.OrderBy(p => p.Box.Left).ToList();
            var spaces = sorted.Zip(sorted.Skip(1)).Where(p => p.Second.SpaceBefore).Select(p => p.Second.Box.Left - p.First.Box.Right).Where(g => g > 0).Order().ToList();
            var usual = spaces.Count < 4 ? 0 : spaces[spaces.Count / 2];
            var limit = Math.Max(row.Size * 0.95, usual * 2.2);
            var part = new List<Piece>();
            foreach (var piece in sorted)
            {
                if (part.Count > 0)
                {
                    var gap = piece.Box.Left - part[^1].Box.Right;
                    if (piece.Style.Script != part[^1].Style.Script && gap < row.Size * 0.12)
                    {
                        part.Add(piece with { SpaceBefore = false });
                        continue;
                    }

                    if (gap > limit && !(gap < row.Size * 4 && Markers.Read(new([.. part, piece with { SpaceBefore = true }])) is { } m && m.Pieces == part.Count))
                    {
                        lines.Add(new(part));
                        part = [];
                    }
                    else if (gap > row.Size * 0.3 && !piece.SpaceBefore)
                    {
                        part.Add(piece with { SpaceBefore = true });
                        continue;
                    }
                }

                part.Add(piece);
            }

            lines.Add(new(part));
        }

        return ReadRightToLeft(lines);
    }

    /// <summary>Puts the words of Arabic and Hebrew lines in reading order.</summary>
    private static List<Line> ReadRightToLeft(List<Line> lines) => lines.ConvertAll(line =>
    {
        if (line.Pieces.Count < 2 || line.Pieces.Count(p => IsRightToLeft(p.Text)) * 2 <= line.Pieces.Count) return line;
        var pieces = line.Pieces.AsEnumerable().Reverse().ToList();
        for (var i = 1; i < pieces.Count; i++) pieces[i] = pieces[i] with { SpaceBefore = pieces[i - 1].Box.Left - pieces[i].Box.Right > line.Size * 0.12 };
        return new(pieces);
    });

    public static bool IsRightToLeft(string text) => text.Any(c => c is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFC');

    /// <summary>Splits the page into bands: where columns start and end, and the parts in between.</summary>
    private void AddZones(List<Block> blocks, double left, double right)
    {
        if (blocks.Count == 0) return;
        if (blocks.Count > 3 && FindGutter(blocks) is { } gutter)
        {
            var (top, bottom) = (gutter.Top, gutter.Bottom);
            AddZones(blocks.FindAll(b => b.Box.CenterY < top), left, right);
            var middle = blocks.FindAll(b => b.Box.CenterY >= top && b.Box.CenterY <= bottom);
            var parts = Split(middle, gutter.CenterX, 0);
            var columns = new List<Column>();
            for (var i = 0; i < parts.Count; i++)
            {
                var from = parts[i].Min(b => b.Box.Left);
                var to = Math.Max(parts[i].Max(b => b.Box.Right), i == parts.Count - 1 ? right : 0);
                columns.Add(new(i == 0 ? Math.Min(from, left) : from, to, Flow(parts[i], from, to)));
            }

            var divided = _dividers.Any(d => columns.Skip(1).Any(c => Math.Abs(d.X1 - c.Left) < 30) && d.Length > (bottom - top) * 0.6);
            _layout.Zones.Add(new(middle.Min(b => b.Box.Top), columns) { Divided = divided });
            AddZones(blocks.FindAll(b => b.Box.CenterY > bottom), left, right);
            return;
        }

        _layout.Zones.Add(new(blocks.Min(b => b.Box.Top), [new(left, right, Flow(blocks, left, right))]));
    }

    private static List<List<Block>> Split(List<Block> blocks, double at, int depth)
    {
        var parts = new List<List<Block>>();
        foreach (var half in new[] { blocks.FindAll(b => b.Box.CenterX < at), blocks.FindAll(b => b.Box.CenterX >= at) })
        {
            var height = half.Max(b => b.Box.Bottom) - half.Min(b => b.Box.Top);
            if (depth < 3 && half.Count > 3 && FindGutter(half) is { } next && next.Height > height * 0.85 &&
                half.TrueForAll(b => b.Box.Right <= next.Right + 1 || b.Box.Left >= next.Left - 1))
                parts.AddRange(Split(half, next.CenterX, depth + 1));
            else parts.Add(half);
        }

        return parts;
    }

    /// <summary>Finds the tallest empty strip with separate text on both sides, or null when there are no columns.</summary>
    private static Box? FindGutter(List<Block> blocks)
    {
        var lines = blocks.OfType<Line>().ToList();
        if (lines.Count < 8) return null;
        Box? best = null;
        double score = 0;
        var starts = lines.GroupBy(l => Math.Round(l.Box.Left / 2)).Where(g => g.Count() >= 3).Select(g => g.Min(l => l.Box.Left)).Distinct().ToList();
        foreach (var x in starts)
        {
            var width = Math.Max(7, lines.Where(l => Math.Abs(l.Box.Left - x) < 2).Average(l => l.Size) * 0.75);
            var crossing = blocks.Where(b => b.Box.Left < x - 0.5 && b.Box.Right > x - width).OrderBy(b => b.Box.Top).ToList();
            var from = blocks.Min(b => b.Box.Top) - 1;
            foreach (var to in crossing.Select(b => b.Box.Top).Append(blocks.Max(b => b.Box.Bottom) + 1))
            {
                if (to - from > 40) Try(x, width, from, to);
                from = Math.Max(from, crossing.Where(b => b.Box.Top <= to).Select(b => b.Box.Bottom).DefaultIfEmpty(from).Max());
            }
        }

        return best;

        void Try(double x, double width, double from, double to)
        {
            var band = lines.FindAll(l => l.Box.CenterY > from && l.Box.CenterY < to);
            var left = band.FindAll(l => l.Box.Right <= x - width + 0.5);
            var right = band.FindAll(l => l.Box.Left >= x - 0.5);
            if (left.Count < 4 || right.Count < 4) return;

            // What stands above only one of the columns goes before them.
            var start = Math.Max(left.Min(l => l.Box.Top), right.Min(l => l.Box.Top));
            var alone = band.FindAll(l => l.Box.Bottom < start);
            var above = alone.Select(l => l.Box.Bottom).DefaultIfEmpty(from).Max();
            var usual = band.GroupBy(l => l.Size).MaxBy(g => g.Count())!.Key;
            if (start - above > 3 && alone.TrueForAll(l => l.Size > usual * 1.1)) from = Math.Max(from, (start + above) / 2);
            left = left.FindAll(l => l.Box.CenterY > from);
            right = right.FindAll(l => l.Box.CenterY > from);
            if (left.Count < 4 || right.Count < 4) return;

            // In a table, the rows on both sides line up. Real columns have lines of running text or go their own way.
            var (few, many) = left.Count < right.Count ? (left, right) : (right, left);
            var level = few.Count(l => many.Exists(m => Math.Abs(m.Baseline - l.Baseline) < 1.5)) / (double)few.Count;
            if (!(IsProse(left) && IsProse(right)) && !(level < 0.5 && few.Count >= 5)) return;
            var height = Math.Min(left.Max(l => l.Box.Bottom), right.Max(l => l.Box.Bottom)) - from;
            var value = height * few.Count;
            if (value <= score) return;
            (score, best) = (value, new(left.Max(l => l.Box.Right), from, x, to));
        }

        static bool IsProse(List<Line> lines)
        {
            var width = lines.Max(l => l.Box.Right) - lines.Min(l => l.Box.Left);
            return width > 90 && lines.Average(l => l.Length) > 18 && lines.Count(l => l.Box.Width > width * 0.7) >= lines.Count * 0.5;
        }
    }

    /// <summary>Turns lines and other blocks between two edges into paragraphs and tables, in reading order.</summary>
    private List<Block> Flow(List<Block> blocks, double left, double right)
    {
        var result = new List<Block>();
        var lines = blocks.OfType<Line>().ToList();
        var others = blocks.Where(b => b is not Line).ToList();

        // Text next to a picture runs around it.
        foreach (var picture in others.OfType<Picture>().ToList())
        {
            var beside = lines.Where(l => Math.Min(l.Box.Bottom, picture.Box.Bottom) - Math.Max(l.Box.Top, picture.Box.Top) > l.Box.Height * 0.5).ToList();
            if (beside.Count == 0) continue;
            picture.Beside = true;
            var below = lines.Where(l => l.Box.Top > picture.Box.Bottom - l.Box.Height * 0.5 && l.Box.Left < picture.Box.Right && l.Box.Right > picture.Box.Left)
                .Select(l => l.Box.Top).DefaultIfEmpty(picture.Box.Bottom).Min();
            picture.Room = Math.Clamp(below - picture.Box.Bottom - 2, 0, 12);
            _layout.Floating.Add(picture);
            others.Remove(picture);
        }

        var rows = new List<List<Line>>();
        foreach (var line in lines.OrderBy(l => l.Baseline))
        {
            if (rows.Count > 0 && line.Baseline - rows[^1][0].Baseline < Math.Min(line.Size, rows[^1][0].Size) * 0.35) rows[^1].Add(line);
            else rows.Add([line]);
        }

        foreach (var row in rows) row.Sort((a, b) => a.Box.Left.CompareTo(b.Box.Left));
        foreach (var table in FindOpenTables(rows, others, left, right)) others.Add(table);

        var pending = new List<List<Line>>();
        var queue = new Queue<Block>(others.OrderBy(b => b.Box.CenterY));
        foreach (var row in rows)
        {
            while (queue.Count > 0 && queue.Peek().Box.CenterY < row[0].Box.CenterY) Insert(queue.Dequeue());
            pending.Add(row);
        }

        while (queue.Count > 0) Insert(queue.Dequeue());
        Finish();
        return Separate(result, left);

        void Insert(Block block)
        {
            Finish();
            result.Add(block);
        }

        void Finish()
        {
            if (pending.Count > 0) result.AddRange(new ParagraphReader(pending, left, right, _pitches).Read());
            pending = [];
        }
    }

    /// <summary>Attaches lines across the page to the paragraphs they're next to, as Word does.</summary>
    private static List<Block> Separate(List<Block> blocks, double left)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is not Separator line) continue;
            if (i > 0 && blocks[i - 1] is Paragraph { Below: null } above && line.Rule.Y1 - above.Box.Bottom < 28 && Fits(above)) above.Below = line.Rule;
            else if (i + 1 < blocks.Count && blocks[i + 1] is Paragraph { Above: null } below && below.Box.Top - line.Rule.Y1 < 28 && Fits(below)) below.Above = line.Rule;
            else continue;
            blocks.RemoveAt(i--);

            // Word draws the line as wide as the paragraph.
            bool Fits(Paragraph p) => Math.Abs(Math.Max(left, p.Left + Math.Min(0, p.FirstLine)) - line.Rule.X1) < 12 && Math.Abs(p.Right - line.Rule.X2) < 12;
        }

        return blocks;
    }

    /// <summary>Finds tables without lines around the cells, by text that lines up in columns. Takes their rows out of the list.</summary>
    private List<Table> FindOpenTables(List<List<Line>> rows, List<Block> others, double left, double right)
    {
        var tables = new List<Table>();
        var kept = new List<List<Line>>();
        for (var i = 0; i < rows.Count;)
        {
            var found = rows[i].Count > 1 ? Grow(i) : null;
            if (found is not var (count, columns))
            {
                kept.Add(rows[i++]);
                continue;
            }

            // Next to a cell with two lines, the others can be centred, so its first line comes before them.
            var body = rows.GetRange(i, count);
            while (kept.Count > 0 && kept[^1].Count == 1 && body[0][0].Baseline - kept[^1][0].Baseline < body[0][0].Size * 0.95 &&
                columns.Count(c => kept[^1][0].Box.Left < c.Right && kept[^1][0].Box.Right > c.Left) == 1)
            {
                body.Insert(0, kept[^1]);
                kept.RemoveAt(kept.Count - 1);
            }

            tables.Add(Build(body, columns));
            i += count;
        }

        rows.Clear();
        rows.AddRange(kept);
        return tables;

        (int Count, List<(double Left, double Right)> Columns)? Grow(int start)
        {
            List<(double Left, double Right)> columns = [.. rows[start].Select(l => (l.Box.Left, l.Box.Right))];
            var (end, full) = (start + 1, 1);
            for (var i = start + 1; i < rows.Count; i++)
            {
                var row = rows[i];
                var gap = row[0].Baseline - rows[i - 1][0].Baseline;
                var size = rows[i - 1][0].Size;
                if (gap > size * 3.5 || others.Exists(b => b is not Separator && b.Box.CenterY > rows[i - 1][0].Baseline && b.Box.CenterY < row[0].Baseline)) break;
                var next = Merge(columns, row);
                if (row.Count == 1)
                {
                    if (gap < size * 0.95 && next.Count >= columns.Count)
                    {
                        // The second line of a cell next to others that are centred.
                        columns = next;
                        continue;
                    }

                    // Only the rest of a cell can stand alone, and only right below it.
                    var inOne = columns.Count(c => row[0].Box.Left < c.Right && row[0].Box.Right > c.Left) <= 1;
                    if (!inOne || next.Count < columns.Count || gap > size * 1.6 || row[0].Box.Left < columns[1].Left - 2) break;
                    continue;
                }

                if (next.Count < 2 || next.Count < columns.Count * 0.7) break;
                (columns, end) = (next, i + 1);
                full++;
            }

            // Rows of the last cell can still follow.
            while (end < rows.Count && rows[end].Count == 1 && rows[end][0].Box.Left >= columns[1].Left - 2 && columns.Count >= 2 &&
                rows[end][0].Baseline - rows[end - 1][0].Baseline < rows[end][0].Size * 1.5) end++;
            var body = rows.GetRange(start, end - start);
            if (full < 2 || full < 3 && columns.Count < 3) return null;
            var used = columns.Count(c => body.Count(r => r.Exists(l => l.Box.Left < c.Right && l.Box.Right > c.Left)) >= 2);
            return used < Math.Max(2, columns.Count * 0.6) ? null : (end - start, columns);
        }

        static List<(double Left, double Right)> Merge(List<(double Left, double Right)> columns, List<Line> row)
        {
            var merged = new List<(double Left, double Right)>();
            foreach (var (from, to) in columns.Concat(row.Select(l => (l.Box.Left, l.Box.Right))).OrderBy(c => c.Item1))
            {
                if (merged.Count > 0 && from < merged[^1].Right + 3) merged[^1] = (merged[^1].Left, Math.Max(merged[^1].Right, to));
                else merged.Add((from, to));
            }

            return merged;
        }

        Table Build(List<List<Line>> body, List<(double Left, double Right)> columns)
        {
            // A row without anything in the first column continues the one above it.
            var groups = new List<List<List<Line>>>();
            foreach (var row in body)
            {
                var gap = groups.Count == 0 ? 0 : row[0].Baseline - groups[^1][^1][0].Baseline;
                var continues = groups.Count > 0 && (gap < row[0].Size * 0.95 ||
                    row[0].Box.Left > columns[0].Right && gap < row[0].Size * 1.6 && groups[^1].Exists(r => r[0].Box.Left <= columns[0].Right));
                if (continues) groups[^1].Add(row);
                else groups.Add([row]);
            }

            const double Padding = 4;
            var tableRight = Math.Max(columns[^1].Right + Padding, Math.Min(right, columns[^1].Right + 200));
            double[] x = [columns[0].Left - Padding, .. columns.Zip(columns.Skip(1), (a, b) => Math.Max((a.Right + b.Left) / 2, b.Left - Padding * 2)), tableRight];
            var y = new List<double> { groups[0][0].Min(l => l.Box.Top) - 1 };
            for (var i = 1; i < groups.Count; i++) y.Add((groups[i - 1][^1].Max(l => l.Box.Bottom) + groups[i][0].Min(l => l.Box.Top)) / 2);
            y.Add(groups[^1][^1].Max(l => l.Box.Bottom) + 1);

            var box = new Box(columns[0].Left - Padding, y[0], tableRight, y[^1]);
            var borders = others.OfType<Separator>().Where(s => s.Rule.Y1 > box.Top - 8 && s.Rule.Y1 < box.Bottom + 8 &&
                Math.Min(s.Rule.X2, box.Right) - Math.Max(s.Rule.X1, box.Left) > columns[^1].Right * 0.2).ToList();
            others.RemoveAll(b => borders.Contains(b));
            foreach (var (from, to) in borders.Select(b => (b.Rule.X1, b.Rule.X2)))
            {
                // The lines show how wide the table really is.
                if (from < x[0] && from > x[0] - 30) x[0] = from;
                if (to > columns[^1].Right && to < x[^1] + 30) x[^1] = Math.Max(to, columns[^1].Right + 1);
            }

            box = new(x[0], y[0], x[^1], y[^1]);
            var cells = new List<Cell>();
            for (var r = 0; r < groups.Count; r++)
            {
                for (var c = 0; c < columns.Count; c++)
                {
                    var area = new Box(x[c], y[r], x[c + 1], y[r + 1]);
                    var own = groups[r].SelectMany(row => row).Where(l => l.Box.Left < columns[c].Right && l.Box.Right > columns[c].Left).Cast<Block>().ToList();
                    var shade = _rowShading.Find(f => f.Box.Holds(area) || own.Count > 0 && f.Box.Holds(own[0].Box));
                    var cell = new Cell
                    {
                        Row = r,
                        Column = c,
                        Box = area,
                        Fill = shade?.Color,
                        Top = Line(area, y[r]),
                        Bottom = Line(area, y[r + 1]),
                    };
                    if (own.Count > 0) cell.Blocks = Flow(own, Math.Min(columns[c].Left, area.Left + Padding), Math.Max(area.Right - Padding, own.Max(l => l.Box.Right)));
                    cells.Add(cell);
                }
            }

            foreach (var fill in _rowShading.Where(f => f.Box.Overlaps(box)).ToList())
            {
                _page.Used.Add(fill.Source);
                _rowShading.Remove(fill);
            }

            var table = new Table { X = x, Y = [.. y], Cells = cells, Box = box, Padding = Padding };
            AlignColumns(table);
            return table;

            Border? Line(Box area, double at) => borders
                .Where(b => Math.Abs(b.Rule.Y1 - at) < 8 && b.Rule.X1 < area.CenterX && b.Rule.X2 > area.CenterX)
                .Select(b => new Border(b.Rule.Thickness, b.Rule.Color)).FirstOrDefault();
        }
    }

    /// <summary>One cell can't tell how it's aligned, but together the cells of a column can.</summary>
    private static void AlignColumns(Table table)
    {
        for (var c = 0; c < table.X.Length - 1; c++)
        {
            var paragraphs = table.Cells.Where(x => x.Column == c && x.Columns == 1 && (x.Row > 0 || table.Y.Length < 4))
                .SelectMany(x => x.Blocks).OfType<Paragraph>().ToList();
            var lines = paragraphs.SelectMany(p => p.Lines).ToList();
            if (paragraphs.Count < 2 || Spread(lines, l => l.Box.Width) < 2) continue;
            Alignment? align = Spread(lines, l => l.Box.Left) < 2 ? Alignment.Left
                : Spread(lines, l => l.Box.Right) < 2 ? Alignment.Right
                : Spread(lines, l => l.Box.CenterX) < 2 ? Alignment.Center : null;
            if (align is null) continue;
            foreach (var p in paragraphs.Where(p => p.Align != Alignment.Justify))
            {
                p.Align = align.Value;
                p.FirstLine = 0;
                if (align != Alignment.Left) p.Left = table.X[c] + table.Padding;
            }
        }

        static double Spread(List<Line> lines, Func<Line, double> value) => lines.Max(value) - lines.Min(value);
    }

    [GeneratedRegex(@"^[.·…_]+$")]
    private static partial Regex Dots();

    /// <summary>Joins separate parts of one line with tabs, and replaces rows of dots by a dotted tab.</summary>
    internal static Line WithTabs(List<Line> parts, double right)
    {
        var pieces = new List<Piece>();
        for (var i = 0; i < parts.Count; i++)
        {
            var own = parts[i].Pieces;
            for (var k = 0; k < own.Count; k++) pieces.Add(k == 0 && i > 0 ? own[k] with { Tab = Stop(parts[i], false) } : own[k]);
        }

        for (var i = 0; i < pieces.Count; i++)
        {
            var end = i;
            var dots = 0;
            while (end < pieces.Count && Dots().IsMatch(pieces[end].Text)) dots += pieces[end++].Text.Length;
            if (dots < 5 && !(dots > 0 && pieces.Skip(i).Take(end - i).Any(p => p.Text.Contains('…')) && dots > 2)) continue;
            if (i == 0 || end == pieces.Count) break;
            pieces[end] = pieces[end] with { Tab = new(pieces[^1].Box.Right, true, true) };
            pieces.RemoveRange(i, end - i);
        }

        return new(pieces);

        TabStop Stop(Line part, bool dots) =>
            right - part.Box.Right < 4 ? new(part.Box.Right, true, dots) : new(part.Box.Left, false, dots);
    }
}
