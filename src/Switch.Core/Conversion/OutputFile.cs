namespace Switch.Core.Conversion;

/// <summary>Saves converted files without ever replacing something that already exists.</summary>
public static class OutputFile
{
    private const int MaxNameLength = 255;
    private const int AlreadyExists = unchecked((int)0x800700B7);
    private const int FileExists = unchecked((int)0x80070050);

    /// <summary>
    /// Writes to a hidden temporary file, then renames it to the first free name: "photo.jpg",
    /// "photo (2).jpg" and so on. A crash, cancel or full disk never leaves a half-written result.
    /// </summary>
    public static string Save(string folder, string baseName, string extension, Action<Stream> write, CancellationToken cancel = default)
    {
        var temp = Path.Combine(folder, $".switch-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                File.SetAttributes(temp, FileAttributes.Hidden | FileAttributes.Temporary);
                write(stream);
            }

            cancel.ThrowIfCancellationRequested();
            File.SetAttributes(temp, FileAttributes.Normal);
            for (var n = 1; ; n++)
            {
                var target = Path.Combine(folder, Name(baseName, n, extension));
                if (Path.Exists(target)) continue;
                try
                {
                    File.Move(temp, target, overwrite: false);
                    return target;
                }
                catch (IOException e) when (e.HResult is AlreadyExists or FileExists)
                {
                    // Another program took the name between the check and the move.
                }
            }
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    internal static string Name(string baseName, int n, string extension)
    {
        var suffix = (n == 1 ? "" : $" ({n})") + extension;
        var room = MaxNameLength - suffix.Length;
        if (baseName.Length > room)
        {
            if (char.IsHighSurrogate(baseName[room - 1])) room--;
            baseName = baseName[..room];
        }

        return baseName + suffix;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Nothing more can be done; the file is hidden and marked temporary.
        }
    }
}
