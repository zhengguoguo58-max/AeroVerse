using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace AeroVerseDesktop;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\AeroVerse_SingleInstance_Mutex";
    private const string ActivateEventName = @"Local\AeroVerse_Activate_Event";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWait;

    protected override void OnStartup(StartupEventArgs e)
    {
        RegisterGlobalExceptionHandlers();

        bool createdNew;
        try
        {
            _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out createdNew);
        }
        catch (AbandonedMutexException)
        {
            createdNew = true;
        }
        catch
        {
            createdNew = true;
        }

        if (!createdNew)
        {
            try
            {
                using var existing = EventWaitHandle.OpenExisting(ActivateEventName);
                existing.Set();
            }
            catch
            {
            }

            try
            {
                _singleInstanceMutex?.Dispose();
                _singleInstanceMutex = null;
            }
            catch
            {
            }

            Shutdown();
            return;
        }

        base.OnStartup(e);

        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            _activateWait = ThreadPool.RegisterWaitForSingleObject(
                _activateEvent,
                (_, _) => Dispatcher.BeginInvoke(new Action(RestoreExistingWindow)),
                null,
                Timeout.Infinite,
                false);
        }
        catch
        {
        }

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private void RestoreExistingWindow()
    {
        if (MainWindow is MainWindow mw)
        {
            mw.RestoreFromTray();
        }
        else if (MainWindow != null)
        {
            MainWindow.Show();
            if (MainWindow.WindowState == WindowState.Minimized)
                MainWindow.WindowState = WindowState.Normal;
            MainWindow.Activate();
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("ui-unhandled", args.Exception);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                LogCrash("domain-unhandled", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("task-unobserved", args.Exception);
            args.SetObserved();
        };
    }

    internal static void LogCrash(string source, Exception ex)
    {
        try
        {
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AeroVerse",
                "logs");
            Directory.CreateDirectory(logDir);
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}\r\n";
            File.AppendAllText(Path.Combine(logDir, "crash.log"), line);
        }
        catch
        {
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _activateWait?.Unregister(null); } catch { }
        try { _activateEvent?.Dispose(); } catch { }
        try
        {
            if (_singleInstanceMutex != null)
            {
                _singleInstanceMutex.ReleaseMutex();
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
            }
        }
        catch { }

        base.OnExit(e);
    }
}

