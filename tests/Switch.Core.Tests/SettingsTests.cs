using Switch.Core.Settings;

namespace Switch.Core.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void Settings_survive_a_restart()
    {
        var path = _folder.File(@"new\settings.json");
        var settings = new AppSettings { X = -400, Y = 30, ShowInScreenshots = true, Shortcut = "None", WelcomeShown = true };
        Assert.True(new SettingsStore(path).Save(settings));
        Assert.Equal(settings, new SettingsStore(path).Load());
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{ \"X\": ")]
    [InlineData("{ \"X\": \"left\" }")]
    [InlineData("[]")]
    public void Broken_settings_mean_defaults(string json)
    {
        File.WriteAllText(_folder.File("settings.json"), json);
        Assert.Equal(new AppSettings(), new SettingsStore(_folder.File("settings.json")).Load());
    }

    [Fact]
    public void Missing_or_unknown_shortcuts_use_the_default()
    {
        Assert.Equal("Win+Shift+O", Shortcut.Find(null).Label);
        Assert.Equal(Shortcut.Default, Shortcut.Find("Ctrl+Alt+Space"));
        Assert.All(Shortcut.All, s => Assert.Equal(s, Shortcut.Find(s.Label)));
        // Claude's quick entry is Ctrl+Alt+Space.
        Assert.DoesNotContain(Shortcut.All, s => s is { Modifiers: 3, Key: 0x20 });
    }

    [Fact]
    public void Unwritable_settings_do_not_crash()
    {
        Directory.CreateDirectory(_folder.File("settings.json"));
        var store = new SettingsStore(_folder.File("settings.json"));
        Assert.Equal(new AppSettings(), store.Load());
        Assert.False(store.Save(new AppSettings()));
    }
}
