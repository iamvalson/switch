namespace Switch.Core.Conversion;

/// <summary>Converts any file Switch supports, saving the result next to the original.</summary>
public sealed class FileConverter
{
    private readonly ImageConverter _images = new();
    private readonly DocumentConverter _documents = new();

    public ConversionResult Convert(string path, OutputFormat format, CancellationToken cancel = default) =>
        DocumentKinds.FromPath(path) is null ? _images.Convert(path, format, cancel) : _documents.Convert(path, format, cancel);
}
