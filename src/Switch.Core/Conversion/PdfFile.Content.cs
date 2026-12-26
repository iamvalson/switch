using System.Runtime.InteropServices;
using System.Text;
using ImageMagick;
using Switch.Core.Conversion.PdfToWord;

namespace Switch.Core.Conversion;

/// <summary>Reads what a page is made of: characters with their positions and styles, lines, shapes, pictures and links.</summary>
internal sealed unsafe partial class PdfFile
{
    private const int TextObject = 1, PathObject = 2, FormObject = 5, ImageObject = 3;
    private const int LineTo = 0, CurveTo = 1, MoveTo = 2;
    private const int MaxDepth = 12;
    private const double ThinnestFill = 2.5;

    private readonly HashSet<int> _flattened = [];
    private readonly Dictionary<int, List<(Box Box, string Url)>> _links = [];

    /// <summary>Maps x and y as PDF does: x' = Ax + Cy + E, y' = Bx + Dy + F.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Matrix(float A, float B, float C, float D, float E, float F)
    {
        public static readonly Matrix Same = new(1, 0, 0, 1, 0, 0);

        public (double X, double Y) Map(double x, double y) => (A * x + C * y + E, B * x + D * y + F);

        public Box Map(double left, double top, double right, double bottom)
        {
            var (x1, y1) = Map(left, top);
            var (x2, y2) = Map(right, bottom);
            var (x3, y3) = Map(left, bottom);
            var (x4, y4) = Map(right, top);
            return new(Math.Min(Math.Min(x1, x2), Math.Min(x3, x4)), Math.Min(Math.Min(y1, y2), Math.Min(y3, y4)),
                Math.Max(Math.Max(x1, x2), Math.Max(x3, x4)), Math.Max(Math.Max(y1, y2), Math.Max(y3, y4)));
        }

        /// <summary>Applies this first, then the other.</summary>
        public Matrix Then(Matrix o) => new(
            A * o.A + B * o.C, A * o.B + B * o.D, C * o.A + D * o.C, C * o.B + D * o.D,
            E * o.A + F * o.C + o.E, E * o.B + F * o.D + o.F);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectF
    {
        public float Left, Top, Right, Bottom;
    }

    /// <summary>How a text object is drawn, before its matrix is applied.</summary>
    private sealed record Ink(string PdfFont, Fonts.Found Font, double Size, int Color, bool Visible);

    public PageContent Content(int index)
    {
        lock (Gate)
        {
            Flatten(index);
            var page = Open(index);
            var text = LoadText(page);
            try
            {
                double w = GetPageWidth(page), h = GetPageHeight(page);
                if (!(w > 0 && h > 0)) throw new ConversionException("The PDF is damaged");
                var turn = text == 0 ? 0 : Sideways(text, ToScreen(page, w, h, 0));
                var screen = ToScreen(page, w, h, turn);
                if (turn % 2 == 1) (w, h) = (h, w);

                var ids = new Dictionary<nint, int>();
                var rules = new List<Rule>();
                var fills = new List<Fill>();
                var shapes = new List<Shape>();
                var bounds = new Box(0, 0, w, h);
                var next = 0;
                for (int i = 0, n = CountObjects(page); i < n; i++) Walk(GetObject(page, i), screen, bounds, 0);

                var (pieces, invisible, garbled) = text == 0 ? ([], [], 0) : ReadPieces(text, screen, bounds, ids, shapes);
                var links = _links[index].Select(l => (Box: screen.Map(l.Box.Left, l.Box.Top, l.Box.Right, l.Box.Bottom), l.Url)).ToList();
                if (links.Count > 0)
                {
                    pieces = [.. pieces.SelectMany(p => links.Find(l => l.Box.Overlaps(p.Box) && l.Box.Top - 1 < p.Baseline && l.Box.Bottom + 1 > p.Baseline - p.Style.Size * 0.3) is { Url: { } url } link
                        ? p.Split(link.Box.Left, link.Box.Right).Select(x => x.Covered ? x.Piece with { Style = x.Piece.Style with { Link = url } } : x.Piece) : [p])];
                }


                return new(index, w, h)
                {
                    Turn = turn,
                    Pieces = pieces,
                    Invisible = invisible,
                    Garbled = garbled,
                    Rules = rules,
                    Fills = fills,
                    Shapes = shapes,
                };

                void Walk(nint item, Matrix toPage, Box clip, int depth)
                {
                    if (item == 0) return;
                    var id = next++;
                    ids[item] = id;
                    clip = clip.Intersect(ClipOf(item, toPage, clip));
                    switch (GetObjectType(item))
                    {
                        case TextObject:
                            break;
                        case FormObject:
                            if (depth >= MaxDepth) break;
                            Matrix form;
                            if (GetObjectMatrix(item, &form) == 0) form = Matrix.Same;
                            for (uint i = 0, n = (uint)Math.Max(0, CountFormObjects(item)); i < n; i++)
                                Walk(GetFormObject(item, i), form.Then(toPage), clip, depth + 1);
                            break;
                        case PathObject:
                            AddPath(item, id, toPage, clip, rules, fills, shapes);
                            break;
                        case var kind:
                            AddShape(kind == ImageObject ? ShapeKind.Image : ShapeKind.Drawing);
                            break;
                    }

                    void AddShape(ShapeKind kind)
                    {
                        if (BoundsOf(item, toPage, clip) is { } box) shapes.Add(new(box, kind, id));
                    }
                }
            }
            finally
            {
                if (text != 0) CloseText(text);
                ClosePage(page);
            }
        }
    }

    /// <summary>Draws part of a page on white, leaving out some of the objects.</summary>
    public MagickImage RenderPart(int index, int turn, Box part, double dpi, IReadOnlySet<int>? hidden = null)
    {
        byte[] pixels;
        int width, height;
        lock (Gate)
        {
            if (hidden is not null) Flatten(index);
            var page = Open(index);
            try
            {
                double w = GetPageWidth(page), h = GetPageHeight(page);
                if (turn % 2 == 1) (w, h) = (h, w);
                var scale = Math.Min(dpi / 72, Math.Min(MaxSide / Math.Max(w, h), Math.Sqrt(MaxPagePixels / (w * h))));
                var (left, top) = ((int)Math.Floor(part.Left * scale), (int)Math.Floor(part.Top * scale));
                width = Math.Max(1, (int)Math.Ceiling(part.Right * scale) - left);
                height = Math.Max(1, (int)Math.Ceiling(part.Bottom * scale) - top);
                if (hidden is not null)
                {
                    var next = 0;
                    for (int i = 0, n = CountObjects(page); i < n; i++) Hide(GetObject(page, i), 0);

                    void Hide(nint item, int depth)
                    {
                        if (item == 0) return;
                        if (hidden.Contains(next++)) SetActive(item, 0);
                        if (GetObjectType(item) != FormObject || depth >= MaxDepth) return;
                        for (uint i = 0, n = (uint)Math.Max(0, CountFormObjects(item)); i < n; i++) Hide(GetFormObject(item, i), depth + 1);
                    }
                }

                pixels = GC.AllocateUninitializedArray<byte>(width * height * 4);
                pixels.AsSpan().Fill(255);
                fixed (byte* p = pixels)
                {
                    var bitmap = CreateBitmap(width, height, 3, p, width * 4);
                    if (bitmap == 0) throw new ConversionException("The page is too large");
                    var (fullWidth, fullHeight) = ((int)Math.Round(w * scale), (int)Math.Round(h * scale));
                    RenderPage(bitmap, page, -left, -top, fullWidth, fullHeight, turn, ShowAnnotations);
                    DestroyBitmap(bitmap);
                }
            }
            finally
            {
                ClosePage(page);
            }
        }

        var image = new MagickImage(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.BGRA));
        image.Alpha(AlphaAction.Off);
        return image;
    }

    /// <summary>The resolution of the sharpest picture on the page, or 0 without pictures.</summary>
    public double SharpestDpi(int index)
    {
        lock (Gate)
        {
            var page = Open(index);
            try
            {
                double sharpest = 0;
                for (int i = 0, n = CountObjects(page); i < n; i++) Look(GetObject(page, i), Matrix.Same, 0);
                return sharpest;

                void Look(nint item, Matrix parent, int depth)
                {
                    if (item == 0) return;
                    Matrix own;
                    if (GetObjectMatrix(item, &own) == 0) return;
                    var kind = GetObjectType(item);
                    uint w, h;
                    if (kind == ImageObject && GetPixelSize(item, &w, &h) != 0)
                    {
                        var m = own.Then(parent);
                        var points = Math.Max(1, Math.Sqrt(m.A * m.A + m.B * m.B));
                        sharpest = Math.Max(sharpest, w / points * 72);
                    }
                    else if (kind == FormObject && depth < MaxDepth)
                    {
                        for (uint i = 0, n = (uint)Math.Max(0, CountFormObjects(item)); i < n; i++) Look(GetFormObject(item, i), own.Then(parent), depth + 1);
                    }
                }
            }
            finally
            {
                ClosePage(page);
            }
        }
    }

    /// <summary>
    /// Turns filled-in form fields and notes into normal page content, so their text is found. This changes
    /// the copy in memory only. Links disappear in the process, so they are read first.
    /// </summary>
    private void Flatten(int index)
    {
        if (!_flattened.Add(index)) return;
        var page = Open(index);
        try
        {
            var links = new List<(Box, string)>();
            int position = 0;
            nint link;
            while (NextLink(page, &position, &link) != 0)
            {
                RectF r;
                var action = GetLinkAction(link);
                if (action == 0 || GetLinkRect(link, &r) == 0) continue;
                var size = GetActionUrl(_document, action, null, 0);
                if (size is < 2 or > 4096) continue;
                var buffer = new byte[size];
                fixed (byte* p = buffer) GetActionUrl(_document, action, p, size);
                var url = Encoding.UTF8.GetString(buffer, 0, (int)size - 1);
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto" or "tel")
                    links.Add((new(Math.Min(r.Left, r.Right), Math.Min(r.Top, r.Bottom), Math.Max(r.Left, r.Right), Math.Max(r.Top, r.Bottom)), uri.AbsoluteUri));
            }

            _links[index] = links;
            FlattenPage(page, 0);
        }
        finally
        {
            ClosePage(page);
        }
    }

    /// <summary>From PDF coordinates, which start at the bottom left, to points from the top left as displayed.</summary>
    private static Matrix ToScreen(nint page, double width, double height, int turn)
    {
        const int Fine = 64;
        int x, y;
        PageToDevice(page, 0, 0, (int)Math.Round(width * Fine), (int)Math.Round(height * Fine), 0, 0, 0, &x, &y);
        var (e, f) = ((float)x / Fine, (float)y / Fine);
        var screen = GetRotation(page) switch
        {
            1 => new Matrix(0, 1, 1, 0, e, f),
            2 => new Matrix(-1, 0, 0, 1, e, f),
            3 => new Matrix(0, -1, -1, 0, e, f),
            _ => new Matrix(1, 0, 0, -1, e, f),
        };
        var (w, h) = ((float)width, (float)height);
        for (; turn > 0; turn--)
        {
            screen = screen.Then(new(0, 1, -1, 0, h, 0));
            (w, h) = (h, w);
        }

        return screen;
    }

    /// <summary>Quarter turns needed when most of the text runs sideways or upside down.</summary>
    private static int Sideways(nint text, Matrix screen)
    {
        var directions = new int[4];
        for (int i = 0, n = CountChars(text), step = Math.Max(1, n / 500); i < n; i += step)
        {
            if (Direction(text, i, screen) is { } angle && !char.IsWhiteSpace((char)GetUnicode(text, i)))
                directions[((int)Math.Round(angle / 90) + 4) % 4]++;
        }

        var most = Array.IndexOf(directions, directions.Max());
        return directions[most] > directions.Sum() * 0.8 ? (4 - most) % 4 : 0;
    }

    /// <summary>The angle a character runs in, clockwise in degrees. 0 is normal text.</summary>
    private static double? Direction(nint text, int index, Matrix screen)
    {
        Matrix m;
        if (GetCharMatrix(text, index, &m) == 0) return null;
        m = m.Then(screen);
        return Math.Atan2(m.B, m.A) * 180 / Math.PI;
    }

    private static (List<Piece> Pieces, List<Piece> Invisible, double Garbled) ReadPieces(
        nint text, Matrix screen, Box page, Dictionary<nint, int> ids, List<Shape> shapes)
    {
        const double MaxTilt = 4;
        var inks = new Dictionary<nint, Ink>();
        List<Piece> pieces = [], invisible = [];
        var word = new StringBuilder();
        var edges = new List<double>();
        var (box, baseline, source, seen) = (default(Box), 0.0, -1, true);
        TextStyle? style = null;
        var (space, spaceBefore, hyphen) = (false, false, false);
        int garbled = 0, total = 0;

        for (int i = 0, n = Math.Max(0, CountChars(text)); i < n; i++)
        {
            var code = GetUnicode(text, i);
            if (code is ' ' or '\r' or '\n' or '\t' or 0xA0 || IsGenerated(text, i) == 1 && !IsHyphenAt(i, code))
            {
                Finish();
                space = true;
                continue;
            }

            var item = GetTextObject(text, i);
            if (!inks.TryGetValue(item, out var ink)) inks[item] = ink = InkOf(text, i, item);
            Matrix m;
            double x, y;
            RectF r;
            if (GetCharMatrix(text, i, &m) == 0 || GetCharOrigin(text, i, &x, &y) == 0 || GetLooseBox(text, i, &r) == 0) continue;
            m = m.Then(screen);
            var at = screen.Map(r.Left, r.Top, r.Right, r.Bottom);
            if (!page.Overlaps(at.Grow(0.01)) || ink.Size <= 0) continue; // off the page

            total++;
            if (HasMapError(text, i) == 1 || code is 0 or 0xFFFD) garbled++;
            var size = Math.Round(ink.Size * Math.Sqrt(m.C * m.C + m.D * m.D) * 2, MidpointRounding.AwayFromZero) / 2;
            if (size < 0.5) continue;
            var id = ids.GetValueOrDefault(item, -1);
            if (Math.Abs(Math.Atan2(m.B, m.A) * 180 / Math.PI) > MaxTilt)
            {
                Finish();
                if (ink.Visible) shapes.Add(new(at.Intersect(page), ShapeKind.Text, id));
                continue;
            }

            if (code is >= 0xE000 and <= 0xF8FF && Fonts.Symbol(ink.PdfFont, code) == 0)
            {
                // An icon. No other font has it, so it has to stay a picture.
                Finish();
                if (ink.Visible) shapes.Add(new(at.Intersect(page), ShapeKind.Text, id));
                continue;
            }

            var slanted = Math.Abs(m.C) > Math.Abs(m.D) * 0.12;
            // Stretch 0 means the font isn't the same, and still has to be compared.
            var now = new TextStyle(ink.Font.Font, size, ink.Font.Bold, ink.Font.Italic || slanted, ink.Color) { Stretch = ink.Font.Exact ? 100 : 0 };
            var line = screen.Map(x, y).Y;

            // Arabic and Hebrew letters follow each other to the left.
            var leftwards = code is >= 0x590 and <= 0x8FF or >= 0xFB1D and <= 0xFEFC && word.Length > 0;
            var gap = leftwards ? box.Left - at.Right : at.Left - box.Right;
            if (word.Length > 0 && (now != style || seen != ink.Visible || id != source || Math.Abs(line - baseline) > size * 0.1 ||
                gap > size * 0.25 || (leftwards ? at.Left > box.Right : at.Left < box.Left - size * 0.5)))
            {
                space |= gap > size * 0.25;
                Finish();
            }

            if (word.Length == 0)
            {
                (box, baseline, style, source, seen, spaceBefore) = (at, line, now, id, ink.Visible, space);
                space = false;
            }

            box = box.Union(at);
            hyphen = IsHyphenAt(i, code);
            Append(word, hyphen ? '-' : code, ink.PdfFont);
            while (edges.Count < word.Length) edges.Add(at.Left);
        }

        Finish();
        return (pieces, invisible, total == 0 ? 0 : (double)garbled / total);

        bool IsHyphenAt(int i, uint code) => code is 2 or 0xFFFE || IsHyphen(text, i) == 1;

        void Finish()
        {
            if (word.Length == 0) return;
            (seen ? pieces : invisible).Add(new(word.ToString(), box, baseline, style!) { SpaceBefore = spaceBefore, Hyphen = hyphen, Source = source, Edges = [.. edges] });
            word.Clear();
            edges.Clear();
            hyphen = false;
        }
    }

    private static void Append(StringBuilder word, uint code, string font)
    {
        if (Fonts.Symbol(font, code) is > 0 and var symbol) code = symbol;
        if (code > 0xFFFF) word.Append(char.ConvertFromUtf32((int)Math.Min(code, 0x10FFFF)));
        else if (code is >= 0xFB00 and <= 0xFB06) word.Append(((char)code).ToString().Normalize(NormalizationForm.FormKC)); // ligatures
        else if (code >= ' ' && code is not (>= 0x7F and < 0xA0 or 0xAD or 0xFFFE or 0xFFFF)) word.Append((char)code);
    }

    private static Ink InkOf(nint text, int index, nint item)
    {
        int flags = 0;
        var buffer = new byte[256];
        uint size;
        fixed (byte* p = buffer) size = GetFontInfo(text, index, p, (uint)buffer.Length, &flags);
        var name = size is > 1 and <= 256 ? Encoding.UTF8.GetString(buffer, 0, (int)size - 1) : "";
        uint r, g, b, a;
        if (GetTextColor(text, index, &r, &g, &b, &a) == 0) (r, g, b, a) = (0, 0, 0, 255);
        var mode = item == 0 ? 0 : GetTextMode(item);
        if (flags == -1) flags = 0;
        var font = Fonts.Match(name, (flags & 2) != 0, (flags & 1) != 0);
        if ((flags & 1 << 18) != 0 || mode == 2) font = font with { Bold = true };
        if ((flags & 1 << 6) != 0) font = font with { Italic = true };
        return new(name, font, GetFontSize(text, index), (int)(r << 16 | g << 8 | b), mode is not (3 or 7) && a > 8);
    }

    private static Box? BoundsOf(nint item, Matrix toPage, Box clip)
    {
        float left, bottom, right, top;
        if (GetBounds(item, &left, &bottom, &right, &top) == 0) return null;
        var box = toPage.Map(left, top, right, bottom).Intersect(clip);
        return box.Width > 0.1 && box.Height > 0.1 ? box : null;
    }

    private static Box ClipOf(nint item, Matrix toPage, Box clip)
    {
        var path = GetClipPath(item);
        var count = path == 0 ? 0 : CountClipPaths(path);
        for (var i = 0; i < count; i++)
        {
            var (left, top, right, bottom) = (double.MaxValue, double.MaxValue, double.MinValue, double.MinValue);
            for (int s = 0, n = CountClipSegments(path, i); s < n; s++)
            {
                float px, py;
                if (GetPoint(GetClipSegment(path, i, s), &px, &py) == 0) continue;
                var (x, y) = toPage.Map(px, py);
                (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
            }

            if (left <= right) clip = clip.Intersect(new(left, top, right, bottom));
        }

        return clip;
    }

    /// <summary>Sorts a drawn path into straight lines, plain rectangles and everything else.</summary>
    private static void AddPath(nint item, int id, Matrix toPage, Box clip, List<Rule> rules, List<Fill> fills, List<Shape> shapes)
    {
        const int MaxSegments = 4000;
        int fillMode, stroke;
        if (GetDrawMode(item, &fillMode, &stroke) == 0 || fillMode == 0 && stroke == 0 || !(clip.Width > -1 && clip.Height > -1)) return;
        Matrix own;
        if (GetObjectMatrix(item, &own) == 0) own = Matrix.Same;
        var matrix = own.Then(toPage);

        uint r, g, b, a;
        var plain = GetFillColor(item, &r, &g, &b, &a) != 0;
        var fillColor = (int)(r << 16 | g << 8 | b);
        if (fillMode != 0 && plain && a < 8) fillMode = 0;
        float width = 0;
        var strokeColor = 0;
        if (stroke != 0)
        {
            if (GetStrokeColor(item, &r, &g, &b, &a) != 0)
            {
                strokeColor = (int)(r << 16 | g << 8 | b);
                if (a < 8) stroke = 0;
            }

            GetStrokeWidth(item, &width);
            width *= MathF.Sqrt(Math.Abs(matrix.A * matrix.D - matrix.B * matrix.C));
        }

        if (fillMode == 0 && stroke == 0) return;
        var count = CountSegments(item);
        var straight = count <= MaxSegments && (plain || fillMode == 0);
        if (straight && IsRounded() is { } rounded)
        {
            // A box with round corners is close enough to a plain one, and those can hold text.
            if (fillMode != 0) fills.Add(new(rounded, fillColor, id));
            if (stroke != 0 && strokeColor != 0xFFFFFF)
            {
                rules.Add(Line(rounded with { Bottom = rounded.Top }, Math.Max(0.25, width), strokeColor));
                rules.Add(Line(rounded with { Top = rounded.Bottom }, Math.Max(0.25, width), strokeColor));
                rules.Add(Line(rounded with { Right = rounded.Left }, Math.Max(0.25, width), strokeColor));
                rules.Add(Line(rounded with { Left = rounded.Right }, Math.Max(0.25, width), strokeColor));
            }

            return;
        }

        var parts = new List<List<(double X, double Y)>>();
        var closed = new List<bool>();
        for (var i = 0; straight && i < count; i++)
        {
            var segment = GetSegment(item, i);
            float px, py;
            var kind = GetSegmentType(segment);
            if (kind == CurveTo || GetPoint(segment, &px, &py) == 0)
            {
                straight = false;
                break;
            }

            if (kind == MoveTo || parts.Count == 0)
            {
                parts.Add([]);
                closed.Add(false);
            }

            parts[^1].Add(matrix.Map(px, py));
            closed[^1] = GetClose(segment) != 0;
        }

        // Only keep the lines and rectangles if the whole path is made of them.
        List<Rule> newRules = [];
        List<Fill> newFills = [];
        for (var i = 0; straight && i < parts.Count; i++)
        {
            var p = parts[i];
            if (p.Count < 2) continue;
            var square = Enumerable.Range(1, p.Count - 1).All(k => Level(p[k - 1], p[k]));
            if (!square)
            {
                straight = false;
                break;
            }

            var box = new Box(p.Min(q => q.X), p.Min(q => q.Y), p.Max(q => q.X), p.Max(q => q.Y));
            if (fillMode != 0)
            {
                // An L shape or cross isn't a rectangle.
                if (p.Distinct().Count() > 4 && Math.Abs(AreaOf(p) - box.Area) > box.Area * 0.02 + 0.5)
                {
                    straight = false;
                    break;
                }

                var visible = box.Intersect(clip);
                if (visible.Width < 0 || visible.Height < 0) continue;
                if (Math.Min(box.Width, box.Height) <= ThinnestFill && Math.Max(box.Width, box.Height) > Math.Min(box.Width, box.Height) * 3)
                    newRules.Add(Line(visible, Math.Max(0.25, Math.Min(box.Width, box.Height)), fillColor));
                else if (visible.Width > 0.5 && visible.Height > 0.5)
                    newFills.Add(new(visible, fillColor, id));
            }

            if (stroke != 0 && strokeColor != 0xFFFFFF)
            {
                if (closed[i] && p[0] != p[^1]) p.Add(p[0]);
                for (var k = 1; k < p.Count; k++)
                {
                    var line = new Box(Math.Min(p[k - 1].X, p[k].X), Math.Min(p[k - 1].Y, p[k].Y), Math.Max(p[k - 1].X, p[k].X), Math.Max(p[k - 1].Y, p[k].Y));
                    var visible = line.Intersect(clip.Grow(0.5));
                    if (visible.Width >= -0.01 && visible.Height >= -0.01 && Math.Max(line.Width, line.Height) > 0.5)
                        newRules.Add(Line(visible, Math.Max(0.25, width), strokeColor));
                }
            }
        }

        if (straight)
        {
            rules.AddRange(newRules);
            fills.AddRange(newFills);
        }
        else if (BoundsOf(item, toPage, clip) is { } box)
        {
            if (fillMode != 0 && plain && fillColor == 0xFFFFFF && stroke == 0) return;
            shapes.Add(new(box, fillMode == 0 ? ShapeKind.Outline : ShapeKind.Drawing, id));
        }

        Box? IsRounded()
        {
            var corners = new List<(double X, double Y)>();
            int curves = 0, moves = 0;
            for (var i = 0; i < count; i++)
            {
                var segment = GetSegment(item, i);
                float px, py;
                if (GetPoint(segment, &px, &py) == 0) return null;
                var kind = GetSegmentType(segment);
                if (kind == MoveTo) moves++;
                if (kind == CurveTo && ++curves % 3 != 0) continue; // only steers the curve
                corners.Add(matrix.Map(px, py));
            }

            if (curves is < 6 or > 24 || moves != 1 || corners.Count is < 6 or > 20) return null;
            var box = new Box(corners.Min(q => q.X), corners.Min(q => q.Y), corners.Max(q => q.X), corners.Max(q => q.Y));
            if (Math.Min(box.Width, box.Height) < 12 || AreaOf(corners) < box.Area * 0.9) return null;
            box = box.Intersect(clip);
            return box.Width > 1 && box.Height > 1 ? box : null;
        }

        static bool Level((double X, double Y) p, (double X, double Y) q) => Math.Abs(p.X - q.X) < 0.3 || Math.Abs(p.Y - q.Y) < 0.3;

        static double AreaOf(List<(double X, double Y)> p)
        {
            double sum = 0;
            for (var i = 0; i < p.Count; i++)
            {
                var q = p[(i + 1) % p.Count];
                sum += p[i].X * q.Y - q.X * p[i].Y;
            }

            return Math.Abs(sum) / 2;
        }

        Rule Line(Box box, double thickness, int color) => box.Width >= box.Height
            ? new(box.Left, box.CenterY, box.Right, box.CenterY, thickness, color, id)
            : new(box.CenterX, box.Top, box.CenterX, box.Bottom, thickness, color, id);
    }

    [LibraryImport(Library, EntryPoint = "FPDFPage_Flatten")]
    private static partial int FlattenPage(nint page, int flag);

    [LibraryImport(Library, EntryPoint = "FPDFPage_GetRotation")]
    private static partial int GetRotation(nint page);

    [LibraryImport(Library, EntryPoint = "FPDF_PageToDevice")]
    private static partial int PageToDevice(nint page, int left, int top, int width, int height, int rotate, double x, double y, int* deviceX, int* deviceY);

    [LibraryImport(Library, EntryPoint = "FPDFPage_CountObjects")]
    private static partial int CountObjects(nint page);

    [LibraryImport(Library, EntryPoint = "FPDFPage_GetObject")]
    private static partial nint GetObject(nint page, int index);

    [LibraryImport(Library, EntryPoint = "FPDFFormObj_CountObjects")]
    private static partial int CountFormObjects(nint form);

    [LibraryImport(Library, EntryPoint = "FPDFFormObj_GetObject")]
    private static partial nint GetFormObject(nint form, uint index);

    [LibraryImport(Library, EntryPoint = "FPDFPageObj_GetType")]
    private static partial int GetObjectType(nint item);

    [LibraryImport(Library, EntryPoint = "FPDFPageObj_SetIsActive")]
    private static partial int SetActive(nint item, int active);

    [LibraryImport(Library, EntryPoint = "FPDFPageObj_GetMatrix")]
    private static partial int GetObjectMatrix(nint item, Matrix* matrix);

    [LibraryImport(Library, EntryPoint = "FPDFPageObj_GetBounds")]
    private static partial int GetBounds(nint item, float* left, float* bottom, float* right, float* top);

    [LibraryImport(Library, EntryPoint = "FPDFPageObj_GetFillColor")]
    private static partial int GetFillColor(nint item, uint* r, uint* g, uint* b, uint* a);

    [LibraryImport(Library, EntryPoint = "FPDFPageObj_GetStrokeColor")]
    private static partial int GetStrokeColor(nint item, uint* r, uint* g, uint* b, uint* a);

    [LibraryImport(Library, EntryPoint = "FPDFPageObj_GetStrokeWidth")]
    private static partial int GetStrokeWidth(nint item, float* width);

    [LibraryImport(Library, EntryPoint = "FPDFPageObj_GetClipPath")]
    private static partial nint GetClipPath(nint item);

    [LibraryImport(Library, EntryPoint = "FPDFClipPath_CountPaths")]
    private static partial int CountClipPaths(nint clip);

    [LibraryImport(Library, EntryPoint = "FPDFClipPath_CountPathSegments")]
    private static partial int CountClipSegments(nint clip, int path);

    [LibraryImport(Library, EntryPoint = "FPDFClipPath_GetPathSegment")]
    private static partial nint GetClipSegment(nint clip, int path, int segment);

    [LibraryImport(Library, EntryPoint = "FPDFImageObj_GetImagePixelSize")]
    private static partial int GetPixelSize(nint image, uint* width, uint* height);

    [LibraryImport(Library, EntryPoint = "FPDFPath_GetDrawMode")]
    private static partial int GetDrawMode(nint path, int* fill, int* stroke);

    [LibraryImport(Library, EntryPoint = "FPDFPath_CountSegments")]
    private static partial int CountSegments(nint path);

    [LibraryImport(Library, EntryPoint = "FPDFPath_GetPathSegment")]
    private static partial nint GetSegment(nint path, int index);

    [LibraryImport(Library, EntryPoint = "FPDFPathSegment_GetPoint")]
    private static partial int GetPoint(nint segment, float* x, float* y);

    [LibraryImport(Library, EntryPoint = "FPDFPathSegment_GetType")]
    private static partial int GetSegmentType(nint segment);

    [LibraryImport(Library, EntryPoint = "FPDFPathSegment_GetClose")]
    private static partial int GetClose(nint segment);

    [LibraryImport(Library, EntryPoint = "FPDFText_GetUnicode")]
    private static partial uint GetUnicode(nint text, int index);

    [LibraryImport(Library, EntryPoint = "FPDFText_IsGenerated")]
    private static partial int IsGenerated(nint text, int index);

    [LibraryImport(Library, EntryPoint = "FPDFText_IsHyphen")]
    private static partial int IsHyphen(nint text, int index);

    [LibraryImport(Library, EntryPoint = "FPDFText_HasUnicodeMapError")]
    private static partial int HasMapError(nint text, int index);

    [LibraryImport(Library, EntryPoint = "FPDFText_GetTextObject")]
    private static partial nint GetTextObject(nint text, int index);

    [LibraryImport(Library, EntryPoint = "FPDFText_GetFontSize")]
    private static partial double GetFontSize(nint text, int index);

    [LibraryImport(Library, EntryPoint = "FPDFText_GetFontInfo")]
    private static partial uint GetFontInfo(nint text, int index, byte* name, uint size, int* flags);

    [LibraryImport(Library, EntryPoint = "FPDFText_GetFillColor")]
    private static partial int GetTextColor(nint text, int index, uint* r, uint* g, uint* b, uint* a);

    [LibraryImport(Library, EntryPoint = "FPDFTextObj_GetTextRenderMode")]
    private static partial int GetTextMode(nint item);

    [LibraryImport(Library, EntryPoint = "FPDFText_GetMatrix")]
    private static partial int GetCharMatrix(nint text, int index, Matrix* matrix);

    [LibraryImport(Library, EntryPoint = "FPDFText_GetCharOrigin")]
    private static partial int GetCharOrigin(nint text, int index, double* x, double* y);

    [LibraryImport(Library, EntryPoint = "FPDFText_GetLooseCharBox")]
    private static partial int GetLooseBox(nint text, int index, RectF* rect);

    [LibraryImport(Library, EntryPoint = "FPDFLink_Enumerate")]
    private static partial int NextLink(nint page, int* position, nint* link);

    [LibraryImport(Library, EntryPoint = "FPDFLink_GetAction")]
    private static partial nint GetLinkAction(nint link);

    [LibraryImport(Library, EntryPoint = "FPDFLink_GetAnnotRect")]
    private static partial int GetLinkRect(nint link, RectF* rect);

    [LibraryImport(Library, EntryPoint = "FPDFAction_GetURIPath")]
    private static partial uint GetActionUrl(nint document, nint action, byte* buffer, uint size);
}
