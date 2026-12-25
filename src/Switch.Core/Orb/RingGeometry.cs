namespace Switch.Core.Orb;

/// <summary>
/// Shape of the orb and ring in "units", with the orb's centre at the origin and y pointing up.
/// The renderer, the hit testing and the label positions all share these numbers.
/// </summary>
public static class RingGeometry
{
    /// <summary>Half the width of the orb window.</summary>
    public const float WindowHalf = 2.65f;

    public const float OrbResting = 0.52f;
    public const float OrbActive = 0.80f;
    public const float RingMiddle = 1.68f;
    public const float RingHalfWidth = 0.45f;

    /// <summary>Inside this radius the pointer is over the orb, not a slice.</summary>
    public const float SliceInner = 1.05f;

    /// <summary>Slightly past the glass edge, so a drop that lands just outside still counts.</summary>
    public const float SliceOuter = 2.45f;

    /// <summary>The slice under a point, counted clockwise from the top, or -1.</summary>
    public static int HitTest(double x, double y, int slices)
    {
        if (slices <= 0) return -1;
        var r = Math.Sqrt(x * x + y * y);
        if (!(r >= SliceInner && r <= SliceOuter)) return -1;
        var width = Math.Tau / slices;
        var index = (int)Math.Floor(Math.Atan2(x, y) / width + 0.5);
        return (index % slices + slices) % slices;
    }

    /// <summary>Centre of a slice at the given distance from the orb.</summary>
    public static (double X, double Y) SliceCentre(int index, int slices, double radius = RingMiddle)
    {
        var angle = index * Math.Tau / slices;
        return (Math.Sin(angle) * radius, Math.Cos(angle) * radius);
    }
}
