namespace Switch.Core.Settings;

/// <summary>A key combination that shows or hides the orb from anywhere in Windows.</summary>
/// <param name="Modifiers">Alt = 1, Ctrl = 2, Shift = 4, Windows = 8, added together.</param>
/// <param name="Key">Windows virtual key code, or 0 for no shortcut.</param>
public sealed record Shortcut(string Label, uint Modifiers, uint Key)
{
    /// <summary>
    /// The choices in the menu, default first. Ctrl+Alt+Space is left out on purpose: the Claude app uses it.
    /// </summary>
    public static readonly IReadOnlyList<Shortcut> All =
    [
        new("Win+Shift+O", 8 | 4, 'O'),
        new("Ctrl+Shift+Space", 2 | 4, 0x20),
        new("Ctrl+Alt+O", 2 | 1, 'O'),
        new("Ctrl+Shift+F9", 2 | 4, 0x78),
        new("None", 0, 0),
    ];

    public static Shortcut Default => All[0];

    public bool IsNone => Key == 0;

    /// <summary>The shortcut saved in settings, or the default if it's missing or no longer offered.</summary>
    public static Shortcut Find(string? label) => All.FirstOrDefault(s => s.Label == label) ?? Default;
}
