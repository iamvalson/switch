using System.Diagnostics;
using Switch.Core.Glass;
using Switch.Core.Orb;

namespace Switch.Core.Tests;

public class GlassTests
{
    private const int Size = 290;

    [Fact]
    public void Corners_are_clear_so_clicks_pass_through()
    {
        var pixels = Render(Ring(), Solid(0x205050));
        foreach (var i in new[] { 0, Size - 1, Size * (Size - 1), Size * Size - 1 }) Assert.Equal(0u, pixels[i]);
        Assert.Equal(255u, pixels[Centre(0, 0)] >> 24);
    }

    [Fact]
    public void Colour_never_exceeds_alpha()
    {
        // Windows draws garbage for premultiplied pixels that break this rule.
        foreach (var backdrop in new[] { Solid(0xFFFFFF), null })
        {
            foreach (var state in new[] { Ring(), Resting(), Ring() with { Ripple = 0.4f, ArcLength = 0.5f } })
            {
                Assert.All(Render(state, backdrop), p =>
                {
                    var a = p >> 24;
                    Assert.True((p >> 16 & 255) <= a && (p >> 8 & 255) <= a && (p & 255) <= a);
                });
            }
        }
    }

    [Theory]
    [InlineData(0xFFFFFF)]
    [InlineData(0x000000)]
    [InlineData(0x808080)]
    public void The_orb_stands_out_on_plain_screens(int colour)
    {
        var pixels = Render(Resting(), Solid(colour));
        var below = pixels[Centre(0, -0.3)];
        int r = (int)(below >> 16 & 255), g = (int)(below >> 8 & 255), b = (int)(below & 255);
        Assert.True(r > b + 60 && r > g + 30, $"Expected coral liquid, got {below:X8}");
    }

    [Fact]
    public void The_hovered_slice_is_brighter_than_the_others()
    {
        var pixels = Render(Ring(), Solid(0x205050), hovered: 1);
        Assert.True(Green(pixels, 1) > Green(pixels, 3) + 60);
    }

    [Fact]
    public void The_edge_bends_what_is_behind_it()
    {
        // Vertical stripes: refraction must change the picture near the rim compared with no glass.
        var stripes = Solid(0);
        for (var i = 0; i < stripes.Pixels.Length; i++) stripes.Pixels[i] = i % stripes.Width / 6 % 2 == 0 ? 0x2020E0 : 0xE0E020;
        stripes.Soften();
        var pixels = Render(Resting() with { Liquid = 0 }, stripes);
        var changed = 0;
        for (var a = 0.0; a < Math.Tau; a += 0.05)
        {
            var i = Centre(Math.Cos(a) * 0.42, Math.Sin(a) * 0.42);
            var behind = stripes.Pixels[i];
            if (Math.Abs((int)(pixels[i] & 255) - (behind & 255)) > 60) changed++;
        }

        Assert.True(changed > 20, $"Only {changed} rim points were bent");
    }

    [Theory]
    [InlineData(8)]
    [InlineData(363)]
    [InlineData(580)]
    [InlineData(1015)]
    public void Any_display_scale_renders(int size)
    {
        var renderer = new GlassRenderer();
        renderer.Resize(size);
        renderer.Render(new uint[size * size], Ring(), new float[6], Solid(0x334455));
        renderer.Render(new uint[size * size], Resting() with { Radius = 0.02f }, new float[6], null);
    }

    [Fact]
    public void A_backdrop_from_another_place_is_safe()
    {
        var backdrop = Solid(0x445566);
        (backdrop.Left, backdrop.Top) = (-5000, 9000);
        Assert.Equal(255u, Render(Ring(), backdrop)[Centre(0, 0)] >> 24);
        Render(Ring(), new Backdrop());
    }

    [Fact]
    public void Brightness_tells_light_from_dark()
    {
        Assert.InRange(Solid(0xFFFFFF).Brightness(50, 50, 20, 8), 0.99f, 1.01f);
        Assert.InRange(Solid(0).Brightness(50, 50, 20, 8), 0, 0.01f);
        Assert.Equal(0, new Backdrop().Brightness(0, 0, 20, 8));
    }

    [Fact]
    public void A_full_ring_is_quick_enough_to_animate()
    {
        var renderer = new GlassRenderer();
        renderer.Resize(Size);
        var backdrop = Solid(0x123456);
        var target = new uint[Size * Size];
        for (var i = 0; i < 20; i++) renderer.Render(target, Ring(), new float[6], backdrop);
        var best = double.MaxValue;
        for (var i = 0; i < 20; i++)
        {
            var started = Stopwatch.GetTimestamp();
            renderer.Render(target, Ring(), new float[6], backdrop);
            best = Math.Min(best, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"Best frame: {best:0.0} ms");
        // Generous, because shared CI machines are slow. It exists to catch a tenfold slowdown.
        Assert.True(best < 100, $"Best frame took {best:0.0} ms");
    }

    private static GlassState Ring() => new() { Slices = 5, Open = 1, Radius = RingGeometry.OrbActive, Ripple = 1 };

    private static GlassState Resting() => new() { Slices = 5, Open = 0, Radius = RingGeometry.OrbResting, Liquid = 1, Ripple = 1 };

    private static uint[] Render(GlassState state, Backdrop? backdrop = null, int hovered = -1)
    {
        var renderer = new GlassRenderer();
        renderer.Resize(Size);
        var lift = new float[OrbAnimator.MaxSlices];
        if (hovered >= 0) lift[hovered] = 1;
        var pixels = new uint[Size * Size];
        renderer.Render(pixels, state, lift, backdrop);
        return pixels;
    }

    private static int Centre(double x, double y)
    {
        var unit = Size / (2 * RingGeometry.WindowHalf);
        return (int)(Size / 2.0 - y * unit) * Size + (int)(Size / 2.0 + x * unit);
    }

    private static int Green(uint[] pixels, int slice)
    {
        var (x, y) = RingGeometry.SliceCentre(slice, 5);
        return (int)(pixels[Centre(x, y)] >> 8 & 255);
    }

    private static Backdrop Solid(int colour)
    {
        var backdrop = new Backdrop();
        backdrop.Resize(Size, Size);
        backdrop.Pixels.AsSpan().Fill(colour);
        backdrop.Soften();
        return backdrop;
    }
}
