using System.Diagnostics;

namespace Switch.Core.Conversion;

/// <summary>Lays a web page out as a PDF with the copy of Microsoft Edge that comes with Windows, out of sight.</summary>
internal static class EdgePrinter
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    public static void Print(string edge, string html, string target, WorkFolder work, CancellationToken cancel)
    {
        var start = new ProcessStartInfo(edge) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[]
        {
            "--headless", "--disable-gpu", "--no-first-run", "--disable-extensions", "--disable-sync",
            "--disable-background-networking", "--disable-component-update",
            // Its own profile, so the user's tabs, sign-ins and history are never involved.
            $"--user-data-dir={work.File("edge")}",
            "--no-pdf-header-footer", $"--print-to-pdf={target}", new Uri(html).AbsoluteUri,
        }) start.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(start)!;
            var clock = Stopwatch.StartNew();
            while (!process.WaitForExit(100))
            {
                if (!cancel.IsCancellationRequested && clock.Elapsed < Limit) continue;
                process.Kill(entireProcessTree: true);
                cancel.ThrowIfCancellationRequested();
                throw new ConversionException("Laying out the pages took too long");
            }
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new ConversionException("Microsoft Edge couldn't be started", e);
        }

        if (!File.Exists(target) || new FileInfo(target).Length == 0) throw new ConversionException("The pages couldn't be laid out");
    }
}
