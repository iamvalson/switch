using System.IO;
using System.Windows;
using System.Windows.Interop;
using ImageMagick;
using Switch.App.Platform;
using Switch.Core.Conversion;
using Switch.Core.Orb;
using Switch.Core.Settings;

namespace Switch.App.Tests;

public sealed class OrbWindowTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("switch-ui-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Dropping_an_image_on_a_slice_converts_it() => WithOrb(async orb =>
    {
        var source = Picture("photo.png");
        using var drag = new ShellDrag(orb, ShellDrag.Files(source));

        Assert.Equal(DragDropEffects.None, drag.Enter(At(orb, 0, 0)));
        Assert.Equal(OrbStage.Choosing, orb.Session.Stage);
        Assert.Equal(["JPG", "WEBP", "ICO", "BMP", "PDF"], orb.Session.Formats.Select(f => f.Label));
        await Task.Delay(400); // let the ring open

        // The source deletes the original after a move, so only a copy may ever be accepted.
        Assert.Equal(DragDropEffects.Copy, drag.Over(Slice(orb, 1)));
        Assert.Equal(OutputFormat.Webp, orb.Session.HoveredFormat);

        drag.Drop(Slice(orb, 1));
        Assert.Equal(OrbStage.Converting, orb.Session.Stage);
        await orb.Work;

        Assert.Equal(OrbStage.Resting, orb.Session.Stage);
        Assert.Equal("Saved photo.webp", orb.PillMessage);
        Assert.True(File.Exists(source));
        Assert.Equal(ImageKind.Webp, ImageKinds.FromHeader(File.ReadAllBytes(Path.Combine(_folder, "photo.webp"))));
    });

    [Fact]
    public void Dropping_a_pdf_offers_document_formats() => WithOrb(async orb =>
    {
        var source = Path.Combine(_folder, "report.pdf");
        new ImageConverter().Convert(Picture("report.png"), OutputFormat.Pdf);
        using (var drag = new ShellDrag(orb, ShellDrag.Files(source)))
        {
            drag.Enter(At(orb, 0, 0));
            Assert.Equal(["DOCX", "JPG", "PNG", "TXT"], orb.Session.Formats.Select(f => f.Label));
            drag.Leave();
        }

        await DropOn(orb, 0, source);
        Assert.Equal("Saved report.docx", orb.PillMessage);
    });

    [Fact]
    public void Several_files_are_converted_together() => WithOrb(async orb =>
    {
        File.WriteAllText(Path.Combine(_folder, "broken.png"), "not an image, just some text");
        await DropOn(orb, 0, Picture("a.png"), Picture("b.png"), Path.Combine(_folder, "broken.png"), Path.Combine(_folder, "song.mp3"));
        Assert.Equal("2 converted, 1 skipped, 1 failed", orb.PillMessage);
        Assert.Equal(["a.jpg", "b.jpg"], Directory.GetFiles(_folder, "*.jpg").Select(f => Path.GetFileName(f)).Order());
    });

    [Fact]
    public void The_orb_can_be_used_again_and_again() => WithOrb(async orb =>
    {
        var source = Picture("photo.png");
        for (var i = 0; i < 3; i++) await DropOn(orb, 0, source);
        Assert.Equal(3, Directory.GetFiles(_folder, "photo*.jpg").Length);
    });

    [Fact]
    public void Things_it_cannot_convert_are_refused() => WithOrb(orb =>
    {
        Refused(orb, ShellDrag.Files(Path.Combine(_folder, "song.mp3")), "Can't convert MP3 files yet");
        Refused(orb, ShellDrag.Files(_folder), "Folders aren't supported yet");
        Refused(orb, new DataObject(DataFormats.UnicodeText, "some text"), "Drag files from a folder");
        return Task.CompletedTask;
    });

    [Fact]
    public void Leaving_or_missing_the_ring_changes_nothing() => WithOrb(orb =>
    {
        var files = ShellDrag.Files(Picture("photo.png"));
        using (var drag = new ShellDrag(orb, files))
        {
            drag.Enter(At(orb, 0, 0));
            drag.Over(Slice(orb, 0));
            drag.Leave();
            Assert.Equal(OrbStage.Resting, orb.Session.Stage);

            drag.Enter(At(orb, 0, 0));
            drag.Drop(At(orb, 0, 0));
            Assert.Equal(OrbStage.Resting, orb.Session.Stage);
        }

        // A source that only allows moving must be turned down.
        using (var drag = new ShellDrag(orb, files, DragDropEffects.Move))
        {
            drag.Enter(At(orb, 0, 0));
            var slice = Slice(orb, 0);
            Assert.Equal(DragDropEffects.None, drag.Over(slice));
            drag.Drop(slice);
            Assert.Equal(OrbStage.Resting, orb.Session.Stage);
        }

        Assert.Single(Directory.GetFiles(_folder, "photo*"));
        return Task.CompletedTask;
    });

    [Fact]
    public void Hiding_mid_drag_and_showing_again_works() => WithOrb(async orb =>
    {
        using (var drag = new ShellDrag(orb, ShellDrag.Files(Picture("photo.png"))))
        {
            drag.Enter(At(orb, 0, 0));
            orb.Toggle();
        }

        Assert.False(orb.IsVisible);
        Assert.Equal(OrbStage.Resting, orb.Session.Stage);
        orb.Toggle();
        await DropOn(orb, 0, Path.Combine(_folder, "photo.png"));
        Assert.Equal("Saved photo.jpg", orb.PillMessage);
    });

    [Fact]
    public void Closing_the_window_only_hides_it() => WithOrb(orb =>
    {
        orb.Close();
        Assert.False(orb.IsVisible);
        orb.Appear();
        Assert.True(orb.IsVisible);
        return Task.CompletedTask;
    });

    [Fact]
    public void A_position_on_a_missing_monitor_is_brought_back() => WithOrb(orb =>
    {
        Native.GetWindowRect(new WindowInteropHelper(orb).Handle, out var window);
        var centre = new NativePoint { X = (window.Left + window.Right) / 2, Y = (window.Top + window.Bottom) / 2 };
        var area = Native.MonitorAt(centre).WorkArea;
        Assert.InRange(centre.X, area.Left, area.Right);
        Assert.InRange(centre.Y, area.Top, area.Bottom);
        return Task.CompletedTask;
    }, new AppSettings { X = 90000, Y = -90000, WelcomeShown = true });

    [Fact]
    public void A_shortcut_owned_by_another_app_is_refused_and_the_old_one_kept() => WithOrb(orb =>
    {
        var taken = Shortcut.Find("Ctrl+Shift+F9");
        Assert.True(orb.ChangeShortcut(Shortcut.Find("None")));
        // Registering without a window makes this thread the owner, just like another app would be.
        Assert.True(Native.RegisterHotKey(0, 77, taken.Modifiers, taken.Key));
        try
        {
            Assert.False(orb.ChangeShortcut(taken));
            Assert.Equal("None", orb.Shortcut.Label);
            Assert.True(orb.ShortcutWorks);
            Assert.Equal("Ctrl+Shift+F9 is used by another app", orb.PillMessage);
        }
        finally
        {
            Native.UnregisterHotKey(0, 77);
        }

        Assert.True(orb.ChangeShortcut(taken));
        Assert.Equal(taken, orb.Shortcut);
        return Task.CompletedTask;
    });

    [Fact]
    public void Glass_mode_can_be_switched_while_running() => WithOrb(async orb =>
    {
        orb.ShowInScreenshots = true;
        Assert.False(orb.LiveGlass);
        await Task.Delay(200);
        orb.ShowInScreenshots = false;
        await Task.Delay(200);
    });

    private static Point At(OrbWindow orb, double x, double y)
    {
        var unit = 290 / (2 * RingGeometry.WindowHalf);
        return orb.PointToScreen(new Point(145 + x * unit, 145 - y * unit));
    }

    private static Point Slice(OrbWindow orb, int index)
    {
        var (x, y) = RingGeometry.SliceCentre(index, orb.Session.Formats.Count);
        return At(orb, x, y);
    }

    private static async Task DropOn(OrbWindow orb, int slice, params string[] files)
    {
        using var drag = new ShellDrag(orb, ShellDrag.Files(files));
        drag.Enter(At(orb, 0, 0));
        var target = Slice(orb, slice);
        drag.Over(target);
        drag.Drop(target);
        await orb.Work;
    }

    private static void Refused(OrbWindow orb, DataObject data, string message)
    {
        using var drag = new ShellDrag(orb, data);
        Assert.Equal(DragDropEffects.None, drag.Enter(At(orb, 0, 0)));
        Assert.Equal(OrbStage.Resting, orb.Session.Stage);
        Assert.Equal(message, orb.PillMessage);
        drag.Leave();
    }

    private void WithOrb(Func<OrbWindow, Task> test, AppSettings? settings = null) => UiThread.Run(async () =>
    {
        var store = new SettingsStore(Path.Combine(_folder, "settings", "settings.json"));
        store.Save(settings ?? new AppSettings { WelcomeShown = true });
        var orb = new OrbWindow(store, new BatchConverter());
        try
        {
            orb.Appear();
            await Task.Delay(50);
            await test(orb);
        }
        finally
        {
            orb.Quit();
        }
    });

    private string Picture(string name)
    {
        var path = Path.Combine(_folder, name);
        using var image = new MagickImage(MagickColors.Red, 32, 32);
        image.Write(path);
        return path;
    }
}
