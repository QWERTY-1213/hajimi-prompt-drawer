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
            ConfigureUtf8StdStreams();
            int code = SelfTestRunner.RunAll();
            Environment.Exit(code);
            return;
        }

        if (e.Args.Any(a => a.Equals("--reclassify-inbox", StringComparison.OrdinalIgnoreCase)))
        {
            ConfigureUtf8StdStreams();
            int code = PromptClassifier.ReclassifyInboxOnDisk();
            Environment.Exit(code);
            return;
        }

        int smartIdx = Array.FindIndex(e.Args, a =>
            a.Equals("--smart-search", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--smart-search-ai", StringComparison.OrdinalIgnoreCase));
        if (smartIdx >= 0 && smartIdx + 1 < e.Args.Length)
        {
            ConfigureUtf8StdStreams();
            bool useAi = e.Args[smartIdx].Equals("--smart-search-ai", StringComparison.OrdinalIgnoreCase);
            bool allowRemote = e.Args.Any(a => a.Equals("--allow-remote", StringComparison.OrdinalIgnoreCase));
            string query = e.Args[smartIdx + 1];
            using var store = new PromptStore(PromptStore.ResolveProjectBaseDir());
            var prompts = store.LoadPrompts();
            var settings = store.LoadSettings();
            var res = useAi
                ? PromptSmartSearch.ThinkWithAiAsync(query, prompts, settings, allowRemoteOverride: allowRemote).GetAwaiter().GetResult()
                : PromptSmartSearch.SearchLocal(query, prompts);
            Console.WriteLine($"MODE={res.SourceKind} | PROVIDER={res.ProviderLabel} | ELAPSED={res.ElapsedMs}ms");
            Console.WriteLine($"INTENT={res.IntentTitle}");
            Console.WriteLine($"THINKING={res.ThinkingSummary}");
            if (!string.IsNullOrWhiteSpace(res.FallbackNotice))
                Console.WriteLine($"NOTICE={res.FallbackNotice}");
            Console.WriteLine($"COMPOSE={string.Join(",", res.RecommendedComposeIds)}");
            foreach (var m in res.Matches)
                Console.WriteLine($"  - [{m.Item.Id}] ({m.Badge}) {m.Item.Title} :: {m.Reason}");
            Environment.Exit(0);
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

        if (e.Args.Any(a => a.Equals("--open-gallery", StringComparison.OrdinalIgnoreCase)))
        {
            int group = 1;
            if (e.Args.Any(a => a.Equals("--gallery-group-2", StringComparison.OrdinalIgnoreCase))) group = 2;
            else if (e.Args.Any(a => a.Equals("--gallery-all", StringComparison.OrdinalIgnoreCase))) group = 0;
            Dispatcher.BeginInvoke(() => _mainWindow.OpenStyleGalleryFromCli(group));
        }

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

    private static void ConfigureUtf8StdStreams()
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        try { Console.SetOut(new System.IO.StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true }); } catch { }
        try { Console.SetError(new System.IO.StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true }); } catch { }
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
