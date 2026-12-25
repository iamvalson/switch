using System.Windows;
using System.Windows.Threading;
using Switch.App.Platform;
using Switch.Core.Conversion;
using Switch.Core.Settings;

namespace Switch.App;

public partial class App : Application
{
    private const string InstanceName = @"Local\iamvalson.Switch";

    private Mutex? _instance;
    private EventWaitHandle? _showRequest;
    private RegisteredWaitHandle? _showWait;
    private OrbWindow? _orb;
    private TrayIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("Fatal", args.ExceptionObject as Exception);

        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + ".Show");
        _instance = new Mutex(true, InstanceName, out var first);
        if (!first)
        {
            // Already running: ask that copy to show its orb instead of opening a second one.
            _showRequest.Set();
            Shutdown();
            return;
        }

        _orb = new OrbWindow(new SettingsStore(SettingsStore.DefaultPath), new BatchConverter());
        _tray = new TrayIcon(_orb, Shutdown);
        _orb.MenuRequested += _tray.OpenMenu;
        _showWait = ThreadPool.RegisterWaitForSingleObject(
            _showRequest, (_, _) => Dispatcher.BeginInvoke(() => _orb.Appear()), null, Timeout.Infinite, false);
        _orb.Appear();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showWait?.Unregister(null);
        _orb?.Quit();
        _tray?.Dispose();
        _showRequest?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep the orb alive after a one-off UI problem, but leave a trace for bug reports.
        Log.Error("Unhandled", e.Exception);
        e.Handled = _orb is { IsLoaded: true };
    }
}
