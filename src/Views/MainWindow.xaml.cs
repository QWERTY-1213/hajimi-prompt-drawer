using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PromptDrawer.Models;
using PromptDrawer.Services;
using Forms = System.Windows.Forms;

namespace PromptDrawer.Views;

public partial class MainWindow : Window
{
    private const int HotkeyId = 0x5044;

    public static readonly DependencyProperty IsComposeSelectModeProperty = DependencyProperty.Register(
        nameof(IsComposeSelectMode), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));

    public bool IsComposeSelectMode
    {
        get => (bool)GetValue(IsComposeSelectModeProperty);
        set => SetValue(IsComposeSelectModeProperty, value);
    }

    private static readonly SolidColorBrush BrushOk = CreateFrozenBrush(129, 201, 149);       // Google Green 300 (#81C995)
    private static readonly SolidColorBrush BrushWarn = CreateFrozenBrush(253, 214, 99);      // Google Yellow 300 (#FDD663)
    private static readonly SolidColorBrush BrushPinActive = CreateFrozenBrush(138, 180, 248);// Google Blue 300 (#8AB4F8)

    private readonly PromptStore _store;
    private readonly ComposeQueueStore _queueStore;
    private readonly AppSettings _settings;
    private readonly LanPushServer _lanServer;
    private readonly FeishuInboxWatcher _feishuWatcher;
    private readonly ObservableCollection<PromptItem> _visiblePrompts = new();
    private readonly Dictionary<string, int> _copyEpoch = new();
    private readonly List<string> _composeSelectedIds = new();
    private ComposeQueuePayload _queuePayload;
    private List<PromptItem> _allPrompts = new();

    private Forms.NotifyIcon? _trayIcon;
    private Icon? _trayIconObj;
    private Forms.ContextMenuStrip? _trayMenu;
    private HwndSource? _hwndSource;
    private IntPtr _lastExternalHwnd = IntPtr.Zero;
    private bool _isExpanded;
    private bool _forceClosing;
    private bool _cleanedUp;
    private string _activeCategory = "全部";
    private string _hotkeyLabel = "Alt+P";

    // Pill vertical drag tracking
    private bool _pillMouseDown;
    private bool _pillDragged;
    private System.Windows.Point _pillDragStartScreen;
    private double _pillInitialTop;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public MainWindow(bool startExpanded = true)
    {
        InitializeComponent();

        var baseDir = PromptStore.ResolveProjectBaseDir();
        _store = new PromptStore(baseDir);
        _queueStore = new ComposeQueueStore(_store.DataDir);
        _settings = _store.LoadSettings();
        _allPrompts = _store.LoadPrompts();
        _queuePayload = _queueStore.Load();

        PromptItemsControl.ItemsSource = _visiblePrompts;
        Topmost = _settings.AlwaysOnTop;
        AutoCollapsePasteCheck.IsChecked = _settings.AutoCollapseAfterPaste;
        UpdatePinTopButtonUi();
        RefreshActivePlaybookBar();

        _store.ExternalDataChanged += OnExternalDataChanged;
        _store.StoreWarning += msg => SafeUiInvoke(() => SetStatus($"⚠️ {msg}", isWarn: true));

        _lanServer = new LanPushServer();
        _lanServer.OnPromptReceivedAsync = HandleIncomingMobilePromptAsync;

        _feishuWatcher = new FeishuInboxWatcher(_settings.FeishuInboxPath, _store.DataDir, _settings.WatchFeishuInbox);
        _feishuWatcher.OnPromptCapturedAsync = HandleIncomingFeishuPromptAsync;

        BuildCategoryChips();
        SetupTrayIcon();
        RefreshFilteredList();

        SourceInitialized += MainWindow_SourceInitialized;
        Closing += MainWindow_Closing;

        if (startExpanded) ExpandDrawer();
        else CollapseDrawer();
    }

    private void SafeUiInvoke(Action action)
    {
        if (_cleanedUp || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(action);
    }

    private void OnExternalDataChanged()
    {
        SafeUiInvoke(() =>
        {
            var expandedIds = _allPrompts.Where(p => p.IsExpanded).Select(p => p.Id).ToHashSet();
            _allPrompts = _store.LoadPrompts();
            foreach (var p in _allPrompts)
                if (expandedIds.Contains(p.Id)) p.IsExpanded = true;
            SyncComposeSelectionBadges();
            UpdateComposeSelectionBarUi();
            RefreshFilteredList();
            SetStatus($"🔄 检测到外部更新，已刷新（共 {_allPrompts.Count} 条）");
        });
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(handle);
        _hwndSource?.AddHook(WndProc);

        if (!Win32Helper.RegisterHotKey(handle, HotkeyId, Win32Helper.MOD_ALT | Win32Helper.MOD_NOREPEAT, Win32Helper.VK_P))
        {
            if (Win32Helper.RegisterHotKey(handle, HotkeyId, Win32Helper.MOD_CONTROL | Win32Helper.MOD_ALT | Win32Helper.MOD_NOREPEAT, Win32Helper.VK_P))
                _hotkeyLabel = "Ctrl+Alt+P";
            else
                _hotkeyLabel = "点边缘胶囊";
        }
        CollapsedPill.ToolTip = $"单击展开提示词抽屉｜按住上下拖动调位置（快捷键 {_hotkeyLabel}）";
        SetStatus($"就绪｜共 {_allPrompts.Count} 条前沿提示词｜快捷键 {_hotkeyLabel} 或点击边缘胶囊");
    }

    private static bool IsValidPasteTarget(IntPtr hwnd)
    {
        if (!Win32Helper.IsExternalWindow(hwnd)) return false;
        var sb = new StringBuilder(64);
        if (GetClassName(hwnd, sb, sb.Capacity) > 0)
        {
            var cls = sb.ToString();
            if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or "NotifyIconOverflowWindow")
                return false;
        }
        return true;
    }

    private void CaptureExternalTarget(IntPtr hwnd)
    {
        if (IsValidPasteTarget(hwnd)) _lastExternalHwnd = hwnd;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Helper.WM_ACTIVATE)
        {
            int state = wParam.ToInt32() & 0xFFFF;
            if (state != Win32Helper.WA_INACTIVE && lParam != IntPtr.Zero)
                CaptureExternalTarget(lParam);
        }
        else if (msg == Win32Helper.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            CaptureExternalTarget(Win32Helper.GetForegroundWindow());
            if (!IsVisible || !_isExpanded) ExpandAndFocus();
            else CollapseDrawer();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private Rect GetCurrentMonitorWorkAreaDip()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && _hwndSource?.CompositionTarget is not null)
            {
                var screen = Forms.Screen.FromHandle(hwnd);
                var waPx = screen.WorkingArea;
                var m = _hwndSource.CompositionTarget.TransformFromDevice;
                var tl = m.Transform(new System.Windows.Point(waPx.Left, waPx.Top));
                var br = m.Transform(new System.Windows.Point(waPx.Right, waPx.Bottom));
                return new Rect(tl, br);
            }
        }
        catch { /* fallback */ }
        return SystemParameters.WorkArea;
    }

    private void SetupTrayIcon()
    {
        _trayIconObj = CreateTrayIconSafe();
        _trayMenu = new Forms.ContextMenuStrip();
        _trayMenu.Items.Add("展开 / 收起抽屉", null, (_, _) => SafeUiInvoke(() =>
        {
            if (!IsVisible || !_isExpanded) ExpandAndFocus();
            else CollapseDrawer();
        }));
        _trayMenu.Items.Add("⚡ 粘剪贴板秒存", null, (_, _) => SafeUiInvoke(() =>
        {
            ExpandAndFocus();
            QuickPasteSaveBtn_Click(this, new RoutedEventArgs());
        }));
        _trayMenu.Items.Add("🧩 连招编排与冲突排雷", null, (_, _) => SafeUiInvoke(() =>
        {
            ExpandAndFocus();
            OpenComposeWorkbench();
        }));
        _trayMenu.Items.Add("📱 手机快传二维码", null, (_, _) => SafeUiInvoke(() =>
        {
            ExpandAndFocus();
            MobilePushBtn_Click(this, new RoutedEventArgs());
        }));
        _trayMenu.Items.Add("📂 打开数据目录", null, (_, _) => Win32Helper.OpenPathInExplorer(_store.DataDir));
        _trayMenu.Items.Add(new Forms.ToolStripSeparator());
        _trayMenu.Items.Add("退出提示词抽屉", null, (_, _) => SafeUiInvoke(QuitApp));

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "哈吉米提示词抽屉（单击展开/收起）",
            Icon = _trayIconObj,
            ContextMenuStrip = _trayMenu,
            Visible = true
        };
        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                SafeUiInvoke(() =>
                {
                    if (!IsVisible || !_isExpanded) ExpandAndFocus();
                    else CollapseDrawer();
                });
            }
        };
    }

    private static Icon CreateTrayIconSafe()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var bg = new SolidBrush(System.Drawing.Color.FromArgb(255, 66, 133, 244)); // Google Blue (#4285F4)
        g.FillEllipse(bg, 1, 1, 30, 30);
        using var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 255, 255, 255), 2.4f);
        g.DrawRectangle(pen, 9, 8, 14, 17);
        g.DrawLine(pen, 12, 13, 20, 13);
        g.DrawLine(pen, 12, 17, 20, 17);
        g.DrawLine(pen, 12, 21, 17, 21);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tmp = System.Drawing.Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            Win32Helper.DestroyIcon(hIcon);
        }
    }

    public void ExpandAndFocus()
    {
        CaptureExternalTarget(Win32Helper.GetForegroundWindow());
        if (!IsVisible) Show();
        ExpandDrawer();
        Activate();
    }

    private (double MinW, double MaxW) GetSafeWidthBounds(Rect wa)
    {
        double maxW = Math.Max(300, Math.Min(780, wa.Width - 24));
        double minW = Math.Min(400, maxW);
        return (minW, maxW);
    }

    private void ExpandDrawer()
    {
        _isExpanded = true;
        var wa = GetCurrentMonitorWorkAreaDip();
        var (minW, maxW) = GetSafeWidthBounds(wa);
        double w = Math.Clamp(_settings.DrawerWidth, minW, maxW);
        double h = Math.Max(360, Math.Min(860, wa.Height - 28));

        CollapsedPill.Visibility = Visibility.Collapsed;
        ExpandedDrawer.Visibility = Visibility.Visible;

        Width = w;
        Height = h;
        Top = wa.Top + (wa.Height - h) / 2.0;
        Left = _settings.DockRight ? (wa.Right - w) : wa.Left;
        UpdateDockSideVisuals();
    }

    private void CollapseDrawer()
    {
        _isExpanded = false;
        var wa = GetCurrentMonitorWorkAreaDip();

        ExpandedDrawer.Visibility = Visibility.Collapsed;
        CollapsedPill.Visibility = Visibility.Visible;

        Width = 54;   // 40px pill + 14px shadow padding
        Height = 160; // 138px pill + 22px shadow padding
        double ratio = Math.Clamp(_settings.PillTopRatio, 0.04, 0.86);
        Top = wa.Top + Math.Max(0, wa.Height - Height) * ratio;
        Left = _settings.DockRight ? (wa.Right - Width) : wa.Left;
        UpdateDockSideVisuals();
    }

    private void UpdateDockSideVisuals()
    {
        if (_settings.DockRight)
        {
            CollapsedPill.HorizontalAlignment = HorizontalAlignment.Right;
            CollapsedPill.Margin = new Thickness(12, 10, 0, 10);
            CollapsedPill.CornerRadius = new CornerRadius(10, 0, 0, 10);
            PillArrowText.Text = "‹";
            DockSideBtn.Content = "贴左";
            ExpandedDrawer.Margin = new Thickness(10, 8, 4, 8);
            LeftResizeThumb.Visibility = Visibility.Visible;
            RightResizeThumb.Visibility = Visibility.Collapsed;
        }
        else
        {
            CollapsedPill.HorizontalAlignment = HorizontalAlignment.Left;
            CollapsedPill.Margin = new Thickness(0, 10, 12, 10);
            CollapsedPill.CornerRadius = new CornerRadius(0, 10, 10, 0);
            PillArrowText.Text = "›";
            DockSideBtn.Content = "贴右";
            ExpandedDrawer.Margin = new Thickness(4, 8, 10, 8);
            LeftResizeThumb.Visibility = Visibility.Collapsed;
            RightResizeThumb.Visibility = Visibility.Visible;
        }
    }

    private void UpdatePinTopButtonUi()
    {
        PinTopBtn.Content = Topmost ? "已置顶" : "置顶";
        PinTopBtn.Foreground = Topmost ? BrushPinActive : (System.Windows.Media.Brush)FindResource("TextSecondary");
    }

    // ==================== Pill Click vs Vertical Drag ====================
    private void Pill_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        CaptureExternalTarget(Win32Helper.GetForegroundWindow());
        _pillMouseDown = true;
        _pillDragged = false;
        _pillDragStartScreen = PointToScreen(e.GetPosition(this));
        _pillInitialTop = Top;
        CollapsedPill.CaptureMouse();
    }

    private void Pill_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_pillMouseDown) return;
        var cur = PointToScreen(e.GetPosition(this));
        double dy = (cur.Y - _pillDragStartScreen.Y) / VisualTreeHelper.GetDpi(this).DpiScaleY;
        if (Math.Abs(dy) > 6) _pillDragged = true;
        if (_pillDragged)
        {
            var wa = GetCurrentMonitorWorkAreaDip();
            double minTop = wa.Top + 4;
            double maxTop = Math.Max(minTop, wa.Bottom - Height - 4);
            Top = Math.Clamp(_pillInitialTop + dy, minTop, maxTop);
        }
    }

    private void Pill_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pillMouseDown) return;
        _pillMouseDown = false;
        CollapsedPill.ReleaseMouseCapture();

        if (_pillDragged)
        {
            var wa = GetCurrentMonitorWorkAreaDip();
            _settings.PillTopRatio = Math.Clamp((Top - wa.Top) / Math.Max(1, wa.Height - Height), 0.04, 0.88);
            _store.SaveSettings(_settings);
        }
        else
        {
            ExpandDrawer();
            Activate();
        }
    }

    private void LeftResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!_isExpanded || !_settings.DockRight) return;
        var wa = GetCurrentMonitorWorkAreaDip();
        var (minW, maxW) = GetSafeWidthBounds(wa);
        double newWidth = Math.Clamp(Width - e.HorizontalChange, minW, maxW);
        Width = newWidth;
        Left = wa.Right - newWidth;
        _settings.DrawerWidth = newWidth;
    }

    private void RightResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!_isExpanded || _settings.DockRight) return;
        var wa = GetCurrentMonitorWorkAreaDip();
        var (minW, maxW) = GetSafeWidthBounds(wa);
        double newWidth = Math.Clamp(Width + e.HorizontalChange, minW, maxW);
        Width = newWidth;
        Left = wa.Left;
        _settings.DrawerWidth = newWidth;
    }

    private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
        => _store.SaveSettings(_settings);

    // ==================== Category & Filtering ====================
    private void BuildCategoryChips()
    {
        CategoryChipsPanel.Children.Clear();
        foreach (var cat in PromptCategories.All)
        {
            var btn = new Button
            {
                Content = cat,
                Tag = cat,
                Margin = new Thickness(0, 0, 6, 0),
                Padding = new Thickness(10, 5, 10, 5),
                FontSize = 11.5,
                Style = (Style)FindResource("PillBtn")
            };
            btn.Click += (_, _) =>
            {
                _activeCategory = cat;
                HighlightActiveCategoryChip();
                RefreshFilteredList();
            };
            CategoryChipsPanel.Children.Add(btn);
        }
        HighlightActiveCategoryChip();
    }

    private void HighlightActiveCategoryChip()
    {
        foreach (var child in CategoryChipsPanel.Children)
        {
            if (child is Button b && b.Tag is string cat)
            {
                bool active = cat == _activeCategory;
                b.Background = active
                    ? (System.Windows.Media.Brush)FindResource("BgChipActive")
                    : (System.Windows.Media.Brush)FindResource("BgChip");
                b.BorderBrush = active
                    ? (System.Windows.Media.Brush)FindResource("BorderAccent")
                    : (System.Windows.Media.Brush)FindResource("BorderSubtle");
                b.Foreground = active
                    ? System.Windows.Media.Brushes.White
                    : (System.Windows.Media.Brush)FindResource("TextSecondary");
            }
        }
    }

    private void RefreshFilteredList()
    {
        var q = (SearchBox?.Text ?? string.Empty).Trim();
        IEnumerable<PromptItem> list = _allPrompts;

        if (_activeCategory == "★ 置顶")
            list = list.Where(p => p.Pinned);
        else if (_activeCategory != "全部")
            list = list.Where(p => string.Equals(p.Category, _activeCategory, StringComparison.Ordinal));

        if (!string.IsNullOrWhiteSpace(q))
        {
            var terms = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            list = list.Where(p => terms.All(t =>
                p.Title.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                p.Summary.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                p.Content.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                p.Source.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                p.ModelHint.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                p.Tags.Any(tag => tag.Contains(t, StringComparison.OrdinalIgnoreCase))));
        }

        int sortMode = SortCombo?.SelectedIndex ?? 0;
        list = sortMode switch
        {
            1 => list.OrderByDescending(p => p.UseCount).ThenByDescending(p => p.Pinned),
            2 => list.OrderByDescending(p => p.UpdatedAt, StringComparer.Ordinal),
            _ => list.OrderByDescending(p => p.Pinned).ThenByDescending(p => p.UpdatedAt, StringComparer.Ordinal).ThenByDescending(p => p.UseCount)
        };

        var result = list.ToList();
        _visiblePrompts.Clear();
        foreach (var item in result) _visiblePrompts.Add(item);

        HeaderCountText.Text = $"{result.Count} / {_allPrompts.Count}";
        PillCountText.Text = _allPrompts.Count.ToString();
        EmptyStateText.Visibility = result.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ==================== Header & Toolbar Actions ====================
    private void PinTopBtn_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        _settings.AlwaysOnTop = Topmost;
        _store.SaveSettings(_settings);
        UpdatePinTopButtonUi();
    }

    private void DockSideBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.DockRight = !_settings.DockRight;
        _store.SaveSettings(_settings);
        if (_isExpanded) ExpandDrawer(); else CollapseDrawer();
    }

    private void CollapseBtn_Click(object sender, RoutedEventArgs e) => CollapseDrawer();

    private void HideToTrayBtn_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _trayIcon?.ShowBalloonTip(1800, "哈吉米提示词抽屉", $"已隐藏到系统托盘，单击托盘图标或使用 {_hotkeyLabel} 随时唤出。", Forms.ToolTipIcon.Info);
    }

    private void QuickPasteSaveBtn_Click(object sender, RoutedEventArgs e)
    {
        var clip = Win32Helper.TryGetClipboardText().Trim();
        if (string.IsNullOrWhiteSpace(clip))
        {
            SetStatus("剪贴板里目前没有文本，已打开新建窗口。", isWarn: true);
            OpenEditor(new PromptItem { Category = PromptCategories.InboxCategory, Source = "剪贴板粘入" }, isNew: true);
            return;
        }

        if (PromptClassifier.IsBareSocialLink(clip))
        {
            OpenSocialImport(clip);
            return;
        }

        var firstLine = clip.Split('\n')[0].Trim();
        var suggestedTitle = firstLine.Length > 28 ? firstLine[..28] + "…" : firstLine;
        var cls = PromptClassifier.Classify(suggestedTitle, clip);
        OpenEditor(new PromptItem
        {
            Title = suggestedTitle,
            Category = cls.Category,
            Source = "剪贴板秒存",
            Content = clip,
            ModelHint = "通用"
        }, isNew: true);
    }

    private void SocialImportBtn_Click(object sender, RoutedEventArgs e)
    {
        var clip = Win32Helper.TryGetClipboardText().Trim();
        OpenSocialImport(SocialExtractor.LooksLikeSocialLink(clip) ? clip : string.Empty);
    }

    private void ExtractCardLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is PromptItem item)
            OpenSocialImport(item.Content);
    }

    private void OpenSocialImport(string prefill)
    {
        var win = new SocialImportWindow(prefill, _settings.NodeExePath, _store.ScriptsDir) { Owner = this };
        if (win.ShowDialog() == true && win.CreatedPrompts.Count > 0)
        {
            if (AddAndPersistPrompts(win.CreatedPrompts, ensureVisible: true))
            {
                if (win.CreatedPrompts.Count == 1)
                {
                    var only = win.CreatedPrompts[0];
                    SetStatus($"🎬 已保存《{only.Title}》→「{only.Category}」");
                }
                else
                {
                    int catCount = win.CreatedPrompts.Select(p => p.Category).Distinct().Count();
                    SetStatus($"🎬 已拆分保存 {win.CreatedPrompts.Count} 张卡，自动归入 {catCount} 个分类");
                }
            }
            else
            {
                SetStatus("⚠️ 保存采集提示词失败（磁盘或锁异常），未修改当前列表", isWarn: true);
            }
        }
    }

    private void MobilePushBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_lanServer.IsRunning)
        {
            var firstIp = LanPushServer.GetCandidateLanIps().FirstOrDefault() ?? "127.0.0.1";
            _lanServer.Start(firstIp, _settings.LanPort);
        }
        var win = new MobilePushWindow(_lanServer, _settings, () =>
        {
            _feishuWatcher.SetEnabled(_settings.WatchFeishuInbox);
            _store.SaveSettings(_settings);
        }) { Owner = this };
        win.ShowDialog();
    }

    private void NewPromptBtn_Click(object sender, RoutedEventArgs e)
    {
        OpenEditor(new PromptItem { Category = "📥 抖音/B站与自建", Source = "自建" }, isNew: true);
    }

    private void OpenEditor(PromptItem item, bool isNew)
    {
        var win = new PromptEditorWindow(item.Clone(), isNew) { Owner = this };
        if (win.ShowDialog() == true && win.ResultItem is not null)
        {
            if (isNew)
            {
                if (AddAndPersistPrompt(win.ResultItem, ensureVisible: true))
                    SetStatus($"✓ 已新增提示词《{win.ResultItem.Title}》");
                else
                    SetStatus("⚠️ 新增提示词落盘失败（磁盘或锁异常），未修改当前列表", isWarn: true);
            }
            else
            {
                var idx = _allPrompts.FindIndex(p => p.Id == item.Id);
                if (idx >= 0)
                {
                    win.ResultItem.IsExpanded = item.IsExpanded;
                    win.ResultItem.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    var next = new List<PromptItem>(_allPrompts);
                    next[idx] = win.ResultItem;
                    if (_store.SavePrompts(next))
                    {
                        _allPrompts = next;
                        SyncComposeSelectionBadges();
                        RefreshFilteredList();
                        SetStatus($"✓ 已更新《{win.ResultItem.Title}》");
                    }
                    else
                    {
                        SetStatus("⚠️ 更新提示词落盘失败，已保留原内容", isWarn: true);
                    }
                }
            }
        }
    }

    private bool AddAndPersistPrompt(PromptItem item, bool ensureVisible)
        => AddAndPersistPrompts(new[] { item }, ensureVisible);

    private bool AddAndPersistPrompts(IReadOnlyList<PromptItem> items, bool ensureVisible)
    {
        if (items.Count == 0) return false;
        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var next = new List<PromptItem>(_allPrompts.Count + items.Count);
        foreach (var it in items)
        {
            it.UpdatedAt = stamp;
            next.Add(it);
        }
        next.AddRange(_allPrompts);

        if (!_store.SavePrompts(next))
            return false;

        _allPrompts = next;
        if (ensureVisible)
        {
            if (!string.IsNullOrWhiteSpace(SearchBox.Text)) SearchBox.Clear();
            var targetCategory = items.Count == 1 ? items[0].Category : "全部";
            if (_activeCategory != targetCategory && !(items.Count == 1 && _activeCategory == "全部"))
            {
                _activeCategory = targetCategory;
                HighlightActiveCategoryChip();
            }
        }
        RefreshFilteredList();
        if (ensureVisible) PromptScrollViewer.ScrollToTop();
        return true;
    }

    // ==================== Card Interactions ====================
    private void TogglePinCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is PromptItem item)
        {
            item.Pinned = !item.Pinned;
            if (_store.SavePrompts(_allPrompts))
            {
                RefreshFilteredList();
                SetStatus(item.Pinned ? $"★ 已置顶《{item.Title}》" : $"已取消置顶《{item.Title}》");
            }
            else
            {
                item.Pinned = !item.Pinned;
                SetStatus("⚠️ 置顶状态落盘失败，已回滚", isWarn: true);
            }
        }
    }

    private void ToggleExpandCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is PromptItem item)
            item.IsExpanded = !item.IsExpanded;
    }

    private async void CopyPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is PromptItem item)
            await CopyTextWithFeedbackAsync(item, item.Content, autoPaste: false);
    }

    private async void AutoPastePrompt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is PromptItem item)
            await CopyTextWithFeedbackAsync(item, item.Content, autoPaste: true);
    }

    private async void FillVarsPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is PromptItem item)
        {
            var win = new VariableFillWindow(item) { Owner = this };
            if (win.ShowDialog() == true && !string.IsNullOrWhiteSpace(win.RenderedText))
                await CopyTextWithFeedbackAsync(item, win.RenderedText, autoPaste: win.ShouldAutoPaste);
        }
    }

    private async Task CopyTextWithFeedbackAsync(PromptItem item, string textToCopy, bool autoPaste)
    {
        if (!Win32Helper.TrySetClipboardText(textToCopy))
        {
            SetStatus("剪贴板暂时被其他软件占用，请再点一次复制。", isWarn: true);
            return;
        }

        item.UseCount++;
        _store.SavePrompts(_allPrompts);

        int epoch = _copyEpoch.TryGetValue(item.Id, out var prev) ? prev + 1 : 1;
        _copyEpoch[item.Id] = epoch;
        item.CopyFeedback = "COPIED";

        if (autoPaste)
        {
            if (_settings.AutoCollapseAfterPaste) CollapseDrawer();
            var res = await Win32Helper.PasteToExternalWindowAsync(_lastExternalHwnd);
            if (res.Pasted)
                SetStatus($"🚀 已写入剪贴板并向目标窗口发送 Ctrl+V（如未粘上直接 Ctrl+V）");
            else
                SetStatus($"✓ 已复制《{item.Title}》：{res.Reason}", isWarn: true);
        }
        else
        {
            SetStatus($"✓ 已复制《{item.Title}》到剪贴板（{textToCopy.Length} 字）");
            if (_settings.AutoCollapseAfterCopy) CollapseDrawer();
        }

        await Task.Delay(1300);
        if (_copyEpoch.TryGetValue(item.Id, out var cur) && cur == epoch)
            item.CopyFeedback = string.Empty;
    }

    private void EditPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is PromptItem item) OpenEditor(item, isNew: false);
    }

    private void DeletePrompt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is PromptItem item)
        {
            item.IsConfirmingDelete = !item.IsConfirmingDelete;
        }
    }

    private void CancelDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is PromptItem item)
            item.IsConfirmingDelete = false;
    }

    private void ConfirmDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is PromptItem item)
        {
            item.IsConfirmingDelete = false;
            var next = _allPrompts.Where(p => p != item).ToList();
            if (_store.SavePrompts(next))
            {
                _allPrompts = next;
                SyncComposeSelectionBadges();
                UpdateComposeSelectionBarUi();
                RefreshFilteredList();
                SetStatus($"已删除《{item.Title}》");
            }
            else
            {
                SetStatus("⚠️ 删除提示词落盘失败，已保留原卡片", isWarn: true);
            }
        }
    }

    private void OpenSourceUrl_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is PromptItem item && !string.IsNullOrWhiteSpace(item.SourceUrl))
            Win32Helper.OpenUrl(item.SourceUrl);
    }

    // ==================== Playbook Compose & Persistent Next-Step Strip ====================
    public void OpenComposeWorkbenchFromCli() => OpenComposeWorkbench();

    private void ComposeModeBtn_Click(object sender, RoutedEventArgs e)
    {
        IsComposeSelectMode = !IsComposeSelectMode;
        ComposeSelectBar.Visibility = IsComposeSelectMode ? Visibility.Visible : Visibility.Collapsed;
        UpdateComposeSelectionBarUi();
        if (IsComposeSelectMode)
            SetStatus("⚡ 已进入多选连招模式：勾选 2–4 张卡片后点「打开排雷编排台」，或直接点开使用内置连招");
        else
            SetStatus($"已退出多选连招模式｜共 {_allPrompts.Count} 条提示词");
    }

    private void ExitComposeMode_Click(object sender, RoutedEventArgs e)
    {
        IsComposeSelectMode = false;
        ComposeSelectBar.Visibility = Visibility.Collapsed;
        SetStatus("已退出多选连招模式");
    }

    private void ClearComposeSelection_Click(object sender, RoutedEventArgs e)
    {
        _composeSelectedIds.Clear();
        SyncComposeSelectionBadges();
        UpdateComposeSelectionBarUi();
    }

    private void ToggleComposeCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not PromptItem item) return;
        int idx = _composeSelectedIds.FindIndex(id => id.Equals(item.Id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            _composeSelectedIds.RemoveAt(idx);
        }
        else
        {
            if (_composeSelectedIds.Count >= 6)
            {
                SetStatus("单次连招最多建议勾选 6 张卡片（过多易稀释注意力）", isWarn: true);
                return;
            }
            _composeSelectedIds.Add(item.Id);
        }
        SyncComposeSelectionBadges();
        UpdateComposeSelectionBarUi();
    }

    private void SyncComposeSelectionBadges()
    {
        var validIds = _allPrompts.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _composeSelectedIds.RemoveAll(id => !validIds.Contains(id));

        var orderMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _composeSelectedIds.Count; i++)
            orderMap[_composeSelectedIds[i]] = i + 1;

        foreach (var p in _allPrompts)
        {
            if (orderMap.TryGetValue(p.Id, out int ord))
            {
                p.IsSelectedForCompose = true;
                p.ComposeSelectOrder = ord;
            }
            else
            {
                p.IsSelectedForCompose = false;
                p.ComposeSelectOrder = 0;
            }
        }
    }

    private void UpdateComposeSelectionBarUi()
    {
        int count = _composeSelectedIds.Count;
        ComposeModeSummaryText.Text = count == 0
            ? "多选连招：点下方卡片选入（或直接打开用内置连招）"
            : $"多选连招：已按序选中 {count} 张卡";
        OpenComposeWorkbenchBtn.Content = count == 0
            ? "⚡ 打开连招编排台（内置 4 套高频连招）"
            : $"⚡ 对已选 {count} 张卡执行因果排雷与编排";
    }

    private void ComposeFromSingleCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is PromptItem item)
            OpenComposeWorkbench(new[] { item });
    }

    private void OpenComposeWorkbenchBtn_Click(object sender, RoutedEventArgs e)
    {
        var byId = _allPrompts.GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var selected = _composeSelectedIds
            .Where(id => byId.ContainsKey(id))
            .Select(id => byId[id])
            .ToList();
        OpenComposeWorkbench(selected);
    }

    private async void OpenComposeWorkbench(
        IEnumerable<PromptItem>? preselect = null,
        string? initialGoal = null,
        bool autoLoadDefaultWhenEmpty = true)
    {
        if (_queueStore.TryLoad(out var latest))
            _queuePayload = latest;

        var win = new PromptComposeWindow(
            preselect ?? Array.Empty<PromptItem>(),
            _allPrompts,
            _queuePayload,
            p =>
            {
                bool ok = _queueStore.Update(disk =>
                {
                    disk.Presets = p.Presets;
                }, out var saved);
                if (ok && saved is not null) _queuePayload = saved;
                return ok;
            },
            initialGoal,
            autoLoadDefaultWhenEmpty) { Owner = this };

        bool? accepted = win.ShowDialog();
        if (accepted != true || win.ResultRun is null || win.ResultRun.Steps.Count == 0)
            return;

        if (win.SavedStep1Card is not null)
        {
            if (AddAndPersistPrompt(win.SavedStep1Card, ensureVisible: false))
                SetStatus($"📥 已将合体 Step 1 另存为词库卡《{win.SavedStep1Card.Title}》");
        }

        string textToSend = win.LaunchText;
        bool autoPaste = win.ShouldAutoPaste;

        if (win.NeedsVariableFill)
        {
            var tempCard = new PromptItem { Title = $"{win.ResultRun.Name} · Step 1", Content = textToSend };
            var vWin = new VariableFillWindow(tempCard) { Owner = this };
            if (vWin.ShowDialog() != true || string.IsNullOrWhiteSpace(vWin.RenderedText))
                return;
            textToSend = vWin.RenderedText;
            autoPaste = vWin.ShouldAutoPaste;
        }

        // Clear multi-select state after successful launch
        _composeSelectedIds.Clear();
        SyncComposeSelectionBadges();
        UpdateComposeSelectionBarUi();
        IsComposeSelectMode = false;
        ComposeSelectBar.Visibility = Visibility.Collapsed;

        await ExecutePlaybookStepAsync(win.ResultRun, 0, textToSend, autoPaste);
    }

    private async Task ExecutePlaybookStepAsync(ActivePlaybookRun run, int stepIndex, string textToCopy, bool autoPaste)
    {
        if (stepIndex < 0 || stepIndex >= run.Steps.Count) return;
        if (!Win32Helper.TrySetClipboardText(textToCopy))
        {
            SetStatus("剪贴板暂时被其他软件占用，请再点一次执行连招。", isWarn: true);
            return;
        }

        var step = run.Steps[stepIndex];
        step.Completed = true;

        // Increment UseCount on all real prompt cards included in this step
        var idSet = step.PromptIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool touchedUseCount = false;
        foreach (var p in _allPrompts)
        {
            if (idSet.Contains(p.Id))
            {
                p.UseCount++;
                touchedUseCount = true;
            }
        }
        if (touchedUseCount) _store.SavePrompts(_allPrompts);

        bool finishedAll = run.NextPendingStep is null;
        var nextRun = finishedAll ? null : run;
        if (_queueStore.Update(disk => disk.ActiveRun = nextRun, out var savedPayload) && savedPayload is not null)
        {
            _queuePayload = savedPayload;
        }
        else
        {
            _queuePayload.ActiveRun = nextRun;
            SetStatus("⚠️ 接力进度写入 compose-queue.json 失败，重启后可能无法恢复", isWarn: true);
        }
        RefreshActivePlaybookBar();

        if (autoPaste)
        {
            if (_settings.AutoCollapseAfterPaste) CollapseDrawer();
            var res = await Win32Helper.PasteToExternalWindowAsync(_lastExternalHwnd);
            if (!res.Pasted)
            {
                SetStatus($"✓ 已复制 Step {stepIndex + 1}/{run.Steps.Count}《{step.Label}》：{res.Reason}", isWarn: true);
                return;
            }
        }
        else if (_settings.AutoCollapseAfterCopy)
        {
            CollapseDrawer();
        }

        if (finishedAll)
            SetStatus($"🎉 连招《{run.Name}》全部 {run.Steps.Count} 步已发完！");
        else
            SetStatus($"🚀 已{(autoPaste ? "粘贴" : "复制")} Step {stepIndex + 1}/{run.Steps.Count}《{step.Label}》，下一步已钉在顶部接力条");
    }

    private void RefreshActivePlaybookBar()
    {
        var run = _queuePayload?.ActiveRun;
        var next = run?.NextPendingStep;
        if (run is null || next is null)
        {
            ActivePlaybookBar.Visibility = Visibility.Collapsed;
            return;
        }

        ActivePlaybookBar.Visibility = Visibility.Visible;
        ActivePlaybookNameText.Text = $"▶ 连招：{run.Name}";
        ActivePlaybookProgressText.Text = $"{run.CompletedCount}/{run.Steps.Count}";
        ActivePlaybookNextTitleText.Text = $"Step {run.NextPendingIndex + 1}：{next.Label}";
        ActivePlaybookNextTitleText.ToolTip = string.IsNullOrWhiteSpace(next.Reason) ? next.Label : $"{next.Label}\n{next.Reason}";

        bool isAfterComplete = next.Bucket == StepBucketKind.AfterComplete;
        ActivePlaybookBucketText.Text = isAfterComplete ? "完工后再用" : "下一轮接力";
        ActivePlaybookBucketBadge.Background = isAfterComplete ? CreateFrozenBrush(23, 49, 36) : CreateFrozenBrush(42, 33, 59);
        ActivePlaybookBucketText.Foreground = isAfterComplete ? CreateFrozenBrush(129, 201, 149) : CreateFrozenBrush(215, 174, 251);

        var tempVars = new PromptItem { Content = next.MergedText }.ExtractVariables();
        PlaybookFillVarsBtn.Visibility = tempVars.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void PlaybookCopyNext_Click(object sender, RoutedEventArgs e)
        => await TriggerActivePlaybookNextAsync(autoPaste: false, fillVars: false);

    private async void PlaybookPasteNext_Click(object sender, RoutedEventArgs e)
        => await TriggerActivePlaybookNextAsync(autoPaste: true, fillVars: false);

    private async void PlaybookFillVarsNext_Click(object sender, RoutedEventArgs e)
        => await TriggerActivePlaybookNextAsync(autoPaste: false, fillVars: true);

    private async Task TriggerActivePlaybookNextAsync(bool autoPaste, bool fillVars)
    {
        var run = _queuePayload?.ActiveRun;
        if (run is null) return;
        int idx = run.NextPendingIndex;
        if (idx < 0)
        {
            RefreshActivePlaybookBar();
            return;
        }

        var step = run.Steps[idx];
        string text = step.MergedText;
        if (fillVars)
        {
            var tempCard = new PromptItem { Title = $"{run.Name} · Step {idx + 1}", Content = text };
            var vWin = new VariableFillWindow(tempCard) { Owner = this };
            if (vWin.ShowDialog() != true || string.IsNullOrWhiteSpace(vWin.RenderedText))
                return;
            text = vWin.RenderedText;
            autoPaste = vWin.ShouldAutoPaste;
        }

        await ExecutePlaybookStepAsync(run, idx, text, autoPaste);
    }

    private void ReopenActivePlaybook_Click(object sender, RoutedEventArgs e)
    {
        var run = _queuePayload?.ActiveRun;
        if (run is null)
        {
            OpenComposeWorkbench();
            return;
        }
        var byId = _allPrompts.GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var ids = run.Steps.SelectMany(s => s.PromptIds).Distinct(StringComparer.OrdinalIgnoreCase);
        var items = ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        if (items.Count == 0)
            SetStatus("⚠️ 原连招关联卡片已从词库移除，已打开空白编排台供重新选择", isWarn: true);
        OpenComposeWorkbench(items, initialGoal: run.Goal, autoLoadDefaultWhenEmpty: false);
    }

    private void ClearActivePlaybook_Click(object sender, RoutedEventArgs e)
    {
        if (_queueStore.Update(disk => disk.ActiveRun = null, out var saved) && saved is not null)
        {
            _queuePayload = saved;
            RefreshActivePlaybookBar();
            SetStatus("已结束当前连招接力条");
        }
        else
        {
            SetStatus("⚠️ 清除接力进度写入失败（队列文件暂忙），请稍后再试", isWarn: true);
        }
    }

    // ==================== Incoming Mobile & Feishu (awaited real confirmation) ====================
    private Task<MobilePushAck> HandleIncomingMobilePromptAsync(MobilePromptSubmission sub)
    {
        if (_cleanedUp || Dispatcher.HasShutdownStarted)
            return Task.FromResult(new MobilePushAck(false, false, "桌面程序正在关闭"));

        var tcs = new TaskCompletionSource<MobilePushAck>();
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                bool isLink = PromptClassifier.IsBareSocialLink(sub.Content);
                var resolvedCat = sub.Category;
                if (!isLink && (string.IsNullOrWhiteSpace(resolvedCat) || resolvedCat == PromptCategories.InboxCategory))
                    resolvedCat = PromptClassifier.Classify(sub.Title, sub.Content).Category;
                else if (string.IsNullOrWhiteSpace(resolvedCat))
                    resolvedCat = PromptCategories.InboxCategory;

                var item = new PromptItem
                {
                    Title = sub.Title,
                    Category = resolvedCat,
                    Source = sub.Source,
                    Content = sub.Content,
                    Summary = isLink
                        ? "手机传来的抖音/B站链接——点卡片上「🎬 提取」可拉取简介/热评"
                        : $"通过手机局域网快传收到（已归类至「{resolvedCat}」）",
                    ModelHint = "通用",
                    Tags = isLink ? new List<string> { "手机快传", "待提取链接" } : new List<string> { "手机快传" }
                };

                bool saved = AddAndPersistPrompt(item, ensureVisible: false);
                bool copied = false;
                if (saved && sub.CopyToClipboard && _settings.AutoCopyIncomingMobile)
                    copied = Win32Helper.TrySetClipboardText(sub.Content);

                string msg = !saved ? "电脑写入 prompts.json 失败" :
                             (sub.CopyToClipboard && _settings.AutoCopyIncomingMobile)
                                ? (copied ? "已存入电脑抽屉并写入剪贴板！" : "已存入电脑抽屉（剪贴板暂被占用，请在抽屉点复制）")
                                : "已存入电脑提示词抽屉！";

                SetStatus($"📱 收到手机传词《{item.Title}》：{msg}", isWarn: !saved || (sub.CopyToClipboard && !copied));
                if (saved)
                    _trayIcon?.ShowBalloonTip(2000, "收到手机提示词", $"《{item.Title}》{msg}", Forms.ToolTipIcon.Info);

                tcs.TrySetResult(new MobilePushAck(saved, copied, msg));
            }
            catch (Exception ex)
            {
                tcs.TrySetResult(new MobilePushAck(false, false, $"保存异常：{ex.Message}"));
            }
        });
        return tcs.Task;
    }

    private Task<bool> HandleIncomingFeishuPromptAsync(FeishuPromptEvent ev)
    {
        if (_cleanedUp || Dispatcher.HasShutdownStarted) return Task.FromResult(false);

        var tcs = new TaskCompletionSource<bool>();
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                bool isLink = PromptClassifier.IsBareSocialLink(ev.Content);
                var resolvedCat = isLink
                    ? PromptCategories.InboxCategory
                    : PromptClassifier.Classify(ev.Title, ev.Content).Category;
                var item = new PromptItem
                {
                    Title = ev.Title,
                    Category = resolvedCat,
                    Source = ev.Source,
                    Content = ev.Content,
                    Summary = isLink
                        ? "通过手机飞书 #提示词 同步收到链接——点卡片「🎬 提取」拉取正文"
                        : $"通过手机飞书 #提示词 同步收到（已归类至「{resolvedCat}」）",
                    ModelHint = "通用",
                    Tags = new List<string> { "飞书同步" }
                };
                bool saved = AddAndPersistPrompt(item, ensureVisible: false);
                if (saved)
                {
                    if (_settings.AutoCopyIncomingMobile)
                    {
                        bool copied = Win32Helper.TrySetClipboardText(ev.Content);
                        SetStatus(copied
                            ? $"📨 飞书同步《{item.Title}》→「{resolvedCat}」并进剪贴板"
                            : $"📨 飞书同步《{item.Title}》→「{resolvedCat}」（剪贴板暂被占用）", isWarn: !copied);
                    }
                    else
                    {
                        SetStatus($"📨 飞书同步《{item.Title}》→「{resolvedCat}」已入库");
                    }
                }
                else
                {
                    SetStatus($"⚠️ 飞书同步《{item.Title}》落盘失败，将在下轮重试", isWarn: true);
                }
                tcs.TrySetResult(saved);
            }
            catch
            {
                tcs.TrySetResult(false);
            }
        });
        return tcs.Task;
    }

    // ==================== Search, Footer & Lifecycle ====================
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var hasText = !string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearSearchBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        RefreshFilteredList();
    }

    private void ClearSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void SortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) RefreshFilteredList();
    }

    private void SettingsCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.AutoCollapseAfterPaste = AutoCollapsePasteCheck.IsChecked == true;
        _store.SaveSettings(_settings);
    }

    private void ExportMdBtn_Click(object sender, RoutedEventArgs e)
    {
        var path = _store.ExportMarkdown(_allPrompts);
        SetStatus($"📤 已导出 Markdown：{System.IO.Path.GetFileName(path)}");
        Win32Helper.OpenPathInExplorer(_store.BaseDir);
    }

    private void OpenDataDirBtn_Click(object sender, RoutedEventArgs e)
        => Win32Helper.OpenPathInExplorer(_store.DataDir);

    private void ReloadBtn_Click(object sender, RoutedEventArgs e)
    {
        var expandedIds = _allPrompts.Where(p => p.IsExpanded).Select(p => p.Id).ToHashSet();
        _allPrompts = _store.LoadPrompts();
        foreach (var p in _allPrompts)
            if (expandedIds.Contains(p.Id)) p.IsExpanded = true;
        if (_queueStore.TryLoad(out var reloadedQueue))
            _queuePayload = reloadedQueue;
        SyncComposeSelectionBadges();
        UpdateComposeSelectionBarUi();
        RefreshActivePlaybookBar();
        RefreshFilteredList();
        SetStatus($"🔄 已重新载入 {_allPrompts.Count} 条提示词");
    }

    private void SetStatus(string msg, bool isWarn = false)
    {
        StatusText.Text = msg;
        StatusText.Foreground = isWarn ? BrushWarn : BrushOk;
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_forceClosing)
        {
            e.Cancel = true;
            CollapseDrawer();
            return;
        }
        CleanupResources();
    }

    private void QuitApp()
    {
        _forceClosing = true;
        CleanupResources();
        Application.Current.Shutdown();
    }

    private void CleanupResources()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;

        _store.ExternalDataChanged -= OnExternalDataChanged;
        _lanServer.OnPromptReceivedAsync = null;
        _feishuWatcher.OnPromptCapturedAsync = null;

        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero) Win32Helper.UnregisterHotKey(handle, HotkeyId);
        _hwndSource?.RemoveHook(WndProc);

        _lanServer.Dispose();
        _feishuWatcher.Dispose();
        _queueStore.Dispose();
        _store.Dispose();

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _trayMenu?.Dispose();
        _trayMenu = null;
        _trayIconObj?.Dispose();
        _trayIconObj = null;
    }
}
