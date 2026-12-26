using System.Text;

namespace Switch.Core.Conversion.PdfToWord;

/// <summary>Something placed in the document, top to bottom.</summary>
internal abstract class Block
{
    public Box Box { get; set; }
}

internal enum Alignment
{
    Left,
    Center,
    Right,
    Justify,
}

/// <summary>Pieces next to each other on one line.</summary>
internal sealed class Line : Block
{
    public Line(List<Piece> pieces)
    {
        Pieces = pieces;
        var main = pieces.Where(p => p.Style.Script == 0).DefaultIfEmpty(pieces[0]).ToList();
        Size = main.GroupBy(p => p.Style.Size).MaxBy(g => g.Sum(p => p.Text.Length))!.Key;
        Baseline = main.GroupBy(p => Math.Round(p.Baseline, 1)).MaxBy(g => g.Sum(p => p.Text.Length))!.Key;
        Box = new(pieces.Min(p => p.Box.Left), Baseline - Size * 0.8, pieces.Max(p => p.Box.Right), Baseline + Size * 0.2);
    }

    public List<Piece> Pieces { get; }
    public double Size { get; }
    public double Baseline { get; }
    public int Length => Pieces.Sum(p => p.Text.Length);
    public bool Bold => Pieces.All(p => p.Style.Bold);

    public string Text
    {
        get
        {
            var text = new StringBuilder();
            foreach (var p in Pieces)
            {
                if (p.Tab is not null) text.Append('\t');
                else if (p.SpaceBefore && text.Length > 0) text.Append(' ');
                text.Append(p.Text);
            }

            return text.ToString();
        }
    }

    /// <summary>How much room the first word needs.</summary>
    public double FirstWord
    {
        get
        {
            var end = 1;
            while (end < Pieces.Count && !Pieces[end].SpaceBefore && Pieces[end].Tab is null) end++;
            return Pieces[end - 1].Box.Right - Box.Left;
        }
    }
}

/// <summary>The bullet or number in front of a list item.</summary>
/// <param name="Format">Word's name for the numbering, such as "decimal", or "bullet".</param>
/// <param name="Pattern">What surrounds the number, such as "(%)", or the bullet itself.</param>
/// <param name="Pieces">How many pieces of the first line it takes up.</param>
/// <param name="Left">Where the text after it starts.</param>
internal sealed record Marker(string Format, string Pattern, int Number, int Pieces, double Left)
{
    public bool Bullet => Format == "bullet";
}

internal sealed class Paragraph : Block
{
    public required List<Line> Lines { get; init; }
    public Alignment Align { get; set; }

    /// <summary>Where the lines start and may end, and how much further the first one starts.</summary>
    public double Left { get; set; }
    public double Right { get; set; }
    public double FirstLine { get; set; }

    /// <summary>Distance between its lines, or 0 for a single line.</summary>
    public double Pitch { get; set; }
    public Marker? Marker { get; set; }

    /// <summary>Which numbered list it's in and how deep, once that's known.</summary>
    public (int List, int Level)? Item { get; set; }

    /// <summary>1 to 6 for headings, 0 for the title, or null for normal text.</summary>
    public int? Heading { get; set; }
    public Rule? Above { get; set; }
    public Rule? Below { get; set; }

    public double Size => Lines.GroupBy(l => l.Size).MaxBy(g => g.Sum(l => l.Length))!.Key;
    public int Length => Lines.Sum(l => l.Length);
    public string Text => string.Join(' ', Lines.Select(l => l.Text));
    public IEnumerable<Piece> Pieces => Lines.SelectMany(l => l.Pieces);
}

internal sealed record Border(double Thickness, int Color);

internal sealed class Cell
{
    public required int Row { get; set; }
    public required int Column { get; init; }
    public int Rows { get; init; } = 1;
    public int Columns { get; init; } = 1;
    public Box Box { get; set; }
    public List<Block> Blocks { get; set; } = [];
    public int? Fill { get; set; }
    public Border? Left { get; set; }
    public Border? Top { get; set; }
    public Border? Right { get; set; }
    public Border? Bottom { get; set; }
}

internal sealed class Table : Block
{
    public required double[] X { get; init; }
    public required double[] Y { get; set; }
    public required List<Cell> Cells { get; init; }

    /// <summary>The first row appears again on every page the table continues on.</summary>
    public bool RepeatHeader { get; set; }

    /// <summary>Space between a cell's side and its text.</summary>
    public double Padding { get; set; }
}

internal sealed class Picture : Block
{
    public int Page { get; init; }
    public int Turn { get; init; }

    /// <summary>The finished picture, for scans. Otherwise it's drawn from the page.</summary>
    public byte[]? Data { get; set; }

    /// <summary>Behind text that runs over it.</summary>
    public bool Behind { get; set; }

    /// <summary>With text running next to it.</summary>
    public bool Beside { get; set; }

    /// <summary>Space kept free below it when text runs next to it.</summary>
    public double Room { get; set; }
}

/// <summary>A horizontal line across the text.</summary>
internal sealed class Separator(Rule rule) : Block
{
    public Rule Rule { get; } = rule;
}

internal sealed record Column(double Left, double Right, List<Block> Blocks);

/// <summary>A band of the page with one or more columns next to each other.</summary>
internal sealed record Zone(double Top, List<Column> Columns)
{
    public bool Divided { get; init; }
}

internal sealed class PageLayout(PageContent content)
{
    public PageContent Content { get; } = content;
    public List<Zone> Zones { get; } = [];

    /// <summary>The rest of a paragraph or table from the page before, if the page starts with that.</summary>
    public Block? Rest { get; set; }

    /// <summary>Pictures behind or beside the text, which keep their exact place.</summary>
    public List<Picture> Floating { get; } = [];
}
