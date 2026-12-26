using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Switch.Core.Conversion;

/// <summary>
/// Converts with Microsoft Office when it's installed, which keeps the layout exact. Office is started
/// out of sight, with macros turned off, and is stopped if it gets stuck.
/// </summary>
internal static class OfficeApp
{
    private const int MacrosOff = 3;
    private const int WordPdf = 17, WordDocx = 16, WordTextFile = 7, WordUtf8 = 65001;
    private const int PowerPointPdf = 32;
    private const int CallRejected = unchecked((int)0x80010001), RetryLater = unchecked((int)0x8001010A);

    /// <summary>Protected files fail on this instead of showing a password box nobody can see.</summary>
    private const string NoPassword = "switch";

    internal static TimeSpan Limit { get; set; } = TimeSpan.FromMinutes(2);

    public static void Word(string source, string target, OutputFormat format, CancellationToken cancel) =>
        Run("Word", "Word.Application", "WINWORD", target, cancel, app => app.Documents.Count, app =>
        {
            app.Visible = false;
            app.DisplayAlerts = 0;
            app.AutomationSecurity = MacrosOff;
            var document = app.Documents.Open(FileName: source, ConfirmConversions: false, ReadOnly: true,
                AddToRecentFiles: false, PasswordDocument: NoPassword, Visible: false);
            try
            {
                if (format == OutputFormat.Pdf) document.ExportAsFixedFormat(target, WordPdf);
                else if (format == OutputFormat.Docx) document.SaveAs2(FileName: target, FileFormat: WordDocx, AddToRecentFiles: false);
                else document.SaveAs2(FileName: target, FileFormat: WordTextFile, AddToRecentFiles: false, Encoding: WordUtf8);
            }
            finally
            {
                document.Close(0);
            }
        });

    public static void ExcelToPdf(string source, string target, CancellationToken cancel) =>
        Run("Excel", "Excel.Application", "EXCEL", target, cancel, app => app.Workbooks.Count, app =>
        {
            app.Visible = false;
            app.DisplayAlerts = false;
            app.AutomationSecurity = MacrosOff;
            var book = app.Workbooks.Open(Filename: source, UpdateLinks: 0, ReadOnly: true, Password: NoPassword, AddToMru: false);
            try
            {
                if (app.WorksheetFunction.CountA(book.ActiveSheet.Cells) == 0 && book.Sheets.Count == 1)
                    throw new ConversionException("The spreadsheet is empty");
                book.ExportAsFixedFormat(0, target);
            }
            finally
            {
                book.Close(false);
            }
        });

    public static void PowerPointToPdf(string source, string target, CancellationToken cancel) =>
        Run("PowerPoint", "PowerPoint.Application", "POWERPNT", target, cancel, app => app.Presentations.Count, app =>
        {
            app.AutomationSecurity = MacrosOff;
            var slides = app.Presentations.Open(source, -1, 0, 0); // read-only, keeps its title, no window
            try
            {
                if (slides.Slides.Count == 0) throw new ConversionException("The presentation is empty");
                slides.SaveAs(target, PowerPointPdf);
            }
            finally
            {
                slides.Close();
            }
        });

    private static void Run(
        string name, string program, string process, string target, CancellationToken cancel, Func<dynamic, int> openFiles, Action<dynamic> work)
    {
        var before = Running(process);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Use(program, process, before, openFiles, work);
            }
            catch (Exception e)
            {
                failure = e;
            }

            // Office only closes once everything it handed out has been let go.
            GC.Collect();
            GC.WaitForPendingFinalizers();
        })
        { IsBackground = true, Name = $"Switch {name}" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        var deadline = Stopwatch.StartNew();
        while (!thread.Join(100))
        {
            if (!cancel.IsCancellationRequested && deadline.Elapsed < Limit) continue;
            StopOurs(process, before);
            cancel.ThrowIfCancellationRequested();
            throw new ConversionException($"{name} took too long");
        }

        for (var i = 0; i < 50 && Ours(process, before).Count > 0; i++) Thread.Sleep(100);
        StopOurs(process, before);
        if (failure is ConversionException) throw failure;
        if (failure is not null) throw Explain(failure, name);
        if (!File.Exists(target)) throw new ConversionException($"{name} couldn't convert this file"); // rare, but it can fail without saying so
    }

    private static ConversionException Explain(Exception e, string name) => e switch
    {
        COMException { HResult: CallRejected or RetryLater } => new($"{name} is busy. Try again in a moment", e),
        COMException when (e.HResult & 0xFFFF) == 5408 => new("The document has a password", e),
        COMException when e.HResult == unchecked((int)0x80040154) => new($"{name} isn't installed properly", e),
        _ => new($"{name} couldn't convert this file", e),
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Use(string program, string process, HashSet<int> before, Func<dynamic, int> openFiles, Action<dynamic> work)
    {
        dynamic app = Activator.CreateInstance(Type.GetTypeFromProgID(program, throwOnError: true)!)!;
        try
        {
            work(app);
        }
        finally
        {
            Close(app, process, before, openFiles);
        }
    }

    /// <summary>Closes Office, unless the user already had it open or has opened a file in it since.</summary>
    private static void Close(dynamic app, string process, HashSet<int> before, Func<dynamic, int> openFiles)
    {
        try
        {
            if (Ours(process, before).Count == 0) return;
            if (openFiles(app) == 0) app.Quit();
            else app.Visible = true;
        }
        catch (Exception e) when (e is COMException or InvalidComObjectException)
        {
            // It has already gone.
        }
        finally
        {
            _ = Marshal.FinalReleaseComObject(app);
        }
    }

    /// <summary>
    /// Stops the copy of Office that Switch started. If another one was opened at the same moment there is no
    /// telling them apart, so both are left alone rather than risk closing someone's work.
    /// </summary>
    private static void StopOurs(string process, HashSet<int> before)
    {
        if (Ours(process, before) is not [var id]) return;
        try
        {
            using var stuck = Process.GetProcessById(id);
            if (stuck.MainWindowHandle == 0) stuck.Kill();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It ended by itself.
        }
    }

    private static List<int> Ours(string process, HashSet<int> before) => [.. Running(process).Where(id => !before.Contains(id))];

    private static HashSet<int> Running(string process)
    {
        var found = Process.GetProcessesByName(process);
        try
        {
            return [.. found.Select(p => p.Id)];
        }
        finally
        {
            foreach (var p in found) p.Dispose();
        }
    }
}
