using System.Runtime.CompilerServices;

namespace Switch.Core.Glass;

/// <summary>
/// The pixels behind the orb (BGRX, one int each) plus a softer half-size copy for frosted areas.
/// Lives only in memory and is overwritten by the next capture.
/// </summary>
public sealed class Backdrop
{
    private int[] _soft = [];

    public int[] Pixels { get; private set; } = [];
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>Screen position of the first pixel.</summary>
    public int Left { get; set; }

    public int Top { get; set; }

    public bool IsEmpty => Width == 0 || Height == 0;

    public bool SameAs(Backdrop other) =>
        Left == other.Left && Top == other.Top && Width == other.Width && Pixels.AsSpan().SequenceEqual(other.Pixels);

    public void Resize(int width, int height)
    {
        if (width == Width && height == Height) return;
        Width = width;
        Height = height;
        Pixels = new int[width * height];
        _soft = new int[Math.Max(1, width / 2) * Math.Max(1, height / 2)];
    }

    /// <summary>Rebuilds the soft copy after <see cref="Pixels"/> changes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Soften()
    {
        int w = Width / 2, h = Height / 2;
        for (var y = 0; y < h; y++)
        {
            var row = y * 2 * Width;
            for (var x = 0; x < w; x++)
            {
                var i = row + x * 2;
                int a = Pixels[i], b = Pixels[i + 1], c = Pixels[i + Width], d = Pixels[i + Width + 1];
                // Average four pixels, two channels at a time.
                var rb = ((a & 0xFF00FF) + (b & 0xFF00FF) + (c & 0xFF00FF) + (d & 0xFF00FF)) >> 2 & 0xFF00FF;
                var g = ((a & 0xFF00) + (b & 0xFF00) + (c & 0xFF00) + (d & 0xFF00)) >> 2 & 0xFF00;
                _soft[y * w + x] = rb | g;
            }
        }
    }

    /// <summary>Smoothly sampled colour as 0..1 red, green, blue. Points outside use the nearest edge.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Sample(float x, float y, bool soft, out float r, out float g, out float b)
    {
        int w = Width, h = Height;
        var source = Pixels;
        if (soft && w >= 2 && h >= 2)
        {
            source = _soft;
            w /= 2;
            h /= 2;
            x = x * 0.5f - 0.25f;
            y = y * 0.5f - 0.25f;
        }

        x = Math.Clamp(x, 0, w - 1);
        y = Math.Clamp(y, 0, h - 1);
        int x0 = (int)x, y0 = (int)y;
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        float fx = x - x0, fy = y - y0;
        float wa = (1 - fx) * (1 - fy), wb = fx * (1 - fy), wc = (1 - fx) * fy, wd = fx * fy;
        int a = source[y0 * w + x0], c1 = source[y0 * w + x1], c2 = source[y1 * w + x0], d = source[y1 * w + x1];
        const float scale = 1 / 255f;
        r = ((a >> 16 & 255) * wa + (c1 >> 16 & 255) * wb + (c2 >> 16 & 255) * wc + (d >> 16 & 255) * wd) * scale;
        g = ((a >> 8 & 255) * wa + (c1 >> 8 & 255) * wb + (c2 >> 8 & 255) * wc + (d >> 8 & 255) * wd) * scale;
        b = ((a & 255) * wa + (c1 & 255) * wb + (c2 & 255) * wc + (d & 255) * wd) * scale;
    }

    /// <summary>Average brightness (0..1) of a box centred on a screen point. Decides label colour.</summary>
    public float Brightness(double screenX, double screenY, int halfWidth, int halfHeight)
    {
        if (IsEmpty) return 0;
        float total = 0;
        var count = 0;
        for (var y = -2; y <= 2; y++)
        {
            for (var x = -4; x <= 4; x++)
            {
                Sample((float)(screenX - Left + x * halfWidth / 4.0), (float)(screenY - Top + y * halfHeight / 2.0), true,
                    out var r, out var g, out var b);
                total += 0.2126f * r + 0.7152f * g + 0.0722f * b;
                count++;
            }
        }

        return total / count;
    }
}
