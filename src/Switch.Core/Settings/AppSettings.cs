using System.Text.Json;

namespace Switch.Core.Settings;

public sealed record AppSettings
{
    /// <summary>Centre of the orb in physical screen pixels. Null until it has been placed.</summary>
    public int? X { get; init; }

    public int? Y { get; init; }

    /// <summary>
    /// When true the orb shows up in screenshots and screen shares, at the cost of live refraction.
    /// </summary>
    public bool ShowInScreenshots { get; init; }

    /// <summary>Label of the chosen <see cref="Settings.Shortcut"/>. Null means the default.</summary>
    public string? Shortcut { get; init; }

    public bool WelcomeShown { get; init; }
}

/// <summary>Loads and saves settings as JSON. A missing or broken file means defaults, never a crash.</summary>
public sealed class SettingsStore(string path)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Switch", "settings.json");

    public AppSettings Load()
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? new AppSettings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppSettings();
        }
    }

    /// <summary>Returns false if the file could not be written.</summary>
    public bool Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
