// Draws the app icon and README pictures with the app's own glass renderer.
// Usage: dotnet run --project tools/AssetGen (from the repository root)
using System.Runtime.InteropServices;
using ImageMagick;
using ImageMagick.Drawing;
using Switch.Core.Conversion;
using Switch.Core.Glass;
using Switch.Core.Orb;

const int size = 900;
Directory.CreateDirectory("assets");
Directory.CreateDirectory("docs");

using var wall = Wallpaper();
var backdrop = new Backdrop();
backdrop.Resize(size, size);
MemoryMarshal.Cast<byte, int>(wall.GetPixels().ToByteArray(PixelMapping.BGRA)!).CopyTo(backdrop.Pixels);
backdrop.Soften();

using (var orb = Icon())
{
    orb.Write("assets/icon.png");
    var icon = new ImageConverter().Convert(Path.GetFullPath("assets/icon.png"), OutputFormat.Ico);
    File.Move(icon.Outputs[0], "assets/switch.ico", overwrite: true);
}

Scene("docs/orb.png", new GlassState { Slices = 5, Open = 0, Radius = RingGeometry.OrbResting, Liquid = 1, Time = 1.2, Ripple = 1 }, -1);
Scene("docs/ring.png", new GlassState { Slices = 5, Open = 1, Radius = RingGeometry.OrbActive, Ripple = 1 }, 1);

void Scene(string path, GlassState state, int hovered)
{
    using var scene = (MagickImage)wall.Clone();
    using var glass = Glass(state, hovered, backdrop, size);
    scene.Composite(glass, CompositeOperator.Over);
    if (state.Open > 0)
    {
        var formats = OutputFormat.For(["photo.png"]);
        var unit = size / (2 * RingGeometry.WindowHalf);
        for (var i = 0; i < formats.Count; i++)
        {
            var (x, y) = RingGeometry.SliceCentre(i, formats.Count);
            Text(scene, formats[i].Label, x * unit, -y * unit, i == hovered);
        }

        Text(scene, "to " + formats[hovered].Label, 0, 0, false);
    }

    scene.Resize(600, 600);
    scene.Write(path);
}

static void Text(MagickImage scene, string text, double x, double y, bool dark) =>
    new Drawables().Font("Segoe-UI-Semibold").FontPointSize(40).Gravity(Gravity.Center)
        .FillColor(dark ? new MagickColor("#10292b") : MagickColors.White).Text(x, y, text).Draw(scene);

// Just the orb over a plain teal fade, cut out as a disc. Icons need solid, simple shapes to read at 16 pixels.
static MagickImage Icon()
{
    const int large = 1960;
    var fade = new Backdrop();
    fade.Resize(large, large);
    for (var i = 0; i < fade.Pixels.Length; i++)
    {
        var t = Math.Clamp(i / large / (double)large * 3 - 1, 0, 1);
        fade.Pixels[i] = (int)(0x5F - 0x45 * t) << 16 | (int)(0xC4 - 0x60 * t) << 8 | (int)(0xBC - 0x52 * t);
    }

    fade.Soften();
    const float radius = 0.7f;
    var state = new GlassState { Slices = 5, Open = 0, Radius = radius, Liquid = 1.2f, Time = 1.2, Ripple = 1 };
    using var glass = Glass(state, -1, fade, large);
    var side = (int)(radius * large / RingGeometry.WindowHalf);
    glass.Crop((uint)side, (uint)side, Gravity.Center);
    glass.ResetPage();
    using var mask = new MagickImage(MagickColors.Transparent, (uint)side, (uint)side);
    new Drawables().FillColor(MagickColors.White).Circle(side / 2.0, side / 2.0, side / 2.0, 1).Draw(mask);
    glass.Composite(mask, CompositeOperator.DstIn);
    glass.Resize(512, 512);
    return (MagickImage)glass.Clone();
}

static MagickImage Glass(GlassState state, int hovered, Backdrop backdrop, int size)
{
    var renderer = new GlassRenderer();
    renderer.Resize(size);
    var lift = new float[OrbAnimator.MaxSlices];
    if (hovered >= 0) lift[hovered] = 1;
    var pixels = new uint[size * size];
    renderer.Render(pixels, state, lift, backdrop);
    for (var i = 0; i < pixels.Length; i++)
    {
        // Image files want plain alpha, so undo the premultiplying.
        var p = pixels[i];
        var a = p >> 24;
        if (a is 0 or 255) continue;
        pixels[i] = a << 24 | Math.Min(255, (p >> 16 & 255) * 255 / a) << 16 | Math.Min(255, (p >> 8 & 255) * 255 / a) << 8 | Math.Min(255, (p & 255) * 255 / a);
    }

    return new MagickImage(MemoryMarshal.AsBytes<uint>(pixels), new PixelReadSettings((uint)size, (uint)size, StorageType.Char, PixelMapping.BGRA));
}

static MagickImage Wallpaper()
{
    var image = new MagickImage(new MagickColor("#237577"), size, size);
    new Drawables()
        .FillColor(new MagickColor("#d9583c")).Circle(640, 230, 640, 40)
        .StrokeWidth(6).StrokeColor(new MagickColor("#7cc4b6")).FillColor(new MagickColor("#2b8580"))
        .Path(Wave(420)).StrokeColor(new MagickColor("#4fa39b")).FillColor(new MagickColor("#17595d"))
        .Path(Wave(640)).Draw(image);
    return image;

    static IPath[] Wave(double y) =>
    [
        new PathMoveToAbs(-20, y),
        new PathCurveToAbs(200, y - 160, 420, y + 120, 620, y - 20),
        new PathCurveToAbs(760, y - 110, 840, y - 140, 940, y - 120),
        new PathLineToAbs(940, 960),
        new PathLineToAbs(-20, 960),
        new PathClose(),
    ];
}
