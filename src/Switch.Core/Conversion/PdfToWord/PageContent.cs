namespace Switch.Core.Conversion.PdfToWord;

/// <summary>A rectangle in points, measured from the top left corner of the page.</summary>
internal readonly record struct Box(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;
    public double Height => Bottom - Top;
    public double CenterX => (Left + Right) / 2;
    public double CenterY => (Top + Bottom) / 2;
    public double Area => Math.Max(0, Width) * Math.Max(0, Height);

    public Box Union(Box o) => new(Math.Min(Left, o.Left), Math.Min(Top, o.Top), Math.Max(Right, o.Right), Math.Max(Bottom, o.Bottom));

    public Box Intersect(Box o) => new(Math.Max(Left, o.Left), Math.Max(Top, o.Top), Math.Min(Right, o.Right), Math.Min(Bottom, o.Bottom));

    public Box Grow(double by) => new(Left - by, Top - by, Right + by, Bottom + by);

    public bool Overlaps(Box o) => Left < o.Right && o.Left < Right && Top < o.Bottom && o.Top < Bottom;

    public bool Holds(double x, double y) => x >= Left && x <= Right && y >= Top && y <= Bottom;

    /// <summary>True when the middle of the other box is inside this one.</summary>
    public bool Holds(Box o) => Holds(o.CenterX, o.CenterY);

    public static Box Around(IEnumerable<Box> boxes) => boxes.Aggregate((a, b) => a.Union(b));
}

/// <summary>How text looks. Colours are 0xRRGGBB.</summary>
/// <param name="Stretch">Percentage that makes a replacement font as wide as the one in the PDF.</param>
/// <param name="Script">1 for superscript, -1 for subscript.</param>
internal sealed record TextStyle(string Font, double Size, bool Bold = false, bool Italic = false, int Color = 0)
{
    public bool Underline { get; init; }
    public bool Strike { get; init; }
    public int? Highlight { get; init; }
    public string? Link { get; init; }
    public int Script { get; init; }
    public int Stretch { get; init; } = 100;
}

/// <summary>Part of a line without spaces that looks the same throughout, usually a word.</summary>
internal sealed record Piece(string Text, Box Box, double Baseline, TextStyle Style)
{
    public bool SpaceBefore { get; init; }

    /// <summary>Ends with a hyphen that may only be there because the line ended.</summary>
    public bool Hyphen { get; init; }

    /// <summary>Which object in the PDF drew it, or -1.</summary>
    public int Source { get; init; } = -1;

    /// <summary>Where each character starts, if that's known.</summary>
    public double[]? Edges { get; init; }

    /// <summary>
    /// Splits it where a line under it or colour behind it begins and ends, such as before a comma. The flag tells whether a part is covered.
    /// </summary>
    public List<(Piece Piece, bool Covered)> Split(double from, double to)
    {
        if (Edges is null || Edges.Length != Text.Length || PageReader.IsRightToLeft(Text) || Box.Left > from - 1 && Box.Right < to + 1)
            return [(this, Math.Min(Box.Right, to) - Math.Max(Box.Left, from) > Box.Width * 0.5)];
        var parts = new List<(Piece, bool)>();
        var start = 0;
        for (var i = 1; i <= Text.Length; i++)
        {
            var covered = Covers(i - 1);
            if (i < Text.Length && Covers(i) == covered) continue;
            var box = Box with { Left = Edges[start], Right = i < Text.Length ? Edges[i] : Box.Right };
            parts.Add((this with
            {
                Text = Text[start..i],
                Box = box,
                Edges = Edges[start..i],
                SpaceBefore = SpaceBefore && start == 0,
                Hyphen = Hyphen && i == Text.Length,
            }, covered));
            start = i;
        }

        return parts;

        bool Covers(int i) => (Edges[i] + (i + 1 < Edges.Length ? Edges[i + 1] : Box.Right)) / 2 is var middle && middle > from && middle < to;
    }

    /// <summary>The part of the text that is the page number, in a header or footer.</summary>
    public string? PageNumber { get; init; }

    /// <summary>Where a tab before this piece should take it.</summary>
    public TabStop? Tab { get; init; }
}

/// <param name="Right">The text after the tab ends here, instead of starting here.</param>
internal sealed record TabStop(double X, bool Right, bool Dots);

/// <summary>A straight horizontal or vertical line.</summary>
internal sealed record Rule(double X1, double Y1, double X2, double Y2, double Thickness, int Color, int Source)
{
    public bool Horizontal => Math.Abs(Y2 - Y1) <= Math.Abs(X2 - X1);
    public double Length => Horizontal ? X2 - X1 : Y2 - Y1;
    public Box Box => new(X1, Y1, X2, Y2);
}

/// <summary>A rectangle filled with one colour.</summary>
internal sealed record Fill(Box Box, int Color, int Source);

internal enum ShapeKind
{
    Drawing,
    Outline,
    Image,

    /// <summary>Text at an angle, which is kept as a picture.</summary>
    Text,
}

/// <summary>Anything drawn that isn't upright text, a straight line or a plain rectangle.</summary>
internal sealed record Shape(Box Box, ShapeKind Kind, int Source);

/// <summary>Everything found on a page, before working out what belongs together.</summary>
internal sealed class PageContent(int index, double width, double height)
{
    public int Index { get; } = index;
    public double Width { get; } = width;
    public double Height { get; } = height;

    /// <summary>Quarter turns to the right needed to make the text upright.</summary>
    public int Turn { get; init; }

    public List<Piece> Pieces { get; set; } = [];

    /// <summary>Text that's there for searching but can't be seen, as scanners and scanning apps add.</summary>
    public List<Piece> Invisible { get; set; } = [];

    public List<Rule> Rules { get; set; } = [];
    public List<Fill> Fills { get; set; } = [];
    public List<Shape> Shapes { get; set; } = [];

    /// <summary>Pictures cut out of a scanned page.</summary>
    public List<(Box Box, byte[] Data)> Cuttings { get; } = [];

    /// <summary>Share of the characters whose meaning the PDF doesn't give.</summary>
    public double Garbled { get; init; }

    /// <summary>Objects that end up as text, tables or lines in Word, and so mustn't be in pictures as well.</summary>
    public HashSet<int> Used { get; } = [];

    public Box Bounds => new(0, 0, Width, Height);
}
