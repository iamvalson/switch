using System.Text.RegularExpressions;

namespace Switch.Core.Conversion.PdfToWord;

/// <summary>Recognises the bullets and numbers that start list items.</summary>
internal static partial class Markers
{
    private const string Bullets = "•◦▪▫●○■□◆◇➢❖✓✔✗✘☐☑☒‣⁃→»∙⚫";
    private const string WeakBullets = "-–—*·o";

    public static Marker? Read(Line line)
    {
        var count = 1;
        while (count < line.Pieces.Count && !line.Pieces[count].SpaceBefore && line.Pieces[count].Tab is null) count++;
        if (count == line.Pieces.Count || count > 3) return null;
        var word = string.Concat(line.Pieces.Take(count).Select(p => p.Text));
        var gap = line.Pieces[count].Box.Left - line.Pieces[count - 1].Box.Right;
        var left = line.Pieces[count].Box.Left;
        if (word.Length == 1)
        {
            if (Bullets.Contains(word[0])) return new("bullet", word, 0, count, left);
            if (WeakBullets.Contains(word[0]) && gap > line.Size * 0.45) return new("bullet", word == "o" ? "◦" : word, 0, count, left);
        }

        var match = Number().Match(word);
        if (!match.Success) return null;
        var (open, value, close) = (match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value);
        if (open == "(" && close == ".") return null;
        var pattern = $"{open}%{close}";
        if (int.TryParse(value, out var number)) return number is > 0 and < 1000 ? new("decimal", pattern, number, count, left) : null;

        // A single capital could be someone's initial, so it needs some room after it.
        if (close == "." && char.IsUpper(value[0]) && gap < line.Size * 0.4) return null;
        var upper = char.IsUpper(value[0]);
        if (value.Length > 1 || value.ToLowerInvariant() is "i" or "v" or "x")
            return Roman(value.ToLowerInvariant()) is > 0 and var roman ? new(upper ? "upperRoman" : "lowerRoman", pattern, roman, count, left) : null;
        return new(upper ? "upperLetter" : "lowerLetter", pattern, char.ToLowerInvariant(value[0]) - 'a' + 1, count, left);
    }

    /// <summary>Reads "i", "v" or "x" as a letter, for lists that go "g, h, i".</summary>
    public static Marker? AsLetter(Marker marker) => (marker.Format, marker.Number) switch
    {
        ("lowerRoman", 1) => marker with { Format = "lowerLetter", Number = 9 },
        ("lowerRoman", 5) => marker with { Format = "lowerLetter", Number = 22 },
        ("lowerRoman", 10) => marker with { Format = "lowerLetter", Number = 24 },
        ("upperRoman", 1) => marker with { Format = "upperLetter", Number = 9 },
        ("upperRoman", 5) => marker with { Format = "upperLetter", Number = 22 },
        ("upperRoman", 10) => marker with { Format = "upperLetter", Number = 24 },
        _ => null,
    };

    private static int Roman(string text)
    {
        (string, int)[] values = [("xl", 40), ("l", 50), ("x", 10), ("ix", 9), ("v", 5), ("iv", 4), ("i", 1)];
        var (total, rest) = (0, text);
        foreach (var (letters, value) in values.OrderByDescending(v => v.Item2))
        {
            while (rest.StartsWith(letters, StringComparison.Ordinal))
            {
                total += value;
                rest = rest[letters.Length..];
            }
        }

        return rest.Length == 0 ? total : 0;
    }

    [GeneratedRegex(@"^(\(?)(\d{1,3}|[a-zA-Z]|[ivxl]{2,6}|[IVXL]{2,6})([.)])$")]
    private static partial Regex Number();
}
