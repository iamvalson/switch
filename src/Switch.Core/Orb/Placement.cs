namespace Switch.Core.Orb;

public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom);

public static class Placement
{
    /// <summary>Moves a centre point the shortest distance that keeps the whole ring inside the work area.</summary>
    public static (int X, int Y) Clamp(int x, int y, PixelRect area, int reach) =>
        (ClampAxis(x, area.Left, area.Right, reach), ClampAxis(y, area.Top, area.Bottom, reach));

    /// <summary>Where the orb goes the first time: the right side, a little above the middle.</summary>
    public static (int X, int Y) Default(PixelRect area, int reach) =>
        Clamp(area.Right - reach * 5 / 4, area.Top + (area.Bottom - area.Top) * 2 / 5, area, reach);

    private static int ClampAxis(int value, int low, int high, int reach) =>
        high - low <= reach * 2 ? low + (high - low) / 2 : Math.Clamp(value, low + reach, high - reach);
}
