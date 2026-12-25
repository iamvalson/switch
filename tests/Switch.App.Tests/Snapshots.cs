using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using Switch.App.Platform;
using Switch.Core.Conversion;
using Switch.Core.Orb;
using Switch.Core.Settings;

namespace Switch.App.Tests;

/// <summary>
/// Saves pictures of the real window over the real desktop for a person to look at. Screenshots can't show
/// the live glass, because Windows leaves the orb out of them. Skipped unless SWITCH_SNAPSHOTS names a folder.
/// </summary>
public sealed class Snapshots
{
    [Fact]
    public void Save()
    {
        var folder = Environment.GetEnvironmentVariable("SWITCH_SNAPSHOTS");
        Assert.SkipWhen(string.IsNullOrEmpty(folder), "Set SWITCH_SNAPSHOTS to a folder to save pictures");
        Directory.CreateDirectory(folder!);
        UiThread.Run(async () =>
        {
            var store = new SettingsStore(Path.Combine(folder!, "settings.json"));
            store.Save(new AppSettings { WelcomeShown = true });
            var orb = new OrbWindow(store, new BatchConverter());
            orb.Appear();
            await Task.Delay(400);
            Picture(orb, Path.Combine(folder!, "1-appearing.png"));
            await Task.Delay(1800);
            Picture(orb, Path.Combine(folder!, "2-resting.png"));

            using (var drag = new ShellDrag(orb, ShellDrag.Files("photo.png")))
            {
                var centre = orb.PointToScreen(new Point(145, 145));
                drag.Enter(centre);
                await Task.Delay(150);
                Picture(orb, Path.Combine(folder!, "3-opening.png"));
                var (x, y) = RingGeometry.SliceCentre(1, 5);
                var unit = 145 / RingGeometry.WindowHalf;
                drag.Over(orb.PointToScreen(new Point(145 + x * unit, 145 - y * unit)));
                await Task.Delay(900);
                Picture(orb, Path.Combine(folder!, "4-choosing.png"));
                drag.Leave();
            }

            await Task.Delay(900);
            using (var drag = new ShellDrag(orb, ShellDrag.Files("report.pdf")))
            {
                var (x, y) = RingGeometry.SliceCentre(1, 3);
                var unit = 145 / RingGeometry.WindowHalf;
                drag.Enter(orb.PointToScreen(new Point(145, 145)));
                drag.Over(orb.PointToScreen(new Point(145 + x * unit, 145 - y * unit)));
                await Task.Delay(900);
                Picture(orb, Path.Combine(folder!, "7-document.png"));
                drag.Leave();
            }

            await Task.Delay(900);
            using (var drag = new ShellDrag(orb, ShellDrag.Files("song.mp3")))
            {
                drag.Enter(orb.PointToScreen(new Point(145, 145)));
                await Task.Delay(700);
                Picture(orb, Path.Combine(folder!, "5-refused.png"));
                drag.Leave();
            }

            orb.ShowInScreenshots = true;
            await Task.Delay(300);
            Picture(orb, Path.Combine(folder!, "6-plain-glass.png"));
            orb.Quit();
        });
    }

    private static void Picture(OrbWindow orb, string path)
    {
        Native.GetWindowRect(new WindowInteropHelper(orb).Handle, out var window);
        int width = window.Right - window.Left, height = window.Bottom - window.Top;
        var dpi = VisualTreeHelper.GetDpi(orb).PixelsPerInchX;
        var visual = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
        visual.Render(orb.Root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(visual));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        stream.Position = 0;

        using var behind = new BackdropCapture();
        behind.Aim(window.Left, window.Top, Math.Max(width, height));
        behind.Start();
        for (var i = 0; i < 100 && behind.Version == 0; i++) Thread.Sleep(10);
        behind.Stop();
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes<int>(behind.Latest.Pixels);
        using var desktop = new MagickImage(bytes, new PixelReadSettings((uint)behind.Latest.Width, (uint)behind.Latest.Height, StorageType.Char, PixelMapping.BGRA));
        desktop.Alpha(AlphaAction.Off);
        using var glass = new MagickImage(stream);
        desktop.Composite(glass, window.Left - behind.Latest.Left, window.Top - behind.Latest.Top, CompositeOperator.Over);
        desktop.Write(path);
    }
}
