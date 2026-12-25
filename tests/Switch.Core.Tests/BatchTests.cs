using Switch.Core.Conversion;

namespace Switch.Core.Tests;

public class BatchTests
{
    [Fact]
    public async Task One_bad_file_does_not_stop_the_rest()
    {
        var batch = new BatchConverter((path, _, _) => path switch
        {
            "bad" => ConversionResult.Failed(path, "The image is damaged"),
            "crash" => throw new InvalidOperationException(),
            "text" => new(path, ConversionStatus.Unsupported, []),
            _ => new(path, ConversionStatus.Converted, [path + ".jpg"]),
        });

        var summary = await batch.RunAsync(["a", "bad", "text", "crash", "A", "b"], OutputFormat.Jpg);

        Assert.Equal("2 converted, 1 skipped, 2 failed", summary.Message);
        Assert.Equal(["a.jpg", "b.jpg"], summary.Outputs);
        Assert.True(summary.HasFailures);
    }

    [Fact]
    public async Task Cancelling_stops_before_the_next_file()
    {
        using var cancel = new CancellationTokenSource();
        var seen = new List<string>();
        var batch = new BatchConverter((path, _, _) =>
        {
            seen.Add(path);
            cancel.Cancel();
            return new(path, ConversionStatus.Converted, []);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch.RunAsync(["a", "b"], OutputFormat.Jpg, null, cancel.Token));
        Assert.Equal(["a"], seen);
    }

    [Fact]
    public void Single_file_messages_say_what_happened()
    {
        Assert.Equal("Saved b.jpg", Message(new("a", ConversionStatus.Converted, [@"C:\x\b.jpg"])));
        Assert.Equal("3 pages saved", Message(new("a", ConversionStatus.Converted, ["1", "2", "3"])));
        Assert.Equal("Already JPG", Message(new("a", ConversionStatus.AlreadyInFormat, [])));
        Assert.Equal("The file is empty", Message(ConversionResult.Failed("a", "The file is empty")));
    }

    private static string Message(ConversionResult result) => new BatchSummary([result], OutputFormat.Jpg).Message;
}
