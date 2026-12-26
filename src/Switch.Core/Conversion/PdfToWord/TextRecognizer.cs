using System.Runtime.InteropServices;

namespace Switch.Core.Conversion.PdfToWord;

/// <summary>
/// Recognises text in pictures with the engine built into Windows. It works offline, in the languages
/// Windows has installed. Called directly, because the official wrapper would add 25 MB to the app.
/// </summary>
internal static unsafe partial class TextRecognizer
{
    public const string Missing = "Windows can't read text in pictures on this PC";

    private const int Gray8 = 62;
    private const int ChangedMode = unchecked((int)0x80010106);

    private static readonly Guid AsyncInfoId = new("00000036-0000-0000-C000-000000000046");
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);
    private static readonly Lazy<bool> Ready = new(() =>
    {
        try
        {
            using var apartment = new Apartment();
            using var engine = CreateEngine();
            return engine.Pointer != 0;
        }
        catch (Exception e) when (e is COMException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    });

    /// <summary>Whether Windows can recognise text in one of this user's languages.</summary>
    public static bool Available => Ready.Value;

    public readonly record struct RecognizedWord(string Text, Box Box);

    /// <param name="Angle">How far the text leans, clockwise in degrees.</param>
    public sealed record Result(List<List<RecognizedWord>> Lines, double Angle);

    /// <summary>Reads a grey picture with one byte per pixel. Positions are in pixels.</summary>
    public static Result Read(ReadOnlySpan<byte> pixels, int width, int height, CancellationToken cancel)
    {
        using var apartment = new Apartment();
        using var engine = CreateEngine();
        if (engine.Pointer == 0) throw new ConversionException(Missing);

        using var buffers = Factory("Windows.Security.Cryptography.CryptographicBuffer", new("320b7e22-3cb0-4cdf-8663-1d28910065eb"));
        using var bitmaps = Factory("Windows.Graphics.Imaging.SoftwareBitmap", new("df0385db-672f-4a9d-806e-c2442f343e86"));
        nint p;
        fixed (byte* data = pixels)
            Check(((delegate* unmanaged<nint, uint, byte*, nint*, int>)buffers[9])(buffers.Pointer, (uint)pixels.Length, data, &p));
        using var buffer = new Handle(p);
        Check(((delegate* unmanaged<nint, nint, int, int, int, nint*, int>)bitmaps[9])(bitmaps.Pointer, buffer.Pointer, Gray8, width, height, &p));
        using var bitmap = new Handle(p);
        Check(((delegate* unmanaged<nint, nint, nint*, int>)engine[6])(engine.Pointer, bitmap.Pointer, &p));
        using var operation = new Handle(p);
        Wait(operation, cancel);
        Check(((delegate* unmanaged<nint, nint*, int>)operation[8])(operation.Pointer, &p));
        using var result = new Handle(p);

        var lines = new List<List<RecognizedWord>>();
        Each(result, 6, line =>
        {
            var words = new List<RecognizedWord>();
            Each(line, 6, word =>
            {
                float* r = stackalloc float[4];
                Check(((delegate* unmanaged<nint, float*, int>)word[6])(word.Pointer, r));
                nint text;
                Check(((delegate* unmanaged<nint, nint*, int>)word[7])(word.Pointer, &text));
                words.Add(new(TakeString(text), new(r[0], r[1], r[0] + r[2], r[1] + r[3])));
            });
            lines.Add(words);
        });

        // The angle is an optional number: missing when nothing was found.
        double angle = 0;
        Check(((delegate* unmanaged<nint, nint*, int>)result[7])(result.Pointer, &p));
        if (p != 0)
        {
            using var boxed = new Handle(p);
            Check(((delegate* unmanaged<nint, double*, int>)boxed[6])(boxed.Pointer, &angle));
        }

        return new(lines, angle);
    }

    private static Handle CreateEngine()
    {
        var statics = Factory("Windows.Media.Ocr.OcrEngine", new("5bffa85a-3384-3540-9940-699120d428a8"));
        using (statics)
        {
            nint engine;
            if (((delegate* unmanaged<nint, nint*, int>)statics[10])(statics.Pointer, &engine) >= 0 && engine != 0) return new(engine);

            // None of the user's own languages, so take any that's there.
            nint languages, language;
            Check(((delegate* unmanaged<nint, nint*, int>)statics[7])(statics.Pointer, &languages));
            using var list = new Handle(languages);
            uint count;
            Check(((delegate* unmanaged<nint, uint*, int>)list[7])(list.Pointer, &count));
            if (count == 0) return new(0);
            Check(((delegate* unmanaged<nint, uint, nint*, int>)list[6])(list.Pointer, 0, &language));
            using var first = new Handle(language);
            Check(((delegate* unmanaged<nint, nint, nint*, int>)statics[9])(statics.Pointer, first.Pointer, &engine));
            return new(engine);
        }
    }

    private static void Wait(Handle operation, CancellationToken cancel)
    {
        nint p;
        fixed (Guid* id = &AsyncInfoId) Check(((delegate* unmanaged<nint, Guid*, nint*, int>)operation[0])(operation.Pointer, id, &p));
        using var info = new Handle(p);
        var started = Environment.TickCount64;
        while (true)
        {
            int status;
            Check(((delegate* unmanaged<nint, int*, int>)info[7])(info.Pointer, &status));
            if (status == 1) return;
            if (status != 0) throw new ConversionException("Windows couldn't read the text on a page");
            if (cancel.IsCancellationRequested || Environment.TickCount64 - started > Limit.TotalMilliseconds)
            {
                ((delegate* unmanaged<nint, int>)info[9])(info.Pointer); // cancel
                cancel.ThrowIfCancellationRequested();
                throw new ConversionException("Reading the text on a page took too long");
            }

            Thread.Sleep(5);
        }
    }

    private delegate void Visit(Handle item);

    /// <summary>Goes through the list that the given getter returns.</summary>
    private static void Each(Handle owner, int getter, Visit visit)
    {
        nint p;
        Check(((delegate* unmanaged<nint, nint*, int>)owner[getter])(owner.Pointer, &p));
        using var list = new Handle(p);
        uint count;
        Check(((delegate* unmanaged<nint, uint*, int>)list[7])(list.Pointer, &count));
        for (uint i = 0; i < count; i++)
        {
            Check(((delegate* unmanaged<nint, uint, nint*, int>)list[6])(list.Pointer, i, &p));
            using var item = new Handle(p);
            visit(item);
        }
    }

    private static Handle Factory(string name, Guid id)
    {
        nint text, factory;
        fixed (char* p = name) Check(CreateString(p, (uint)name.Length, &text));
        try
        {
            Check(GetFactory(text, &id, &factory));
            return new(factory);
        }
        finally
        {
            DeleteString(text);
        }
    }

    private static string TakeString(nint text)
    {
        uint length;
        var start = GetStringBuffer(text, &length);
        var result = new string(start, 0, (int)length);
        DeleteString(text);
        return result;
    }

    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);

    /// <summary>A COM pointer that's released at the end of its scope. The index is a position in its method table.</summary>
    private sealed class Handle(nint pointer) : IDisposable
    {
        public nint Pointer { get; private set; } = pointer;

        public void* this[int method] => (*(void***)Pointer)[method];

        public void Dispose()
        {
            if (Pointer != 0) Marshal.Release(Pointer);
            Pointer = 0;
        }
    }

    private readonly struct Apartment : IDisposable
    {
        private readonly bool _entered;

        public Apartment()
        {
            var result = RoInitialize(1);
            if (result != ChangedMode) Check(result);
            _entered = result != ChangedMode;
        }

        public void Dispose()
        {
            if (_entered) RoUninitialize();
        }
    }

    [LibraryImport("combase")]
    private static partial int RoInitialize(int type);

    [LibraryImport("combase")]
    private static partial void RoUninitialize();

    [LibraryImport("combase", EntryPoint = "RoGetActivationFactory")]
    private static partial int GetFactory(nint name, Guid* id, nint* factory);

    [LibraryImport("combase", EntryPoint = "WindowsCreateString")]
    private static partial int CreateString(char* text, uint length, nint* result);

    [LibraryImport("combase", EntryPoint = "WindowsDeleteString")]
    private static partial int DeleteString(nint text);

    [LibraryImport("combase", EntryPoint = "WindowsGetStringRawBuffer")]
    private static partial char* GetStringBuffer(nint text, uint* length);
}
