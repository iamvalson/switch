using System.Runtime.InteropServices;
using Switch.Core.Glass;

namespace Switch.App.Platform;

/// <summary>
/// Copies the small patch of screen behind the orb on a background thread. The pixels only feed the
/// glass effect: they stay in memory, are overwritten by the next copy, and are never saved or sent.
/// </summary>
internal sealed class BackdropCapture : IDisposable
{
    private const int Margin = 48;
    private static readonly TimeSpan FastDelay = TimeSpan.FromMilliseconds(30);
    private static readonly TimeSpan IdleDelay = TimeSpan.FromMilliseconds(250);

    private readonly AutoResetEvent _wake = new(false);
    private readonly Lock _aim = new();
    private Backdrop _back = new();
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _fast;
    private (int Left, int Top, int Size) _target;
    private long _version;

    /// <summary>Hold this while reading <see cref="Latest"/>.</summary>
    public object Gate { get; } = new();

    public Backdrop Latest { get; private set; } = new();

    public long Version => Interlocked.Read(ref _version);

    public bool Fast
    {
        get => _fast;
        set
        {
            _fast = value;
            if (value) _wake.Set();
        }
    }

    public void Aim(int left, int top, int size)
    {
        lock (_aim) _target = (left - Margin, top - Margin, size + Margin * 2);
        if (Latest.IsEmpty) _wake.Set();
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Backdrop", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        _wake.Set();
        _thread?.Join(1000);
        _thread = null;
    }

    public void Dispose()
    {
        Stop();
        _wake.Dispose();
    }

    private void Loop()
    {
        using var copier = new ScreenCopier();
        while (_running)
        {
            (int Left, int Top, int Size) target;
            lock (_aim) target = _target;
            if (target.Size > 0 && copier.Copy(target.Left, target.Top, target.Size, _back))
            {
                // Unchanged screens keep their version, so a resting orb doesn't have to redraw.
                if (!_back.SameAs(Latest))
                {
                    _back.Soften();
                    lock (Gate) (Latest, _back) = (_back, Latest);
                    Interlocked.Increment(ref _version);
                }
            }

            _wake.WaitOne(_fast ? FastDelay : IdleDelay);
        }
    }

    private sealed class ScreenCopier : IDisposable
    {
        private nint _dc;
        private nint _bitmap;
        private nint _previous;
        private nint _bits;
        private int _size;

        public bool Copy(int left, int top, int size, Backdrop into)
        {
            // Fails on the lock screen and during some display changes; the last good picture stays.
            var screen = Native.GetDC(0);
            if (screen == 0) return false;
            try
            {
                if (size != _size && !Allocate(screen, size)) return false;
                if (!Native.BitBlt(_dc, 0, 0, size, size, screen, left, top, Native.SourceCopy)) return false;
                into.Resize(size, size);
                into.Left = left;
                into.Top = top;
                Marshal.Copy(_bits, into.Pixels, 0, size * size);
                return true;
            }
            finally
            {
                _ = Native.ReleaseDC(0, screen);
            }
        }

        public void Dispose()
        {
            if (_dc == 0) return;
            Native.SelectObject(_dc, _previous);
            Native.DeleteObject(_bitmap);
            Native.DeleteDC(_dc);
            _dc = 0;
            _size = 0;
        }

        private bool Allocate(nint screen, int size)
        {
            Dispose();
            var header = new Native.BitmapHeader
            {
                Size = Marshal.SizeOf<Native.BitmapHeader>(),
                Width = size,
                Height = -size, // top row first
                Planes = 1,
                Bits = 32,
            };
            var bitmap = Native.CreateDIBSection(screen, header, 0, out _bits, 0, 0);
            if (bitmap == 0) return false;
            _dc = Native.CreateCompatibleDC(screen);
            _bitmap = bitmap;
            _previous = Native.SelectObject(_dc, bitmap);
            _size = size;
            return true;
        }
    }
}
