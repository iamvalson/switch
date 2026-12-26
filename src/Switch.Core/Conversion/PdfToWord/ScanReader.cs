using System.Text.RegularExpressions;
using ImageMagick;

namespace Switch.Core.Conversion.PdfToWord;

/// <summary>Reads a page that is a picture: its text, the lines of tables, and the pictures on it.</summary>
internal static partial class ScanReader
{
    private const double Dpi = 300;
    private const double Scale = Dpi / 72;
    private const double Bold = 1.33; // how much thicker strokes are than usual
    private const int Tile = 12; // pixels, about a millimetre
    private static readonly string[] Candidates = [Fonts.Serif, Fonts.Sans, "Calibri"];

    /// <summary>A piece of text with the box tightly around its ink, in points.</summary>
    private sealed record Found(string Text, Box Box, int Line, bool SpaceBefore)
    {
        public double Weight { get; set; }
        public int Color { get; set; }

        /// <summary>Light text on a dark background.</summary>
        public bool Light { get; set; }
    }

    /// <summary>Whether the page needs reading as a picture, because it hardly has text of its own.</summary>
    public static bool Suits(PageContent page)
    {
        var letters = page.Pieces.Sum(p => p.Text.Length);
        if (page.Garbled > 0.3 && letters > 0) return true;
        var drawn = page.Shapes.Count > 0 || page.Fills.Exists(f => f.Color != 0xFFFFFF);
        if (letters == 0) return drawn;
        var picture = page.Shapes.Where(s => s.Kind == ShapeKind.Image).Select(s => s.Box.Area).DefaultIfEmpty().Max();
        return letters < 150 && picture > page.Bounds.Area * 0.5;
    }

    /// <summary>
    /// Returns the page as read from its picture, or null if that finds nothing the page doesn't already have.
    /// </summary>
    public static PageContent? Read(PdfFile pdf, PageContent page, CancellationToken cancel)
    {
        // Text a scanner added is as good as what Windows recognises, and works in every language.
        var known = page.Invisible.Sum(p => p.Text.Length) > 40 && page.Garbled < 0.3;
        if (!known && !TextRecognizer.Available) return null;

        var picture = pdf.RenderPart(page.Index, page.Turn, page.Bounds, Dpi);
        try
        {
            return Read(page, ref picture, known, cancel);
        }
        finally
        {
            picture.Dispose();
        }
    }

    private static PageContent? Read(PageContent page, ref MagickImage picture, bool known, CancellationToken cancel)
    {
        var turn = 0;
        List<Found> words;
        if (known) words = [.. page.Invisible.Select(p => new Found(p.Text, p.Box, (int)Math.Round(p.Baseline * 4), p.SpaceBefore))];
        else
        {
            var (best, angle) = Recognize(picture, cancel);
            if (Score(best) < 60 || OddShare(best) > 0.08)
            {
                // Perhaps it was scanned sideways or upside down.
                foreach (var quarter in new[] { 1, 3, 2 })
                {
                    if (Score(best) >= 60 && OddShare(best) < 0.02) break;
                    using var turned = (MagickImage)picture.Clone();
                    turned.Rotate(quarter * 90);
                    var (other, otherAngle) = Recognize(turned, cancel);
                    if (Score(other) > Score(best) * 1.5 + 5 || Score(other) > Score(best) && OddShare(other) < OddShare(best) / 3) (best, angle, turn) = (other, otherAngle, quarter);
                }

                if (turn != 0) picture.Rotate(turn * 90);
            }

            if (Math.Abs(angle) is > 0.4 and < 30)
            {
                var straight = Straighten(picture, angle);
                picture.Dispose();
                picture = straight;
                (best, _) = Recognize(picture, cancel);
            }

            words = best;
        }

        var ink = new InkMap(picture);
        if (words.Sum(w => w.Text.Length) < 2)
        {
            // Without text the page stays a picture, unless there's nothing on it.
            return ink.IsBlank && page.Pieces.Count == 0 ? new(page.Index, page.Width, page.Height) { Turn = page.Turn } : null;
        }

        if (page.Garbled < 0.3 && words.Sum(w => w.Text.Length) < page.Pieces.Sum(p => p.Text.Length) * 1.5) return null;
        var result = new PageContent(page.Index, picture.Width / Scale, picture.Height / Scale) { Turn = (page.Turn + turn) % 4 };
        result.Rules = FindRules();
        if (result.Rules.Count > 0)
        {
            ink.Erase(result.Rules);
            if (!known)
            {
                // Windows skips words that touch a line, such as underlined ones, so it reads the page again without the lines.
                var again = Recognize(ink.Gray, (int)picture.Width, (int)picture.Height, cancel).Words;
                var next = again.Select(w => w.Line).DefaultIfEmpty().Max() + 1;
                again.AddRange(words.Where(w => !again.Exists(a => a.Box.Overlaps(w.Box))).Select(w => w with { Line = w.Line + next }).ToList());
                words = again;
                result.Rules = FindRules();
            }
        }

        foreach (var word in words)
        {
            word.Light = ink.IsLight(word.Box);
            (word.Weight, word.Color) = ink.Look(word.Box, word.Light);
        }

        CutPictures(result, picture, ink, words);
        result.Pieces = Style(words);
        return result;

        // A row of letters can look like a line, but a line is never in the middle of a word.
        List<Rule> FindRules()
        {
            var rules = ink.FindRules();
            rules.RemoveAll(r => r.Horizontal && words.Exists(w => r.Y1 > w.Box.Top - 0.5 && r.Y1 < w.Box.Bottom - w.Box.Height * (w.Text.Any(Descends) ? 0.3 : 0.1) && r.X1 < w.Box.Right && r.X2 > w.Box.Left));
            return rules;
        }
    }

    /// <summary>Turns the picture back by a small angle, keeping its size.</summary>
    private static MagickImage Straighten(MagickImage picture, double angle)
    {
        int width = (int)picture.Width, height = (int)picture.Height;
        var from = picture.GetPixels().ToByteArray(PixelMapping.RGB)!;
        var to = new byte[from.Length];
        var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
        double middleX = width / 2.0, middleY = height / 2.0;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                double dx = x - middleX, dy = y - middleY;
                double sourceX = middleX + dx * cos - dy * sin, sourceY = middleY + dx * sin + dy * cos;
                int left = (int)Math.Floor(sourceX), top = (int)Math.Floor(sourceY), at = (y * width + x) * 3;
                if (left < 0 || top < 0 || left >= width - 1 || top >= height - 1)
                {
                    to[at] = to[at + 1] = to[at + 2] = 255;
                    continue;
                }

                // Blends the four nearest pixels.
                int right = (int)((sourceX - left) * 256), down = (int)((sourceY - top) * 256), p = (top * width + left) * 3, below = p + width * 3;
                for (var c = 0; c < 3; c++)
                {
                    var upper = from[p + c] * (256 - right) + from[p + 3 + c] * right;
                    var lower = from[below + c] * (256 - right) + from[below + 3 + c] * right;
                    to[at + c] = (byte)((upper * (256 - down) + lower * down) >> 16);
                }
            }
        }

        return new(to, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGB));
    }

    private static int Score(List<Found> words) => words.Where(w => w.Text.Length > 2 && w.Text.All(char.IsLetter) && w.Box.Width > w.Box.Height).Sum(w => w.Text.Length);

    /// <summary>How much of the text is in words with capitals in the middle, which is what upside-down text is read as.</summary>
    private static double OddShare(List<Found> words)
    {
        var letters = words.Where(w => w.Text.Length > 2 && w.Text.All(char.IsLetter)).ToList();
        var odd = letters.Where(w => w.Text.Skip(1).Any(char.IsUpper) && w.Text.Any(char.IsLower)).Sum(w => w.Text.Length);
        return odd / Math.Max(1.0, letters.Sum(w => w.Text.Length));
    }

    private static (List<Found> Words, double Angle) Recognize(MagickImage picture, CancellationToken cancel)
    {
        return Recognize(GrayOf(picture.GetPixels().ToByteArray(PixelMapping.RGB)!), (int)picture.Width, (int)picture.Height, cancel);
    }

    private static byte[] GrayOf(byte[] pixels)
    {
        var gray = new byte[pixels.Length / 3];
        for (int i = 0, p = 0; i < gray.Length; i++, p += 3) gray[i] = (byte)((pixels[p] * 54 + pixels[p + 1] * 183 + pixels[p + 2] * 19) >> 8);
        return gray;
    }

    private static (List<Found> Words, double Angle) Recognize(byte[] gray, int width, int height, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var read = TextRecognizer.Read(gray, width, height, cancel);
        var words = new List<Found>();
        for (var i = 0; i < read.Lines.Count; i++)
        {
            foreach (var word in read.Lines[i])
            {
                if (word.Text.Length == 0) continue;
                var box = new Box(word.Box.Left / Scale, word.Box.Top / Scale, word.Box.Right / Scale, word.Box.Bottom / Scale);
                if (words.Count > 0 && words[^1] is var before && before.Line == i && ",.;:!?%)".Contains(word.Text[0]) && box.Left - before.Box.Right < before.Box.Height * 0.4)
                {
                    // A comma or full stop belongs to the word before it.
                    words[^1] = before with { Text = FixNumber(before.Text + word.Text), Box = before.Box.Union(box) };
                    continue;
                }

                words.Add(new(FixNumber(word.Text), box, i, true));
            }
        }

        return (words, read.Angle);
    }

    /// <summary>In numbers, "O" and "l" are really zero and one.</summary>
    internal static string FixNumber(string word)
    {
        if (!NumberLike().IsMatch(word) || !word.Any(char.IsDigit)) return word;
        return string.Concat(word.Select((c, i) => c switch
        {
            'O' or 'o' => '0',
            'l' or 'I' => '1',
            _ => c,
        }));
    }

    [GeneratedRegex(@"^[N₦$€£(+-]*[\dOolI]{1,3}(?:[.,:/][\dOolI]+)+[%),.;]*$")]
    private static partial Regex NumberLike();

    /// <summary>
    /// Works out font, size and weight. The font is the one whose letters are closest in width to the scan's,
    /// and the size follows from how wide the words are.
    /// </summary>
    private static List<Piece> Style(List<Found> words)
    {
        if (words.Count == 0) return [];
        var font = Candidates.MinBy(Misfit)!;
        var lines = words.GroupBy(w => w.Line).Select(g => g.OrderBy(w => w.Box.Left).ToList()).ToList();
        // Strokes don't grow quite as fast as the letters, so large text would look too light to be bold.
        var strokes = lines.ConvertAll(line => Middle(line.Select(w => w.Weight)) / Math.Sqrt(HeightOf(line)));
        var body = Middle(lines.SelectMany((line, i) => line.SelectMany(w => Enumerable.Repeat(w.Weight / Math.Sqrt(HeightOf(line)), w.Text.Length))));
        var measured = lines.Select((line, i) => (Words: line, Size: SizeOf(line, strokes[i] > body * Bold), Baseline: BaselineOf(line), IsBold: strokes[i] > body * Bold)).ToList();
        var colors = new List<int>();

        // Recognised sizes wobble a little, so similar ones become the most common of them.
        var sizes = new Dictionary<double, int>();
        foreach (var line in measured)
        {
            var size = Math.Round(line.Size * 2) / 2;
            sizes[size] = sizes.GetValueOrDefault(size) + line.Words.Sum(w => w.Text.Length);
        }

        var steps = new List<double>();
        foreach (var (size, _) in sizes.OrderByDescending(s => s.Value))
        {
            if (!steps.Exists(s => Math.Abs(s - size) <= Math.Max(0.5, s * 0.11))) steps.Add(size);
        }

        var pieces = new List<Piece>();
        foreach (var line in measured)
        {
            // The size of a word or number on its own is only a guess, so the usual size is preferred.
            var few = line.Words.Sum(w => w.Text.Length) < 8 && Math.Abs(line.Size / steps[0] - 1) < (line.Words.Exists(w => w.Text.Any(char.IsLetter)) ? 0.15 : 0.3);
            var size = Math.Clamp(few ? steps[0] : steps.MinBy(s => Math.Abs(s - line.Size)), 4, 200);
            var color = ColorOf(line.Words);
            for (var i = 0; i < line.Words.Count; i++)
            {
                var word = line.Words[i];
                var bold = line.IsBold || word.Text.Length > 3 && word.Weight / Math.Sqrt(HeightOf(line.Words)) > body * Bold;
                var ends = i == line.Words.Count - 1 && word.Text.Length > 1 && word.Text[^1] == '-';
                pieces.Add(new(word.Text, new(word.Box.Left, line.Baseline - size * 0.8, word.Box.Right, line.Baseline + size * 0.2), line.Baseline, new(font, size, bold, false, color))
                {
                    SpaceBefore = word.SpaceBefore,
                    Hyphen = ends,
                });
            }
        }

        return pieces;

        double Misfit(string candidate)
        {
            var ratios = words.Where(w => w.Text.Length > 3).GroupBy(w => w.Line).Where(g => g.Count() > 2).SelectMany(g =>
            {
                var scale = g.Sum(w => w.Box.Width) / g.Sum(w => Fonts.Width(candidate, false, false, w.Text));
                return g.Select(w => Math.Abs(w.Box.Width / (Fonts.Width(candidate, false, false, w.Text) * scale) - 1));
            }).ToList();
            if (ratios.Count >= 12) return ratios.Average();

            // With little text, how wide the words are for their height says more.
            return words.Where(w => w.Text.Length > 1).Select(w => Math.Abs(w.Box.Width / (Fonts.Width(candidate, false, false, w.Text) * w.Box.Height / Reach(w.Text, candidate)) - 1)).DefaultIfEmpty(1).Average();
        }

        // Black unless it's clearly a colour, and the same for lines that hardly differ.
        int ColorOf(List<Found> line)
        {
            int Channel(int shift) => (int)Middle(line.Select(w => (double)(w.Color >> shift & 0xFF)));
            var (red, green, blue) = (Channel(16), Channel(8), Channel(0));
            if (line.Count(w => w.Light) * 2 > line.Count) return 0xFFFFFF;
            if (Math.Max(red, Math.Max(green, blue)) - Math.Min(red, Math.Min(green, blue)) < 60) return 0;
            var color = (red << 16 | green << 8 | blue);
            var known = colors.FindIndex(c => Math.Abs((c >> 16 & 0xFF) - red) + Math.Abs((c >> 8 & 0xFF) - green) + Math.Abs((c & 0xFF) - blue) < 90);
            if (known >= 0) return colors[known];
            colors.Add(color);
            return color;
        }

        double HeightOf(List<Found> line) => Middle(line.Select(w => w.Box.Height / Reach(w.Text, font)));

        double SizeOf(List<Found> line, bool bold)
        {
            var width = Fonts.Width(font, bold, false, string.Concat(line.Select(w => w.Text)));
            var byWidth = width > 0 ? line.Sum(w => w.Box.Width) / width : 0;
            var byHeight = HeightOf(line);
            return line.Sum(w => w.Text.Length) >= 4 && Math.Abs(byWidth / byHeight - 1) < 0.35 ? byWidth : byHeight;
        }

        static double BaselineOf(List<Found> line)
        {
            var flat = line.Where(w => !w.Text.Any(Descends)).ToList();
            return flat.Count > 0 ? Middle(flat.Select(w => w.Box.Bottom)) : Middle(line.Select(w => w.Box.Bottom - w.Box.Height * 0.22));
        }

        // How tall the ink of a word is compared to the font size.
        static double Reach(string word, string font)
        {
            var (tall, low) = font == "Calibri" ? (0.64, 0.47) : font == Fonts.Sans ? (0.72, 0.52) : (0.67, 0.46);
            return (word.Any(c => char.IsUpper(c) || char.IsDigit(c) || "bdfhklti()[]/!?|".Contains(c)) ? tall : low) +
                (word.Any(c => c is not (',' or ';') && Descends(c)) ? 0.21 : word.Any(c => c is ',' or ';') ? 0.12 : 0);
        }

    }

    private static bool Descends(char c) => "gjpqyQ,;()[]{}|/@$".Contains(c);

    private static double Middle(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? 0 : sorted[sorted.Count / 2];
    }

    /// <summary>Cuts out photos, logos, stamps and signatures: ink that is neither text nor a straight line.</summary>
    private static void CutPictures(PageContent page, MagickImage picture, InkMap ink, List<Found> words)
    {
        var tiles = ink.Tiles(Tile);
        int columns = tiles.GetLength(0), rows = tiles.GetLength(1);
        const double Size = Tile / Scale;
        foreach (var box in words.Where(w => !w.Light).Select(w => w.Box.Grow(1.5)).Concat(page.Rules.Select(r => r.Box.Grow(r.Thickness + 1))))
        {
            for (var x = Math.Max(0, (int)(box.Left / Size)); x <= Math.Min(columns - 1, (int)(box.Right / Size)); x++)
            {
                for (var y = Math.Max(0, (int)(box.Top / Size)); y <= Math.Min(rows - 1, (int)(box.Bottom / Size)); y++) tiles[x, y] = false;
            }
        }

        var seen = new bool[columns, rows];
        for (var x = 0; x < columns; x++)
        {
            for (var y = 0; y < rows; y++)
            {
                if (!tiles[x, y] || seen[x, y]) continue;
                var (count, area) = Spread(x, y);
                var box = new Box(area.Left * Size, area.Top * Size, (area.Right + 1) * Size, (area.Bottom + 1) * Size).Intersect(page.Bounds);
                var edge = box.Left < 4 || box.Top < 4 || box.Right > page.Width - 4 || box.Bottom > page.Height - 4;
                if (box.Width < 20 || box.Height < 14 || count < 14 || edge && Math.Min(box.Width, box.Height) < 40) continue;
                var over = words.FindAll(w => box.Holds(w.Box));
                if (over.Count > 0 && over.TrueForAll(w => w.Light) && ink.Solid(box) is { } color)
                {
                    page.Fills.Add(new(box, color, -1)); // a coloured bar with text on it
                    continue;
                }

                // The axes of a chart or the line under a signature belong to it. Lines of a table cross others.
                while (page.Rules.Find(r => r.Box.Grow(1).Overlaps(box.Grow(6)) && r.Length < Math.Max(box.Width, box.Height) * 1.6 && page.Rules.Count(o => Touch(r, o)) < 2) is { } rule)
                {
                    box = box.Union(rule.Box.Grow(rule.Thickness)).Intersect(page.Bounds);
                    page.Rules.Remove(rule);
                    over = words.FindAll(w => box.Holds(w.Box));
                }

                if (over.Count > 0)
                {
                    // Words in a logo or photo stay in it. A frame around normal text isn't a picture.
                    if (over.Count > 12 || over.Sum(w => w.Box.Area) > box.Area * 0.3) continue;
                    words.RemoveAll(over.Contains);
                }

                if (page.Cuttings.Exists(c => c.Box.Overlaps(box) && c.Box.Holds(box))) continue;
                using var cut = (MagickImage)picture.Clone();
                cut.Crop(new MagickGeometry((int)(box.Left * Scale), (int)(box.Top * Scale), (uint)(box.Width * Scale), (uint)(box.Height * Scale)));
                cut.ResetPage();
                page.Cuttings.Add((box, Pictures.Encode(cut)));
            }
        }

        static bool Touch(Rule a, Rule b) => a.Horizontal != b.Horizontal && a.Box.Grow(2).Overlaps(b.Box.Grow(2));

        (int Count, (int Left, int Top, int Right, int Bottom) Area) Spread(int startX, int startY)
        {
            const int Reach = 3;
            var (left, top, right, bottom, count) = (startX, startY, startX, startY, 0);
            var next = new Stack<(int X, int Y)>([(startX, startY)]);
            seen[startX, startY] = true;
            while (next.TryPop(out var at))
            {
                count++;
                (left, top, right, bottom) = (Math.Min(left, at.X), Math.Min(top, at.Y), Math.Max(right, at.X), Math.Max(bottom, at.Y));
                for (var x = Math.Max(0, at.X - Reach); x <= Math.Min(columns - 1, at.X + Reach); x++)
                {
                    for (var y = Math.Max(0, at.Y - Reach); y <= Math.Min(rows - 1, at.Y + Reach); y++)
                    {
                        if (!tiles[x, y] || seen[x, y]) continue;
                        seen[x, y] = true;
                        next.Push((x, y));
                    }
                }
            }

            return (count, (left, top, right, bottom));
        }
    }

    /// <summary>Which pixels are ink, judged against the paper around them so shadows and yellowed paper don't count.</summary>
    private sealed class InkMap
    {
        private const int Block = 64;
        private readonly int _width, _height;
        private readonly bool[] _ink;
        private readonly byte[] _colors;

        public InkMap(MagickImage picture)
        {
            (_width, _height) = ((int)picture.Width, (int)picture.Height);
            _ink = new bool[_width * _height];
            _colors = picture.GetPixels().ToByteArray(PixelMapping.RGB)!;
            Gray = GrayOf(_colors);

            int columns = _width / Block + 1, rows = _height / Block + 1;
            var paper = new byte[columns, rows];
            for (var y = 0; y < _height; y += 2)
            {
                for (var x = 0; x < _width; x += 2)
                {
                    ref var brightest = ref paper[x / Block, y / Block];
                    brightest = Math.Max(brightest, Gray[y * _width + x]);
                }
            }

            for (var by = 0; by < rows; by++)
            {
                for (var bx = 0; bx < columns; bx++)
                {
                    var level = 0;
                    for (var x = Math.Max(0, bx - 2); x <= Math.Min(columns - 1, bx + 2); x++)
                    {
                        for (var y = Math.Max(0, by - 2); y <= Math.Min(rows - 1, by + 2); y++) level = Math.Max(level, paper[x, y]);
                    }

                    var limit = level * 0.72;
                    for (var y = by * Block; y < Math.Min(_height, (by + 1) * Block); y++)
                    {
                        for (var x = bx * Block; x < Math.Min(_width, (bx + 1) * Block); x++) _ink[y * _width + x] = Gray[y * _width + x] < limit;
                    }
                }
            }
        }

        /// <summary>How bright each pixel is.</summary>
        public byte[] Gray { get; }

        /// <summary>Paints over lines with the paper next to them.</summary>
        public void Erase(List<Rule> rules)
        {
            const int Margin = 2;
            foreach (var rule in rules)
            {
                var half = rule.Thickness / 2 * Scale;
                var (from, to) = rule.Horizontal ? (rule.X1, rule.X2) : (rule.Y1, rule.Y2);
                var middle = (rule.Horizontal ? rule.Y1 : rule.X1) * Scale;
                var (width, height) = rule.Horizontal ? (_width, _height) : (_height, _width);
                int first = Math.Max(0, (int)(middle - half) - Margin), last = Math.Min(height - 1, (int)(middle + half) + Margin);
                for (var i = Math.Max(0, (int)(from * Scale) - Margin); i <= Math.Min(width - 1, (int)(to * Scale) + Margin); i++)
                {
                    // The lighter side is paper. Where a letter crosses the line both sides are dark, so it isn't cut in two.
                    var paper = Math.Max(Gray[At(i, Math.Max(0, first - 1))], Gray[At(i, Math.Min(height - 1, last + 1))]);
                    for (var d = first; d <= last; d++) Gray[At(i, d)] = paper;
                }

                int At(int along, int across) => rule.Horizontal ? across * _width + along : along * _width + across;
            }
        }

        /// <summary>Whether the page is white, or nearly, everywhere.</summary>
        public bool IsBlank => Gray.Min() > 200;

        /// <summary>Whether the background around a word is what counts as ink.</summary>
        public bool IsLight(Box box)
        {
            int ink = 0, all = 0;
            box = box.Grow(1);
            foreach (var y in new[] { box.Top, box.Bottom })
            {
                for (var x = box.Left; x < box.Right; x += 0.5, all++)
                {
                    if (IsInk(x, y)) ink++;
                }
            }

            return ink > all * 0.8;
        }

        private bool IsInk(double x, double y)
        {
            int px = (int)(x * Scale), py = (int)(y * Scale);
            return px >= 0 && py >= 0 && px < _width && py < _height && _ink[py * _width + px];
        }

        /// <summary>The colour of an area if it's filled with one, apart from some text.</summary>
        public int? Solid(Box box)
        {
            var samples = new List<int>();
            box = box.Grow(-2);
            for (var y = box.Top; y < box.Bottom; y += 1)
            {
                for (var x = box.Left; x < box.Right; x += 1) samples.Add(((int)(y * Scale) * _width + (int)(x * Scale)) * 3);
            }

            if (samples.Count == 0) return null;
            int Usual(int channel) => (int)Middle(samples.Select(s => (double)_colors[s + channel]));
            var (red, green, blue) = (Usual(0), Usual(1), Usual(2));
            var same = samples.Count(s => Math.Abs(_colors[s] - red) + Math.Abs(_colors[s + 1] - green) + Math.Abs(_colors[s + 2] - blue) < 60);
            return same > samples.Count * 0.75 ? (red << 16 | green << 8 | blue) : null;
        }

        /// <summary>How thick the strokes in a box are, in points, and their colour.</summary>
        public (double Weight, int Color) Look(Box box, bool light)
        {
            int left = Math.Max(0, (int)(box.Left * Scale)), right = Math.Min(_width, (int)Math.Ceiling(box.Right * Scale));
            int top = Math.Max(0, (int)(box.Top * Scale)), bottom = Math.Min(_height, (int)Math.Ceiling(box.Bottom * Scale));
            byte darkest = 255, brightest = 0;
            for (var y = top; y < bottom; y++)
            {
                for (var x = left; x < right; x++)
                {
                    var level = Gray[y * _width + x];
                    (darkest, brightest) = (Math.Min(darkest, level), Math.Max(brightest, level));
                }
            }

            // Halfway between ink and paper, so grey or faint text isn't mistaken for thin text.
            var limit = (darkest + brightest) / 2;
            int ink = 0, runs = 0;
            long red = 0, green = 0, blue = 0, core = 0;
            for (var y = top; y < bottom; y++)
            {
                var before = false;
                for (var x = left; x < right; x++)
                {
                    var at = y * _width + x;
                    var now = Gray[at] < limit != light;
                    if (now) ink++;
                    if (light ? Gray[at] > brightest - (brightest - limit) / 2 : Gray[at] < darkest + (limit - darkest) / 2)
                    {
                        (red, green, blue) = (red + _colors[at * 3], green + _colors[at * 3 + 1], blue + _colors[at * 3 + 2]);
                        core++;
                    }

                    if (now && !before) runs++;
                    before = now;
                }
            }

            return (runs == 0 ? 0 : ink / (double)runs / Scale, core == 0 ? 0 : (int)(red / core << 16 | green / core << 8 | blue / core));
        }

        public bool[,] Tiles(int size)
        {
            var tiles = new bool[_width / size + 1, _height / size + 1];
            var counts = new int[tiles.GetLength(0), tiles.GetLength(1)];
            for (var y = 0; y < _height; y++)
            {
                for (var x = 0; x < _width; x++)
                {
                    if (_ink[y * _width + x]) counts[x / size, y / size]++;
                }
            }

            for (var x = 0; x < tiles.GetLength(0); x++)
            {
                for (var y = 0; y < tiles.GetLength(1); y++) tiles[x, y] = counts[x, y] > size * size / 20;
            }

            return tiles;
        }

        public List<Rule> FindRules()
        {
            var rules = Rules(true);
            rules.AddRange(Rules(false));
            return rules;
        }

        /// <summary>Finds long, thin runs of ink. Small breaks and slight slants are allowed.</summary>
        private List<Rule> Rules(bool horizontal)
        {
            const int Shortest = (int)(Dpi * 0.42), Break = 2, Thickest = 14;
            var (length, depth) = horizontal ? (_width, _height) : (_height, _width);
            var open = new List<(int From, int To, int First, int Last)>();
            var done = new List<(int From, int To, int First, int Last)>();
            for (var d = 0; d < depth; d++)
            {
                for (int start = -1, last = -1, i = 0; i <= length; i++)
                {
                    var ink = i < length && (horizontal ? _ink[d * _width + i] : _ink[i * _width + d]);
                    if (ink)
                    {
                        if (start < 0) start = i;
                        last = i;
                    }
                    else if (start >= 0 && (i - last > Break || i == length))
                    {
                        if (last - start >= Shortest) Add(start, last, d);
                        start = -1;
                    }
                }

                done.AddRange(open.Where(o => o.Last < d - 2));
                open.RemoveAll(o => o.Last < d - 2);
            }

            done.AddRange(open);
            return [.. done.Where(r => r.Last - r.First < Thickest && r.To - r.From > (r.Last - r.First) * 8 && IsClear(r)).Select(found =>
            {
                var r = (From: Reach(found, found.From, -1), To: Reach(found, found.To, 1), found.First, found.Last);
                var (from, to, at) = (r.From / Scale, (r.To + 1) / Scale, (r.First + r.Last + 1) / 2.0 / Scale);
                var thickness = Math.Clamp((r.Last - r.First + 1) / Scale, 0.5, 3);
                return horizontal ? new Rule(from, at, to, at, thickness, 0, -1) : new Rule(at, from, at, to, thickness, 0, -1);
            })];

            // Next to a line there's paper. On the upper side there can be text, which has gaps.
            bool IsClear((int From, int To, int First, int Last) rule)
            {
                int before = 0, after = 0;
                for (var i = rule.From; i <= rule.To; i++)
                {
                    if (Ink(i, rule.First - 5)) before++;
                    if (Ink(i, rule.Last + 5)) after++;
                }

                var all = rule.To - rule.From + 1;
                return after < all * 0.35 && before < all * (horizontal ? 0.6 : 0.35);
            }

            // Follows an underline past letters that cross it, such as a "g".
            int Reach((int From, int To, int First, int Last) rule, int end, int step)
            {
                const int Crossing = (int)(Dpi * 0.06);
                var middle = (rule.First + rule.Last) / 2;
                for (var i = end + step; i >= 0 && i < length && Math.Abs(i - end) <= Crossing; i += step)
                {
                    if (Ink(i, middle) && !Ink(i, rule.Last + 4) && !Ink(i, rule.First - 4)) end = i;
                }

                return end;
            }

            bool Ink(int i, int d) => d >= 0 && d < depth && (horizontal ? _ink[d * _width + i] : _ink[i * _width + d]);

            void Add(int from, int to, int d)
            {
                var i = open.FindIndex(o => from <= o.To + Break && to >= o.From - Break);
                if (i < 0) open.Add((from, to, d, d));
                else open[i] = (Math.Min(open[i].From, from), Math.Max(open[i].To, to), open[i].First, d);
            }
        }
    }
}
