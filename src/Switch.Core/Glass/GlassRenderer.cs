using System.Runtime.CompilerServices;
using Switch.Core.Orb;

namespace Switch.Core.Glass;

/// <summary>Everything that decides how one frame looks.</summary>
public readonly record struct GlassState
{
    public required int Slices { get; init; }
    public required float Open { get; init; }
    public required float Radius { get; init; }
    public float Liquid { get; init; }
    public double Time { get; init; }

    /// <summary>0..1 while the entrance ripple plays, otherwise 1.</summary>
    public float Ripple { get; init; }

    public float PullX { get; init; }
    public float PullY { get; init; }

    /// <summary>Progress arc in turns: where it starts and how long it is. No arc when the length is 0.</summary>
    public float ArcStart { get; init; }

    public float ArcLength { get; init; }

    /// <summary>Position of the frame's top-left pixel on screen, to line up with the backdrop.</summary>
    public int ScreenLeft { get; init; }

    public int ScreenTop { get; init; }
}

/// <summary>
/// Draws the liquid glass on the CPU. The orb and ring are one distance field, so they merge like
/// droplets, and the field's slope bends whatever is behind the glass. Plain maths rather than a GPU
/// shader means it looks the same on every PC, including virtual machines and remote desktops.
/// </summary>
public sealed class GlassRenderer
{
    private const float Gap = 0.05f;
    private const float Corner = 0.17f;

    private float[] _distance = [];
    private float[] _length = [];
    private float[] _turn = [];

    // Where each pixel sits within its slice. Only changes with the number of slices.
    private float[] _across = [];
    private float[] _along = [];
    private byte[] _slice = [];
    private int _slices;

    /// <summary>Frame width and height in pixels.</summary>
    public int Size { get; private set; }

    private float Unit => Size / (2 * RingGeometry.WindowHalf);

    public void Resize(int size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 8);
        if (size == Size) return;
        Size = size;
        _distance = new float[size * size];
        _length = new float[size * size];
        _turn = new float[size * size];
        _across = new float[size * size];
        _along = new float[size * size];
        _slice = new byte[size * size];
        _slices = 0;
        var inverse = 1 / Unit;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                float px = (x + 0.5f - size / 2f) * inverse, py = (size / 2f - y - 0.5f) * inverse;
                _length[y * size + x] = MathF.Sqrt(px * px + py * py);
                _turn[y * size + x] = MathF.Atan2(px, py); // clockwise from the top
            }
        }
    }

    private void Divide(int slices)
    {
        if (slices == _slices) return;
        _slices = slices;
        var width = MathF.Tau / slices;
        for (var i = 0; i < _turn.Length; i++)
        {
            var nearest = MathF.Floor(_turn[i] / width + 0.5f);
            var (sin, cos) = MathF.SinCos(_turn[i] - width * nearest);
            _across[i] = _length[i] * Math.Abs(sin);
            _along[i] = _length[i] * cos;
            _slice[i] = (byte)(((int)nearest % slices + slices) % slices);
        }
    }

    /// <summary>Draws into premultiplied BGRA. Without a backdrop the glass is translucent instead of refracting.</summary>
    public void Render(Span<uint> target, in GlassState state, ReadOnlySpan<float> lift, Backdrop? backdrop)
    {
        if (target.Length < Size * Size) throw new ArgumentException("Target is smaller than the frame", nameof(target));
        if (backdrop is { IsEmpty: true }) backdrop = null;
        Divide(state.Slices);
        var frame = new Frame(this, state, lift, backdrop);
        // When only the orb is showing, skip everything that is certain to be empty.
        var reach = state.Open < 0.01f && state.Ripple >= 1
            ? Math.Max(state.Radius + 0.62f, state.ArcLength > 0 ? state.Radius + 0.35f : 0)
            : RingGeometry.WindowHalf;
        var half = Math.Min(Size / 2, (int)MathF.Ceiling(reach * Unit) + 1);
        int from = Size / 2 - half, to = Math.Min(Size, Size / 2 + half + 1);

        target[..(Size * Size)].Clear();
        unsafe
        {
            fixed (uint* pointer = target)
            {
                var pixels = (nint)pointer;
                var size = Size;
                Run(from, to, y => frame.Measure(y, from, to));
                Run(from, to, y => frame.Shade(y, from, to, new Span<uint>((uint*)pixels + y * size, size)));
            }
        }
    }

    private static void Run(int from, int to, Action<int> row)
    {
        if (to - from < 120)
        {
            for (var y = from; y < to; y++) row(y);
        }
        else
        {
            Parallel.For(from, to, row);
        }
    }

    private static float Smooth(float low, float high, float x)
    {
        var t = Math.Clamp((x - low) / (high - low), 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static float Mix(float a, float b, float t) => a + (b - a) * t;

    /// <summary>Smallest of two distances, blended where they are close so shapes flow together.</summary>
    private static float Merge(float a, float b, float k)
    {
        var h = Math.Max(k - Math.Abs(a - b), 0) / k;
        return Math.Min(a, b) - h * h * k * 0.25f;
    }

    private sealed class Frame
    {
        private readonly GlassRenderer _owner;
        private readonly GlassState _s;
        private readonly float[] _lift;
        private readonly Backdrop? _backdrop;
        private readonly int _size;
        private readonly float _unit;
        private readonly float _pixel;
        private readonly float _edgeCos;
        private readonly float _edgeSin;
        private readonly float _ringMiddle;
        private readonly float _ringHalf;
        private readonly float _merge;

        public Frame(GlassRenderer owner, in GlassState state, ReadOnlySpan<float> lift, Backdrop? backdrop)
        {
            _owner = owner;
            _s = state;
            _lift = lift.ToArray();
            _backdrop = backdrop;
            _size = owner.Size;
            _unit = owner.Unit;
            _pixel = 1 / _unit;
            (_edgeSin, _edgeCos) = MathF.SinCos(MathF.PI / state.Slices);
            _ringMiddle = Mix(0.35f, RingGeometry.RingMiddle, state.Open);
            _ringHalf = Mix(0.12f, RingGeometry.RingHalfWidth, state.Open);
            _merge = Mix(0.5f, 0.04f, Smooth(0.3f, 1, state.Open));
        }

        private float LiftAt(int pixel)
        {
            var slice = _owner._slice[pixel];
            return slice < _lift.Length ? _lift[slice] : 0;
        }

        /// <summary>First pass: how far each pixel is from the glass edge (negative inside).</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Measure(int y, int from, int to)
        {
            var py = (_size / 2f - y - 0.5f) * _pixel;
            var k = Math.Clamp(_s.Radius * 0.67f, 0.01f, 0.35f);
            for (var x = from; x < to; x++)
            {
                var i = y * _size + x;
                var px = (x + 0.5f - _size / 2f) * _pixel;
                var length = _owner._length[i];
                float dx = px - _s.PullX, dy = py - _s.PullY;
                var d = Merge(length - _s.Radius, MathF.Sqrt(dx * dx + dy * dy) - _s.Radius * 0.64f, k);
                if (_s.Open >= 0.01f) d = Merge(d, Ring(length, i), _merge);
                _owner._distance[i] = d;
            }
        }

        private float Ring(float length, int pixel)
        {
            var lift = LiftAt(pixel);
            var corner = Corner * _s.Open;
            var across = Math.Abs(length - _ringMiddle) - (_ringHalf + lift * 0.07f) + corner;
            var along = _owner._across[pixel] * _edgeCos - _owner._along[pixel] * _edgeSin + Gap * _s.Open - lift * 0.015f + corner;
            float ax = Math.Max(across, 0), ay = Math.Max(along, 0);
            return Math.Min(Math.Max(across, along), 0) + MathF.Sqrt(ax * ax + ay * ay) - corner;
        }

        /// <summary>Second pass: shadow, bent backdrop, liquid and highlights.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Shade(int y, int from, int to, Span<uint> row)
        {
            var distance = _owner._distance;
            var py = (_size / 2f - y - 0.5f) * _pixel;
            var shadowRow = Math.Max(from, y - (int)(0.1f * _unit)) * _size;
            int above = Math.Max(from, y - 1) * _size, below = Math.Min(to - 1, y + 1) * _size;
            for (var x = from; x < to; x++)
            {
                var i = y * _size + x;
                var d = distance[i];
                var length = _owner._length[i];

                // Everything below is premultiplied. Past half a unit the shadow has faded out completely.
                var shadow = distance[shadowRow + x];
                var alpha = shadow > 0.46f ? 0 : Math.Max(0, 0.34f * MathF.Exp(-Math.Max(shadow, 0) * 7) - 0.014f);
                if (alpha == 0 && d >= _pixel && _s.Ripple >= 1 && _s.ArcLength <= 0) continue;
                float r = 0, g = 0.05f * alpha, b = 0.06f * alpha;

                if (d < _pixel)
                {
                    var px = (x + 0.5f - _size / 2f) * _pixel;
                    var gx = distance[y * _size + Math.Min(to - 1, x + 1)] - distance[y * _size + Math.Max(from, x - 1)];
                    var gy = distance[above + x] - distance[below + x];
                    var slope = Math.Max(MathF.Sqrt(gx * gx + gy * gy), 1e-5f);
                    Glass(x, y, i, px, py, length, d, gx / slope, gy / slope, out var cr, out var cg, out var cb, out var ca);
                    var cover = Smooth(-_pixel, _pixel, -d) * ca;
                    r = Mix(r, cr, cover);
                    g = Mix(g, cg, cover);
                    b = Mix(b, cb, cover);
                    alpha = Mix(alpha, 1, cover);
                }

                if (_s.Ripple < 1) Ripples(length, d < 0 ? alpha : 0, ref r, ref g, ref b, ref alpha);
                if (_s.ArcLength > 0) Arc(length, _owner._turn[i], ref r, ref g, ref b, ref alpha);
                row[x] = Pack(r, g, b, alpha);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Glass(int x, int y, int pixel, float px, float py, float length, float d, float nx, float ny,
            out float r, out float g, out float b, out float alpha)
        {
            var orb = 1 - Smooth(0.82f, 1.15f, length); // 1 in the orb, 0 in the ring
            var depth = Math.Clamp(-d / Mix(0.24f, 0.46f, orb), 0, 1);
            var hot = _s.Open > 0.3f ? LiftAt(pixel) * (1 - orb) : 0;

            if (_backdrop is { } backdrop)
            {
                // Bend the view inwards near the edge, a little more for red than blue.
                var bend = (1 - MathF.Sqrt(Math.Max(0, 1 - (1 - depth) * (1 - depth)))) * _unit * Mix(0.7f, 1.15f, orb) * Smooth(0, 0.12f, length);
                float ox = -nx * bend, oy = ny * bend;
                float bx = x + _s.ScreenLeft - backdrop.Left - px * _unit * 0.12f * orb;
                float by = y + _s.ScreenTop - backdrop.Top + py * _unit * 0.12f * orb;
                var soft = orb < 0.5f;
                backdrop.Sample(bx + ox, by + oy, soft, out r, out g, out b);
                if (bend > 2)
                {
                    backdrop.Sample(bx + ox * 1.1f, by + oy * 1.1f, soft, out r, out _, out _);
                    backdrop.Sample(bx + ox * 0.9f, by + oy * 0.9f, soft, out _, out _, out b);
                }

                alpha = 1;
                Tint(ref r, ref g, ref b, 0.03f, 0.17f, 0.19f, Mix(0.16f, 0.05f, orb));
            }
            else
            {
                (r, g, b) = (0.10f, 0.30f, 0.32f);
                alpha = 0.55f;
            }

            Tint(ref r, ref g, ref b, 0.97f, 1, 0.99f, 0.05f + hot * 0.74f);

            float qx = px / _s.Radius, qy = py / _s.Radius;
            if (orb > 0 && _s.Liquid > 0.01f)
            {
                var time = (float)(_s.Time % 1000);
                var level = qy + 0.12f + 0.13f * MathF.Sin(qx * 2.6f + time * 1.3f) + 0.05f * MathF.Sin(qx * 5 - time * 1.9f);
                var fill = (1 - Smooth(-0.1f, 0.1f, level)) * 0.8f * _s.Liquid * orb;
                var warm = Math.Clamp(0.5f + qx * 0.4f - qy * 0.3f, 0, 1);
                Tint(ref r, ref g, ref b, 1, Mix(0.36f, 0.66f, warm), Mix(0.22f, 0.36f, warm), fill);
                alpha = Math.Max(alpha, fill + 0.2f);
            }

            // Light comes from the top left, with a fainter reflection opposite.
            var facing = nx * -0.6f + ny * 0.8f;
            float lit = Math.Max(facing, 0), back = Math.Max(-facing, 0);
            var shade = (1 - depth) * (1 - depth) * (1 - depth);
            var rim = Smooth(-0.045f, -0.008f, d);
            var glow = rim * (0.12f + 0.85f * lit * lit * MathF.Sqrt(lit) + 0.5f * back * back * back)
                       + shade * (0.16f * lit + 0.09f * back) - shade * 0.1f * (1 - Math.Abs(facing));
            float hx = qx * 0.78f + 0.27f, hy = qy * 0.78f - 0.42f;
            float ha = (hx * 0.8f - hy * 0.6f) * 0.55f, hb = (hx * 0.6f + hy * 0.8f) * 1.6f;
            if (orb > 0) glow += 0.28f * orb * (1 - Smooth(0, 0.2f, MathF.Sqrt(ha * ha + hb * hb)));

            r = Math.Clamp(r + glow, 0, 1);
            g = Math.Clamp(g + glow, 0, 1);
            b = Math.Clamp(b + glow, 0, 1);
            alpha = Math.Clamp(Math.Max(alpha, 0.55f + hot * 0.4f) + Math.Max(glow, 0), 0, 1);
        }

        private void Ripples(float length, float hidden, ref float r, ref float g, ref float b, ref float alpha)
        {
            for (var i = 0; i < 2; i++)
            {
                var t = Math.Clamp(_s.Ripple * 1.35f - i * 0.35f, 0, 1);
                if (t < 0.001f) continue;
                var at = Mix(0.5f, 2.55f, 1 - (1 - t) * (1 - t));
                var band = (1 - Smooth(0, 0.05f, Math.Abs(length - at) - 0.02f)) * (1 - t) * 0.9f * (1 - hidden);
                Over(1, 0.86f, 0.78f, band, ref r, ref g, ref b, ref alpha);
            }
        }

        private void Arc(float length, float turn, ref float r, ref float g, ref float b, ref float alpha)
        {
            var band = 1 - Smooth(-_pixel, _pixel, Math.Abs(length - _s.Radius - 0.22f) - 0.035f);
            if (band <= 0) return;
            var along = turn / MathF.Tau - _s.ArcStart;
            along -= MathF.Floor(along);
            Over(1, 1, 1, band * (along < _s.ArcLength ? 1 : 0.22f), ref r, ref g, ref b, ref alpha);
        }

        private static void Tint(ref float r, ref float g, ref float b, float tr, float tg, float tb, float amount)
        {
            r = Mix(r, tr, amount);
            g = Mix(g, tg, amount);
            b = Mix(b, tb, amount);
        }

        private static void Over(float cr, float cg, float cb, float amount, ref float r, ref float g, ref float b, ref float alpha)
        {
            r = Mix(r, cr, amount);
            g = Mix(g, cg, amount);
            b = Mix(b, cb, amount);
            alpha = Mix(alpha, 1, amount);
        }

        private static uint Pack(float r, float g, float b, float alpha)
        {
            var a = (uint)(Math.Clamp(alpha, 0, 1) * 255 + 0.5f);
            // Premultiplied colour can never exceed its alpha.
            return a << 24
                   | Math.Min(a, (uint)(Math.Clamp(r, 0, 1) * 255 + 0.5f)) << 16
                   | Math.Min(a, (uint)(Math.Clamp(g, 0, 1) * 255 + 0.5f)) << 8
                   | Math.Min(a, (uint)(Math.Clamp(b, 0, 1) * 255 + 0.5f));
        }
    }
}
