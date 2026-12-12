using Avalonia;
using Avalonia.Threading;

namespace DayzServerManager;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        string name = @"Local\DayzServerManager-" + Environment.UserName;
        using var mutex = new Mutex(true, name, out bool firstInstance);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-Show");
        if (!firstInstance) { show.Set(); return; }
        var registration = ThreadPool.RegisterWaitForSingleObject(show,
            (_, _) => Dispatcher.UIThread.Post(() => (Application.Current as App)?.ShowMainWindow()), null, -1, false);
        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        finally { registration.Unregister(null); mutex.ReleaseMutex(); }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
