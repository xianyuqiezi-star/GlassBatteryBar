using System.IO;
using System.Threading;
using System.Windows;

namespace GlassBatteryBar;

public partial class App : System.Windows.Application
{
    private const string MutexName = "Local\\GlassBatteryBar_SingleInstance_Mutex";
    private const string ActivateEventName = "Local\\GlassBatteryBar_Activate_Event";

    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activateEvent;
    private CancellationTokenSource? _listenCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Contains("--self-check", StringComparer.OrdinalIgnoreCase))
        {
            Services.HidBatteryReader.RunSelfCheck();
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                LogCrash("UnhandledException", ex);
        };

        _singleInstanceMutex = new Mutex(false, MutexName);
        try
        {
            _ownsMutex = _singleInstanceMutex.WaitOne(0, false);
        }
        catch (AbandonedMutexException)
        {
            // Previous instance crashed while holding mutex; we now own it safely.
            _ownsMutex = true;
        }

        if (!_ownsMutex)
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ActivateEventName);
                ev.Set();
            }
            catch { }

            Shutdown();
            return;
        }

        base.OnStartup(e);

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _listenCts = new CancellationTokenSource();
        var ct = _listenCts.Token;
        var evHandle = _activateEvent;
        _ = Task.Run(() => ListenForActivate(evHandle, ct));

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private void ListenForActivate(EventWaitHandle evHandle, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (evHandle.WaitOne(400))
                {
                    if (ct.IsCancellationRequested) break;
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (MainWindow is MainWindow mw)
                        {
                            mw.BringToFrontAndFlash();
                        }
                    });
                }
            }
        }
        catch (ObjectDisposedException) { }
        catch { }
    }

    private static void LogCrash(string kind, Exception ex)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GlassBatteryBar");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "error.log"), $"[{DateTime.Now:O}] {kind}: {ex}\n\n");
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _listenCts?.Cancel(); } catch { }
        try { _activateEvent?.Set(); } catch { }
        try { _activateEvent?.Dispose(); } catch { }
        try { _listenCts?.Dispose(); } catch { }

        if (_ownsMutex && _singleInstanceMutex != null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
        }
        try { _singleInstanceMutex?.Dispose(); } catch { }

        base.OnExit(e);
    }
}
