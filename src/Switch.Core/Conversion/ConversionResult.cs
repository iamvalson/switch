namespace Switch.Core.Conversion;

public enum ConversionStatus
{
    Converted,
    AlreadyInFormat,
    Unsupported,
    Failed,
}

/// <param name="Error">A short message fit to show to the user. Null unless the file failed.</param>
public sealed record ConversionResult(
    string Source,
    ConversionStatus Status,
    IReadOnlyList<string> Outputs,
    string? Error = null)
{
    public static ConversionResult Failed(string source, string error) =>
        new(source, ConversionStatus.Failed, [], error);
}

/// <summary>A conversion problem whose message is written for the user.</summary>
public sealed class ConversionException(string message, Exception? inner = null) : Exception(message, inner);
