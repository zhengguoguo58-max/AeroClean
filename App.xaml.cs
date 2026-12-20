using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace AeroClean;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\AeroClean_SingleInstance_Mutex";
    private const string ActivateEventName = @"Local\AeroClean_Activate_Event";
    private static readonly object LogFileLock = new object();

    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWait;
    private volatile bool _isShuttingDown;

    protected override void OnStartup(StartupEventArgs e)
    {
        RegisterGlobalExceptionHandlers();

        bool createdNew;
        try
        {
            _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out createdNew);
            _ownsMutex = createdNew;
        }
        catch (AbandonedMutexException)
        {
            createdNew = true;
            _ownsMutex = true;
        }
        catch
        {
            createdNew = true;
            _ownsMutex = false;
        }

        if (!createdNew)
        {
            bool hasVisibleExistingWindow = HasVisibleExistingInstance();
            if (hasVisibleExistingWindow)
            {
                try
                {
                    using var existing = EventWaitHandle.OpenExisting(ActivateEventName);
                    existing.Set();
                }
                catch
                {
                }

                ReleaseSingleInstanceLock();
                Shutdown();
                return;
            }

            // Existing mutex holder has no visible window (zombie/exiting instance); allow new window to launch
            LogRun("[WARN] 检测到无窗口残留实例占用互斥体，已允许新实例启动。");
            ReleaseSingleInstanceLock();
        }

        base.OnStartup(e);

        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            _activateWait = ThreadPool.RegisterWaitForSingleObject(
                _activateEvent,
                (_, _) =>
                {
                    if (_isShuttingDown || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                        return;
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(BringMainWindowToFront));
                    }
                    catch { }
                },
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

    private static bool HasVisibleExistingInstance()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            foreach (var proc in Process.GetProcessesByName(current.ProcessName))
            {
                try
                {
                    if (proc.Id != current.Id && !proc.HasExited && proc.MainWindowHandle != IntPtr.Zero)
                        return true;
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }
        return false;
    }

    private void BringMainWindowToFront()
    {
        if (_isShuttingDown || MainWindow == null || !MainWindow.IsLoaded) return;
        try
        {
            if (!MainWindow.IsVisible) MainWindow.Show();
            if (MainWindow.WindowState == WindowState.Minimized) MainWindow.WindowState = WindowState.Normal;
            MainWindow.Activate();
            MainWindow.Focus();
        }
        catch { }
    }

    internal void ReleaseSingleInstanceLock()
    {
        _isShuttingDown = true;
        try { _activateWait?.Unregister(null); _activateWait = null; } catch { }
        try { _activateEvent?.Dispose(); _activateEvent = null; } catch { }
        try
        {
            if (_singleInstanceMutex != null)
            {
                if (_ownsMutex)
                {
                    try { _singleInstanceMutex.ReleaseMutex(); } catch { }
                    _ownsMutex = false;
                }
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
            }
        }
        catch { }
    }

    internal static void LogRun(string message)
    {
        try
        {
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AeroClean",
                "logs");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, "run.log");
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\r\n";
            lock (LogFileLock)
            {
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 2 * 1024 * 1024)
                {
                    string backupPath = Path.Combine(logDir, "run.prev.log");
                    try { File.Delete(backupPath); } catch { }
                    try { File.Move(logPath, backupPath); } catch { }
                }
                File.AppendAllText(logPath, line);
            }
        }
        catch
        {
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
                "AeroClean",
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
        ReleaseSingleInstanceLock();
        base.OnExit(e);
        // Ensure no stray background/COM thread keeps a windowless zombie process alive
        Environment.Exit(0);
    }
}
