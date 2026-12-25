using System.Runtime.ExceptionServices;
using System.Windows.Threading;

namespace Switch.App.Tests;

/// <summary>Runs test code on a real WPF thread, because drag and drop needs one with a message loop.</summary>
internal static class UiThread
{
    public static void Run(Func<Task> test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await test();
                }
                catch (Exception e)
                {
                    failure = e;
                }

                dispatcher.InvokeShutdown();
            });
            Dispatcher.Run();
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(60))) throw new TimeoutException("The UI test did not finish");
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
    }
}
