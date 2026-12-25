using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using Switch.Core.Settings;
using Forms = System.Windows.Forms;

namespace Switch.App.Platform;

/// <summary>The icon next to the clock, and the menu shared with a right-click on the orb.</summary>
internal sealed class TrayIcon : IDisposable
{
    private const string Website = "https://github.com/iamvalson/switch";

    private readonly OrbWindow _orb;
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly Forms.ToolStripMenuItem _toggle;
    private readonly Forms.ToolStripMenuItem _shortcuts = new("Shortcut");
    private readonly Forms.ToolStripMenuItem _startup;
    private readonly Forms.ToolStripMenuItem _screenshots;

    public TrayIcon(OrbWindow orb, Action quit)
    {
        _orb = orb;
        _toggle = Item("Hide orb", orb.Toggle);
        foreach (var shortcut in Shortcut.All)
        {
            var choice = Item(shortcut.Label, () => orb.ChangeShortcut(shortcut));
            choice.Tag = shortcut;
            _shortcuts.DropDownItems.Add(choice);
        }

        _startup = Item("Start with Windows", () => StartupEntry.Enabled = !StartupEntry.Enabled);
        _screenshots = Item("Show in screenshots", () => orb.ShowInScreenshots = !orb.ShowInScreenshots);
        _screenshots.ToolTipText = "Lets the orb appear in screenshots and screen sharing, but turns off the live glass effect.";
        var version = Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);
        _menu.Items.AddRange(
        [
            _toggle,
            Item("Find orb", orb.Appear),
            new Forms.ToolStripSeparator(),
            _shortcuts,
            _startup,
            _screenshots,
            new Forms.ToolStripSeparator(),
            Item($"About Switch {version}", OpenWebsite),
            Item("Quit", quit),
        ]);
        _menu.Opening += (_, _) => Refresh();

        using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Switch;component/switch.ico")).Stream;
        _icon = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize),
            Text = "Switch",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) orb.Toggle();
        };
    }

    public void OpenMenu()
    {
        // Without focus the menu would stay open when the user clicks elsewhere.
        Native.SetForegroundWindow(new WindowInteropHelper(_orb).Handle);
        _menu.Show(Forms.Cursor.Position);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
    }

    private static Forms.ToolStripMenuItem Item(string text, Action action)
    {
        var item = new Forms.ToolStripMenuItem(text);
        item.Click += (_, _) => action();
        return item;
    }

    private static void OpenWebsite()
    {
        using var _ = Process.Start(new ProcessStartInfo(Website) { UseShellExecute = true });
    }

    private void Refresh()
    {
        _toggle.Text = _orb.IsVisible ? "Hide orb" : "Show orb";
        _toggle.ShortcutKeyDisplayString = _orb.ShortcutWorks && !_orb.Shortcut.IsNone ? _orb.Shortcut.Label : "";
        _shortcuts.Text = _orb.ShortcutWorks ? "Shortcut" : $"Shortcut ({_orb.Shortcut.Label} is in use)";
        foreach (Forms.ToolStripMenuItem choice in _shortcuts.DropDownItems) choice.Checked = choice.Tag as Shortcut == _orb.Shortcut;
        _startup.Checked = StartupEntry.Enabled;
        _screenshots.Checked = _orb.ShowInScreenshots;
    }
}
