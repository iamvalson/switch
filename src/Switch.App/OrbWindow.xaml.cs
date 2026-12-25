using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Switch.App.Platform;
using Switch.Core.Conversion;
using Switch.Core.Glass;
using Switch.Core.Orb;
using Switch.Core.Settings;

namespace Switch.App;

public partial class OrbWindow : Window
{
    private const int Dips = 290;
    private const double Unit = Dips / (2 * RingGeometry.WindowHalf);
    private const double RestingHit = 76;
    private const double ActiveHit = 2 * RingGeometry.SliceOuter * Unit;
    private const int DragThreshold = 4;
    private const double SecondsUntilAsleep = 12;
    private const double WakeDistance = 4;
    private static readonly TimeSpan IdleFrame = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan AsleepFrame = TimeSpan.FromMilliseconds(250);
    private static readonly Brush DarkText = Frozen(Color.FromRgb(0x10, 0x29, 0x2B));

    private readonly SettingsStore _store;
    private readonly BatchConverter _converter;
    private readonly GlassRenderer _renderer = new();
    private readonly OrbAnimator _animator = new();
    private readonly BackdropCapture _backdrop = new();
    private readonly DispatcherTimer _idle;
    private readonly DispatcherTimer _pillTimer = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly CancellationTokenSource _quit = new();

    private AppSettings _settings;
    private WriteableBitmap? _bitmap;
    private nint _handle;
    private int _centreX;
    private int _centreY;
    private double _lastFrame;
    private long _drawnBackdrop = -1;
    private bool _fastFrames;
    private double _lastActive;
    private bool _quitting;
    private bool _pressed;
    private bool _moving;
    private NativePoint _pressedAt;
    private (int X, int Y) _pressedCentre;
    private Task _work = Task.CompletedTask;
    private int _done;
    private int _total;
    private string? _reveal;

    public OrbWindow(SettingsStore store, BatchConverter converter)
    {
        InitializeComponent();
        _store = store;
        _converter = converter;
        _settings = store.Load();
        _idle = new DispatcherTimer(DispatcherPriority.Render) { Interval = IdleFrame };
        _idle.Tick += (_, _) => Frame();
        _pillTimer.Tick += (_, _) => HidePill();

        AllowDrop = true;
        DragEnter += OnDragMoved;
        DragOver += OnDragMoved;
        DragLeave += (_, _) => EndDrag();
        Drop += OnDrop;
        HitArea.MouseLeftButtonDown += OnPress;
        HitArea.MouseMove += OnMove;
        HitArea.MouseLeftButtonUp += OnRelease;
        HitArea.LostMouseCapture += (_, _) => EndMove();
        MouseRightButtonUp += (_, _) => MenuRequested?.Invoke();
        Pill.MouseLeftButtonUp += (_, _) => Reveal();
        SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
    }

    /// <summary>The user right-clicked the orb.</summary>
    public event Action? MenuRequested;

    internal OrbSession Session { get; } = new();

    internal Task Work => _work;

    internal string PillMessage => Pill.Visibility == Visibility.Visible ? PillText.Text : "";

    internal bool LiveGlass { get; private set; }

    /// <summary>The show/hide shortcut the user chose.</summary>
    public Shortcut Shortcut => Shortcut.Find(_settings.Shortcut);

    /// <summary>False when another app already owns the chosen shortcut.</summary>
    public bool ShortcutWorks { get; private set; }

    public bool ShowInScreenshots
    {
        get => _settings.ShowInScreenshots;
        set
        {
            Remember(_settings with { ShowInScreenshots = value });
            ApplyCapturePolicy();
        }
    }

    /// <summary>Shows the orb with its entrance ripple. If it is already out, ripples so it can be found.</summary>
    public void Appear()
    {
        if (_quitting) return;
        if (!IsVisible) Show();
        Place(_centreX, _centreY);
        _animator.ReducedMotion = !SystemParameters.ClientAreaAnimation;
        if (Session.Stage == OrbStage.Resting) _animator.Appear();
        _backdrop.Start();
        _idle.Start();
        Frame();
        if (_settings.WelcomeShown) return;
        ShowPill("Drag an image or document onto the orb", TimeSpan.FromSeconds(8));
        Remember(_settings with { WelcomeShown = true });
    }

    public void Dismiss()
    {
        if (!IsVisible) return;
        EndDrag();
        HidePill();
        _idle.Stop();
        FastFrames(false);
        _backdrop.Stop();
        Hide();
    }

    public void Toggle()
    {
        if (IsVisible) Dismiss();
        else Appear();
    }

    public void Quit()
    {
        _quitting = true;
        SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        _quit.Cancel();
        try
        {
            // Give the current file a moment to clean up its temporary copy.
            _work.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
            // Cancelled, as intended.
        }

        Dismiss();
        _backdrop.Dispose();
        ReleaseShortcut();
        Close();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_handle)!.AddHook(OnMessage);

        // Keep the orb out of Alt+Tab and never let it steal focus from what the user is doing.
        var style = Native.GetWindowLongPtr(_handle, Native.ExtendedStyle);
        Native.SetWindowLongPtr(_handle, Native.ExtendedStyle, style | Native.ToolWindow | Native.NoActivate);
        ShortcutWorks = Claim(Shortcut);
        if (!ShortcutWorks) Log.Info($"{Shortcut.Label} is used by another app");
        ApplyCapturePolicy();

        if (_settings is { X: { } x, Y: { } y })
        {
            (_centreX, _centreY) = (x, y);
        }
        else
        {
            var monitor = Native.MonitorAt(new NativePoint { X = 0, Y = 0 }, primary: true);
            (_centreX, _centreY) = Placement.Default(monitor.WorkArea, Reach(monitor.Scale));
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Alt+F4 or a polite "close" from another program puts the orb away; Quit really closes it.
        if (!_quitting)
        {
            e.Cancel = true;
            Dismiss();
        }

        base.OnClosing(e);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_moving) Dispatcher.BeginInvoke(() => Place(_centreX, _centreY));
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static int Reach(double scale) => (int)Math.Ceiling(Dips * scale * 0.43);

    /// <summary>Changes the shortcut, or keeps the current one and says why if another app has it.</summary>
    public bool ChangeShortcut(Shortcut shortcut)
    {
        var previous = Shortcut;
        ReleaseShortcut();
        if (Claim(shortcut))
        {
            ShortcutWorks = true;
            Remember(_settings with { Shortcut = shortcut.Label });
            return true;
        }

        ShortcutWorks = shortcut != previous && Claim(previous);
        ShowPill($"{shortcut.Label} is used by another app", TimeSpan.FromSeconds(5));
        return false;
    }

    private bool Claim(Shortcut shortcut) =>
        shortcut.IsNone || Native.RegisterHotKey(_handle, 1, shortcut.Modifiers | Native.ModNoRepeat, shortcut.Key);

    private void ReleaseShortcut()
    {
        if (_handle != 0) Native.UnregisterHotKey(_handle, 1);
    }

    private nint OnMessage(nint window, int message, nint wide, nint low, ref bool handled)
    {
        if (message != Native.HotKeyMessage) return 0;
        handled = true;
        Toggle();
        return 0;
    }

    /// <summary>
    /// Refraction needs a picture of the screen without the orb in it, and Windows can only leave the
    /// orb out of that picture by leaving it out of all screenshots.
    /// </summary>
    private void ApplyCapturePolicy()
    {
        if (_handle == 0) return;
        var exclude = !_settings.ShowInScreenshots;
        var applied = Native.SetWindowDisplayAffinity(_handle, exclude ? Native.ExcludeFromCapture : Native.NoCaptureLimit);
        LiveGlass = exclude && applied;
        if (exclude && !applied) Log.Info("Live refraction is unavailable on this version of Windows");
        _drawnBackdrop = -1;
    }

    private void Remember(AppSettings settings)
    {
        _settings = settings;
        if (!_store.Save(settings)) Log.Info("Settings could not be saved");
    }

    // ---- Placement -------------------------------------------------------------------------------

    private void Place(int x, int y)
    {
        var monitor = Native.MonitorAt(new NativePoint { X = x, Y = y });
        (_centreX, _centreY) = Placement.Clamp(x, y, monitor.WorkArea, Reach(monitor.Scale));
        var half = (int)Math.Round(Dips * monitor.Scale / 2);
        Native.SetWindowPos(_handle, Native.TopMost, _centreX - half, _centreY - half, 0, 0,
            Native.NoSize | Native.NoActivateMove);
    }

    private void OnDisplaysChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible) Place(_centreX, _centreY);
        });

    private void OnPress(object sender, MouseButtonEventArgs e)
    {
        if (Session.Stage == OrbStage.Choosing || !Native.GetCursorPos(out _pressedAt)) return;
        _pressedCentre = (_centreX, _centreY);
        _pressed = HitArea.CaptureMouse();
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (!_pressed || !Native.GetCursorPos(out var now)) return;
        int dx = now.X - _pressedAt.X, dy = now.Y - _pressedAt.Y;
        if (!_moving && Math.Abs(dx) < DragThreshold && Math.Abs(dy) < DragThreshold) return;
        _moving = true;
        HidePill();
        FastFrames(true);
        Place(_pressedCentre.X + dx, _pressedCentre.Y + dy);
    }

    private void OnRelease(object sender, MouseButtonEventArgs e)
    {
        var clicked = _pressed && !_moving;
        HitArea.ReleaseMouseCapture();
        EndMove();
        if (clicked && Session.Stage == OrbStage.Resting) _animator.Appear();
    }

    private void EndMove()
    {
        if (_moving) Remember(_settings with { X = _centreX, Y = _centreY });
        _pressed = _moving = false;
    }

    // ---- Dragging files --------------------------------------------------------------------------

    private static IReadOnlyList<string> Files(DragEventArgs e)
    {
        try
        {
            // Files dragged straight out of a browser or a zip have no path on disk, so there is
            // nothing to save next to. Those report no files and are politely refused.
            return e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files ? files : [];
        }
        catch (Exception error) when (error is ExternalException or OutOfMemoryException or InvalidOperationException)
        {
            return [];
        }
    }

    private void OnDragMoved(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (Session.Stage == OrbStage.Resting)
        {
            var files = Files(e);
            if (Session.DragEnter(files)) OpenRing();
            else if (e.RoutedEvent == DragEnterEvent) Refuse(files);
        }

        var at = e.GetPosition(Root);
        var ready = Session.DragOver((at.X - Dips / 2.0) / Unit, (Dips / 2.0 - at.Y) / Unit);
        CoreLabel.Text = Session.Stage == OrbStage.Converting ? CoreLabel.Text : Session.HoveredFormat is { } format ? $"to {format.Label}" : "";

        // Only ever ask for a copy. Accepting a move would let the source delete the original.
        e.Effects = !ready ? DragDropEffects.None
            : e.AllowedEffects.HasFlag(DragDropEffects.Copy) ? DragDropEffects.Copy
            : e.AllowedEffects & DragDropEffects.Link;
    }

    private void Refuse(IReadOnlyList<string> files)
    {
        _animator.Refuse();
        ShowPill(
            files.Count == 0 ? "Drag files from a folder"
            : files.Any(Directory.Exists) ? "Folders aren't supported yet"
            : files.Select(Engines.Installed.Missing).FirstOrDefault(app => app is not null) is { } app ? $"{Describe(files)} need {app}"
            : $"Can't convert {Describe(files)} yet",
            TimeSpan.FromSeconds(3));
    }

    private static string Describe(IReadOnlyList<string> files)
    {
        var extension = Path.GetExtension(files[0]);
        return files.Count > 1 ? "these files" : extension.Length is > 1 and <= 8 ? $"{extension.ToUpperInvariant()[1..]} files" : "this file";
    }

    private void OpenRing()
    {
        HidePill();
        HitArea.Width = HitArea.Height = ActiveHit;
        Labels.Children.Clear();
        foreach (var format in Session.Formats)
            Labels.Children.Add(new TextBlock { Text = format.Label, Foreground = Brushes.White, Opacity = 0 });
        // Accept drops on the ring from this moment, even if the file is flicked across before the next frame.
        UpdateLayout();
        FastFrames(true);
    }

    private void CloseRing()
    {
        HitArea.Width = HitArea.Height = RestingHit;
        Labels.Children.Clear();
        CoreLabel.Text = "";
        FastFrames(true);
    }

    private void EndDrag()
    {
        if (Session.Stage != OrbStage.Choosing) return;
        Session.DragLeave();
        CloseRing();
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        OnDragMoved(sender, e);
        var accepted = e.Effects != DragDropEffects.None;
        var request = accepted ? Session.Drop() : null;
        if (request is null)
        {
            EndDrag();
            return;
        }

        CloseRing();
        // Return to the source app straight away; it is frozen until this handler finishes.
        _work = ConvertAsync(request);
    }

    // ---- Converting ------------------------------------------------------------------------------

    private async Task ConvertAsync(DropRequest request)
    {
        _done = 0;
        _total = request.Files.Count;
        CoreLabel.Text = _total > 1 ? $"0/{_total}" : "";
        try
        {
            var progress = new Progress<int>(done =>
            {
                if (Session.Stage != OrbStage.Converting) return;
                _done = done;
                if (_total > 1) CoreLabel.Text = $"{done}/{_total}";
            });
            // A short pause keeps the change of state readable when a conversion is nearly instant.
            var pause = Task.Delay(450, _quit.Token);
            var summary = await _converter.RunAsync(request.Files, request.Format, progress, _quit.Token);
            await pause;
            foreach (var failure in summary.Results.Where(r => r.Status == ConversionStatus.Failed))
                Log.Info($"{Path.GetExtension(failure.Source)} to {request.Format.Label} failed: {failure.Error}");
            _reveal = summary.Outputs.LastOrDefault();
            Finish(summary.Message, summary.HasFailures ? 7 : 4);
        }
        catch (OperationCanceledException)
        {
            // Quitting.
        }
        catch (Exception e)
        {
            Log.Error("Conversion", e);
            _reveal = null;
            Finish("Something went wrong", 7);
        }
    }

    private void Finish(string message, int seconds)
    {
        Session.Finished();
        CoreLabel.Text = "";
        FastFrames(true);
        var reveal = _reveal;
        ShowPill(message, TimeSpan.FromSeconds(seconds));
        _reveal = reveal;
        Pill.Cursor = reveal is null ? null : Cursors.Hand;
        Pill.ToolTip = reveal is null ? null : "Show in folder";
    }

    private void Reveal()
    {
        if (_reveal is not { } path || !File.Exists(path)) return;
        HidePill();
        // Quotes can't appear in Windows file names, so the path can't break out of the argument.
        using var _ = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false });
    }

    private void ShowPill(string text, TimeSpan time)
    {
        _reveal = null;
        Pill.Cursor = null;
        Pill.ToolTip = null;
        PillText.Text = text;
        Pill.Visibility = IsVisible ? Visibility.Visible : Visibility.Collapsed;
        UIElementAutomationPeer.FromElement(PillText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        _pillTimer.Stop();
        _pillTimer.Interval = time;
        _pillTimer.Start();
    }

    private void HidePill()
    {
        _pillTimer.Stop();
        Pill.Visibility = Visibility.Collapsed;
    }

    // ---- Drawing ---------------------------------------------------------------------------------

    /// <summary>Full frame rate while something moves, a slow tick otherwise.</summary>
    private void FastFrames(bool fast)
    {
        if (fast == _fastFrames || (fast && !IsVisible)) return;
        _fastFrames = fast;
        _backdrop.Fast = fast;
        if (fast) CompositionTarget.Rendering += OnRendering;
        else CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e) => Frame();

    internal void Frame()
    {
        if (!IsVisible) return;
        var now = _clock.Elapsed.TotalSeconds;
        var elapsed = now - _lastFrame;
        if (elapsed < 0.008) return;
        _lastFrame = now;

        if (Sleeping(now))
        {
            Draw(now, onlyIfScreenChanged: true);
            return;
        }

        Stretch();
        _animator.Step(elapsed, Session.Stage, Session.Formats.Count, Session.Hovered);
        FastFrames(!_animator.Settled || _moving || Session.Stage == OrbStage.Converting);
        Draw(now, onlyIfScreenChanged: _animator.ReducedMotion && !_fastFrames);
    }

    /// <summary>
    /// After a while with nothing going on and the pointer elsewhere, the liquid holds still so the orb costs
    /// next to nothing. It wakes as soon as the pointer comes near.
    /// </summary>
    private bool Sleeping(double now)
    {
        var unit = Unit * VisualTreeHelper.GetDpi(this).DpiScaleX;
        var near = Native.GetCursorPos(out var at) && Math.Max(Math.Abs(at.X - _centreX), Math.Abs(at.Y - _centreY)) < WakeDistance * unit;
        if (near || _fastFrames || !_animator.Settled || Session.Stage != OrbStage.Resting) _lastActive = now;
        var asleep = now - _lastActive > SecondsUntilAsleep;
        var interval = asleep ? AsleepFrame : IdleFrame;
        if (_idle.Interval != interval) _idle.Interval = interval;
        return asleep;
    }

    /// <summary>
    /// Leans the orb towards a file on its way over. Windows only reports a drag once it is on top of
    /// the orb, so before that a held mouse button nearby is the best available hint.
    /// </summary>
    private void Stretch()
    {
        if (Session.Stage != OrbStage.Resting || _pressed || !Native.LeftButtonDown() || !Native.GetCursorPos(out var at))
        {
            _animator.Relax();
            return;
        }

        var unit = Unit * VisualTreeHelper.GetDpi(this).DpiScaleX;
        _animator.PullTowards((at.X - _centreX) / unit, (_centreY - at.Y) / unit);
    }

    private unsafe void Draw(double now, bool onlyIfScreenChanged)
    {
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var size = (int)Math.Round(Dips * scale);
        if (_bitmap is null || _bitmap.PixelWidth != size)
        {
            _renderer.Resize(size);
            _bitmap = new WriteableBitmap(size, size, 96 * scale, 96 * scale, PixelFormats.Pbgra32, null);
            GlassImage.Source = _bitmap;
            _drawnBackdrop = -1;
        }

        Native.GetWindowRect(_handle, out var window);
        if (LiveGlass) _backdrop.Aim(window.Left, window.Top, size);
        if (onlyIfScreenChanged && _drawnBackdrop == (LiveGlass ? _backdrop.Version : 0)) return;

        var converting = Session.Stage == OrbStage.Converting;
        var state = new GlassState
        {
            Slices = _animator.Slices,
            Open = _animator.Open,
            Radius = _animator.Radius,
            Liquid = _animator.Liquid,
            Time = _animator.Time,
            Ripple = _animator.Ripple,
            ArcStart = converting && _total <= 1 ? (float)(now * 0.9 % 1) : 0,
            ArcLength = !converting ? 0 : _total <= 1 ? 0.3f : Math.Max(0.02f, (float)_done / _total),
            ScreenLeft = window.Left,
            ScreenTop = window.Top,
        };

        _bitmap.Lock();
        try
        {
            var target = new Span<uint>((void*)_bitmap.BackBuffer, size * size);
            if (LiveGlass)
            {
                lock (_backdrop.Gate)
                {
                    _renderer.Render(target, state, _animator.Lift, _backdrop.Latest);
                    _drawnBackdrop = _backdrop.Version;
                    DrawLabels(window, scale, _backdrop.Latest);
                }
            }
            else
            {
                _renderer.Render(target, state, _animator.Lift, null);
                _drawnBackdrop = 0;
                DrawLabels(window, scale, null);
            }

            _bitmap.AddDirtyRect(new Int32Rect(0, 0, size, size));
        }
        finally
        {
            _bitmap.Unlock();
        }
    }

    private void DrawLabels(NativeRect window, double scale, Backdrop? backdrop)
    {
        var count = Labels.Children.Count;
        var radius = 0.35 + (RingGeometry.RingMiddle - 0.35) * _animator.Open;
        for (var i = 0; i < count; i++)
        {
            var label = (TextBlock)Labels.Children[i];
            if (label.ActualWidth == 0) label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var (x, y) = RingGeometry.SliceCentre(i, count, radius);
            double cx = Dips / 2.0 + x * Unit, cy = Dips / 2.0 - y * Unit;
            Canvas.SetLeft(label, cx - label.DesiredSize.Width / 2);
            Canvas.SetTop(label, cy - label.DesiredSize.Height / 2);
            label.Opacity = Math.Clamp(_animator.Open * 2 - 1, 0, 1);
            label.Foreground = i == Session.Hovered ? DarkText : Readable(label.Foreground, window, scale, cx, cy, backdrop);
        }

        if (CoreLabel.Text.Length > 0)
            CoreLabel.Foreground = Readable(CoreLabel.Foreground, window, scale, Dips / 2.0, Dips / 2.0, backdrop);
    }

    /// <summary>White text over dark screens, dark text over light ones, without flickering in between.</summary>
    private static Brush Readable(Brush current, NativeRect window, double scale, double x, double y, Backdrop? backdrop)
    {
        if (backdrop is null) return Brushes.White;
        var brightness = backdrop.Brightness(window.Left + x * scale, window.Top + y * scale, (int)(20 * scale), (int)(8 * scale));
        return brightness > 0.62f ? DarkText : brightness < 0.52f ? Brushes.White : current;
    }
}
