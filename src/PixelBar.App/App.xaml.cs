using System.IO;
using System.Threading;
using System.Windows;

namespace PixelBar.App;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\HaloPixelBarEqStudio_SingleInstance_Mutex";
    private const string ActivateEventName = @"Local\HaloPixelBarEqStudio_ActivateWindow_Event";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private CancellationTokenSource? _listenerCts;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // Another instance is already running (or minimized in tray) — wake its window and exit the duplicate process.
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ActivateEventName);
                ev.Set();
            }
            catch { }

            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown(0);
            return;
        }

        base.OnStartup(e);

        // Resilience guards: never silently exit on transient UI/background exceptions; log and keep running.
        DispatcherUnhandledException += (_, args) =>
        {
            LogRuntimeError("UI", args.Exception);
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogRuntimeError("Task", args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                LogRuntimeError("AppDomain", ex);
        };

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        _mainWindow = new MainWindow();
        MainWindow = _mainWindow;
        if (!startMinimized)
        {
            _mainWindow.Show();
        }

        StartActivationListener();
    }

    private static void LogRuntimeError(string source, Exception ex)
    {
        try
        {
            string logDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "config");
            string dir = Directory.Exists(@"e:\PixelBar\config") ? @"e:\PixelBar\config" : Path.GetFullPath(logDir);
            Directory.CreateDirectory(dir);
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex.GetType().Name}: {ex.Message}\r\n{ex.StackTrace}\r\n";
            File.AppendAllText(Path.Combine(dir, "runtime.log"), line);
        }
        catch { }
    }

    private void StartActivationListener()
    {
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _listenerCts = new CancellationTokenSource();
        var token = _listenerCts.Token;
        var waitHandle = _activateEvent;

        _ = Task.Run(() =>
        {
            var handles = new WaitHandle[] { waitHandle, token.WaitHandle };
            while (!token.IsCancellationRequested)
            {
                int idx = WaitHandle.WaitAny(handles);
                if (idx != 0 || token.IsCancellationRequested) break;
                Dispatcher.BeginInvoke(() => _mainWindow?.ShowMainWindow());
            }
        }, token);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _listenerCts?.Cancel(); } catch { }
        try { _activateEvent?.Dispose(); } catch { }
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        try { _instanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }
}
