namespace Switch.Core.Conversion.PdfToWord;

/// <summary>Works out which lines form a paragraph, and how it's aligned and indented.</summary>
internal sealed class ParagraphReader(List<List<Line>> rows, double left, double right, Dictionary<double, double> pitches)
{
    private const double Same = 2;

    public List<Paragraph> Read()
    {
        var result = new List<Paragraph>();
        foreach (var chunk in Chunks())
        {
            // Text can be set narrower than the column. With enough lines, the longest shows how wide.
            var widest = chunk.Max(l => l.Line.Box.Right);
            var end = chunk.Count >= 3 && widest - left > (right - left) * 0.6 ? widest : right;
            var lines = new List<Line>();
            Marker? marker = null;
            for (var i = 0; i < chunk.Count; i++)
            {
                if (lines.Count > 0 && Breaks(chunk, i, lines, marker, end)) Finish();
                if (lines.Count == 0) marker = chunk[i].Tabs ? null : Markers.Read(chunk[i].Line);
                lines.Add(chunk[i].Line);
            }

            Finish();

            void Finish()
            {
                result.Add(Make(lines, marker, end));
                lines = [];
            }
        }

        return result;
    }

    /// <summary>Splits the lines where the space between them, the size or the weight clearly changes.</summary>
    private List<List<(Line Line, bool Tabs)>> Chunks()
    {
        var chunks = new List<List<(Line Line, bool Tabs)>>();
        foreach (var row in rows)
        {
            var line = PageReader.WithTabs(row, right);
            var tabs = line.Pieces.Exists(p => p.Tab is not null);
            var before = chunks.Count == 0 ? default : chunks[^1][^1];
            if (before.Line is null || before.Tabs || tabs || Apart(before.Line, line, chunks[^1])) chunks.Add([]);
            chunks[^1].Add((line, tabs));
        }

        return chunks;
    }

    private bool Apart(Line a, Line b, List<(Line Line, bool Tabs)> chunk)
    {
        if (Math.Abs(a.Size - b.Size) > Math.Max(a.Size, b.Size) * 0.1) return true;
        var gap = b.Baseline - a.Baseline;
        var usual = chunk.Count > 1 ? a.Baseline - chunk[^2].Line.Baseline : pitches.GetValueOrDefault(a.Size, 1.35) * a.Size;
        if (gap > usual * 1.18 + 0.7 || gap > a.Size * 2.6) return true;
        return a.Bold != b.Bold && (chunk.TrueForAll(l => l.Line.Bold == a.Bold)) && (a.Bold || b.Pieces[0].Style.Bold);
    }

    private bool Breaks(List<(Line Line, bool Tabs)> chunk, int i, List<Line> lines, Marker? marker, double end)
    {
        var (before, line) = (chunk[i - 1].Line, chunk[i].Line);
        if (Markers.Read(line) is { } next && (next.Bullet || next.Pattern.Length > 1 && line.Box.Left < before.Box.Left + Same || marker is null)) return true;

        // If the next word would have fitted, the line ended on purpose.
        var space = before.Size * 0.25;
        var centered = Math.Abs(before.Box.CenterX - (left + end) / 2) < 3 && before.Box.Left > left + before.Size;
        var room = centered ? end - left - before.Box.Width : end - before.Box.Right;
        if (room > line.FirstWord + space + before.Size * 0.6) return true;
        if (centered && Math.Abs(line.Box.CenterX - before.Box.CenterX) < 3) return false;

        var indent = before.Size * 0.7;
        if (marker is not null) return line.Box.Left < marker.Left - indent && line.Box.Left < lines[0].Box.Left - Same;
        if (line.Box.Left > before.Box.Left + indent)
        {
            // Either a new paragraph with an indented first line, or the second line of a hanging one.
            var hanging = lines.Count == 1 && i + 1 < chunk.Count && Math.Abs(chunk[i + 1].Line.Box.Left - line.Box.Left) < Same && before.Box.Left <= left + indent;
            return !hanging;
        }

        return line.Box.Left < before.Box.Left - indent && lines.Count > 1;
    }

    private Paragraph Make(List<Line> lines, Marker? marker, double end)
    {
        var first = lines[0];
        var body = lines.Skip(1).ToList();
        var paragraph = new Paragraph
        {
            Lines = lines,
            Marker = marker,
            Box = Box.Around(lines.Select(l => l.Box)),
            Right = right,
            Pitch = lines.Count > 1 ? (lines[^1].Baseline - first.Baseline) / (lines.Count - 1) : 0,
        };
        var start = marker?.Left ?? (body.Count > 0 ? body.Min(l => l.Box.Left) : first.Box.Left);
        if (marker is not null && body.Count > 0 && Math.Abs(body[0].Box.Left - marker.Left) > first.Size * 0.7) start = body[0].Box.Left;
        (paragraph.Left, paragraph.FirstLine) = (start, first.Box.Left - start);

        double leftGap = paragraph.Box.Left - left, rightGap = right - paragraph.Box.Right;
        if (marker is null && lines.Count == 1)
        {
            if (first.Pieces.Exists(p => p.Tab is not null)) return paragraph;
            var width = right - left;
            if (leftGap > Math.Max(6, width * 0.04) && Math.Abs(leftGap - rightGap) < Math.Max(3, width * 0.015)) paragraph.Align = Alignment.Center;
            else if (rightGap < Same && leftGap > width * 0.3) paragraph.Align = Alignment.Right;
        }
        else if (lines.Count > 1)
        {
            var evenLeft = body.Count < 2 || Spread(body, l => l.Box.Left) < Same;
            var evenRight = Spread(lines.SkipLast(1), l => l.Box.Right) < Same;
            if (evenLeft && evenRight && lines.Count > 2 && Math.Abs(lines[0].Box.Right - end) < Same * 2) paragraph.Align = Alignment.Justify;
            else if (Spread(lines, l => l.Box.Left) < Same) paragraph.Align = Alignment.Left;
            else if (Spread(lines, l => l.Box.CenterX) < Same * 1.5) paragraph.Align = Alignment.Center;
            else if (Spread(lines, l => l.Box.Right) < Same && leftGap > first.Size) paragraph.Align = Alignment.Right;
        }

        if (paragraph.Align is Alignment.Center or Alignment.Right) (paragraph.Left, paragraph.FirstLine) = (left, 0);
        if (PageReader.IsRightToLeft(first.Text) && paragraph.Align != Alignment.Center) (paragraph.Left, paragraph.FirstLine) = (left, 0);

        // A quote or note set in from both sides stays narrow.
        if (paragraph.Align is Alignment.Left or Alignment.Justify && lines.Count > 2 && end < right - 12 && leftGap > 12) paragraph.Right = end;
        return paragraph;
    }

    private static double Spread(IEnumerable<Line> lines, Func<Line, double> value)
    {
        var values = lines.Select(value).ToList();
        return values.Count == 0 ? 0 : values.Max() - values.Min();
    }
}
