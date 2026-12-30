using System.Text;
using System.Threading;
using System.Windows;
using PromptDrawer.Services;
using PromptDrawer.Views;

namespace PromptDrawer;

public partial class App : Application
{
    private const string MutexName = "Local\\HajimiPromptDrawerSingleInstanceMutex";
    private const string WakeEventName = "Local\\HajimiPromptDrawerWakeEvent";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeCts;
    private Task? _wakeTask;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            int code = SelfTestRunner.RunAll();
            Environment.Exit(code);
            return;
        }

        if (e.Args.Any(a => a.Equals("--reclassify-inbox", StringComparison.OrdinalIgnoreCase)))
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            int code = PromptClassifier.ReclassifyInboxOnDisk();
            Environment.Exit(code);
            return;
        }

        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, MutexName, out bool isNew);
        if (!isNew)
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting(WakeEventName);
                ev.Set();
            }
            catch { /* ignore */ }
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            if (_mainWindow is not null && _mainWindow.IsVisible)
            {
                MessageBox.Show(_mainWindow, $"哈吉米提示词抽屉遇到异常：\n{args.Exception.Message}", "运行提示",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                MessageBox.Show($"哈吉米提示词抽屉遇到异常：\n{args.Exception.Message}", "运行提示",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            args.Handled = true;
        };

        bool startExpanded = e.Args.Any(a => a.Equals("--expanded", StringComparison.OrdinalIgnoreCase)) ||
                             !e.Args.Any(a => a.Equals("--collapsed", StringComparison.OrdinalIgnoreCase));

        _mainWindow = new MainWindow(startExpanded);
        MainWindow = _mainWindow;
        _mainWindow.Show();

        if (e.Args.Any(a => a.Equals("--open-compose", StringComparison.OrdinalIgnoreCase)))
            Dispatcher.BeginInvoke(() => _mainWindow.OpenComposeWorkbenchFromCli());

        _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
        _wakeCts = new CancellationTokenSource();
        var ct = _wakeCts.Token;
        var handles = new WaitHandle[] { _wakeEvent, ct.WaitHandle };

        _wakeTask = Task.Run(() =>
        {
            while (!ct.IsCancellationRequested)
            {
                int idx = WaitHandle.WaitAny(handles);
                if (idx != 0) break;
                if (!Dispatcher.HasShutdownStarted)
                    Dispatcher.BeginInvoke(() => _mainWindow?.ExpandAndFocus());
            }
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _wakeCts?.Cancel(); } catch { }
        try { _wakeTask?.Wait(800); } catch { }
        try { _wakeEvent?.Dispose(); } catch { }
        try { _wakeCts?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }
}
