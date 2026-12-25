namespace Switch.Core.Conversion;

/// <summary>Converts every dropped file in turn. One bad file never stops the rest.</summary>
public sealed class BatchConverter(Func<string, OutputFormat, CancellationToken, ConversionResult> convert)
{
    public BatchConverter() : this(new ImageConverter().Convert)
    {
    }

    /// <param name="progress">Reports how many files are finished.</param>
    public Task<BatchSummary> RunAsync(
        IReadOnlyList<string> paths, OutputFormat format, IProgress<int>? progress = null, CancellationToken cancel = default) =>
        Task.Run(() =>
        {
            var results = new List<ConversionResult>(paths.Count);
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    results.Add(convert(path, format, cancel));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    results.Add(ConversionResult.Failed(path, ImageConverter.Describe(e)));
                }

                progress?.Report(results.Count);
            }

            return new BatchSummary(results, format);
        }, cancel);
}

public sealed record BatchSummary(IReadOnlyList<ConversionResult> Results, OutputFormat Format)
{
    public IEnumerable<string> Outputs => Results.SelectMany(r => r.Outputs);

    private int Count(ConversionStatus status) => Results.Count(r => r.Status == status);

    public bool HasFailures => Results.Any(r => r.Status is ConversionStatus.Failed);

    /// <summary>One short line describing what happened, for the label under the orb.</summary>
    public string Message
    {
        get
        {
            var converted = Count(ConversionStatus.Converted);
            var failed = Count(ConversionStatus.Failed);
            var skipped = Results.Count - converted - failed;

            if (Results.Count == 1)
            {
                return Results[0].Status switch
                {
                    ConversionStatus.Converted when Results[0].Outputs.Count > 1 => $"{Results[0].Outputs.Count} pages saved",
                    ConversionStatus.Converted => $"Saved {Path.GetFileName(Results[0].Outputs[0])}",
                    ConversionStatus.AlreadyInFormat => $"Already {Format.Label}",
                    ConversionStatus.Failed => Results[0].Error!,
                    _ => "Can't convert this file",
                };
            }

            var parts = new List<string>(3);
            if (converted > 0 || (failed == 0 && skipped == 0)) parts.Add($"{converted} converted");
            if (skipped > 0) parts.Add($"{skipped} skipped");
            if (failed > 0) parts.Add($"{failed} failed");
            return string.Join(", ", parts);
        }
    }
}
