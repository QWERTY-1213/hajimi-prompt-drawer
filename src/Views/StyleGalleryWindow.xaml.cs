using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using PromptDrawer.Services;

namespace PromptDrawer.Views;

public partial class StyleGalleryWindow : Window
{
    private const string CopyFullDefaultLabel = "📋 复制所选流派";
    private const string CopyNumbersDefaultLabel = "仅复制编号";

    private static readonly SolidColorBrush CardBdIdle = CreateFrozenBrush(45, 47, 51);
    private static readonly SolidColorBrush CardBdSelected = CreateFrozenBrush(138, 180, 248);
    private static readonly SolidColorBrush ChipIdleBg = CreateFrozenBrush(35, 37, 40);
    private static readonly SolidColorBrush ChipActiveBg = CreateFrozenBrush(26, 50, 75);
    private static readonly SolidColorBrush TextPrimaryBrush = CreateFrozenBrush(227, 227, 227);
    private static readonly SolidColorBrush TextSecondaryBrush = CreateFrozenBrush(154, 160, 166);
    private static readonly SolidColorBrush TextMutedBrush = CreateFrozenBrush(116, 119, 117);
    private static readonly SolidColorBrush AccentSandBrush = CreateFrozenBrush(168, 199, 250);
    private static readonly SolidColorBrush AccentGreenBrush = CreateFrozenBrush(129, 201, 149);
    private static readonly SolidColorBrush AccentWarnBrush = CreateFrozenBrush(253, 214, 99);
    private static readonly SolidColorBrush TextOnAccentBrush = CreateFrozenBrush(6, 46, 111);
    private static readonly SolidColorBrush BadgeSelectedBg = CreateFrozenBrush(29, 54, 87);
    private static readonly SolidColorBrush BadgeIdleBg = CreateFrozenBrush(22, 23, 25);

    private readonly StyleGalleryAssets _assets;
    private readonly bool _pickMode;
    private readonly HashSet<int> _selectedNumbers = new();
    private readonly Dictionary<int, CardVisualRefs> _cardVisuals = new();
    private readonly CancellationTokenSource _loadCts = new();

    private BitmapImage? _sheet1Bitmap;
    private BitmapImage? _sheet2Bitmap;
    private IInputElement? _focusBeforeZoom;
    private IntPtr _lastMonitorHandle = IntPtr.Zero;
    private string _zoomedFilePath = string.Empty;
    private int _copyFeedbackEpoch;
    private bool _isClosed;
    private bool _isClamping;
    private bool _suppressToggleSync;

    public int ActiveTab { get; private set; } = 1; // 1 = group 1, 2 = group 2, 0 = all
    public string SelectedStyleText { get; private set; } = string.Empty;

    private sealed record CardVisualRefs(
        ToggleButton Toggle,
        Border NumberBadge,
        TextBlock NumberText,
        Border SelectedPill);

    public StyleGalleryWindow(
        string? baseDir = null,
        bool pickMode = false,
        int initialGroup = 1,
        string? initialSelectionText = null,
        string? slotLabel = null)
    {
        InitializeComponent();

        _pickMode = pickMode;
        _assets = StyleGalleryCatalog.ResolveAssets(baseDir);

        if (_pickMode)
        {
            Title = string.IsNullOrWhiteSpace(slotLabel) ? "看图选择美化流派" : $"看图选择流派 · {slotLabel}";
            HeaderTitleText.Text = string.IsNullOrWhiteSpace(slotLabel)
                ? "🎨 看图选流派（单选或组合填回槽位）"
                : $"🎨 为「{slotLabel}」看图选流派";
            HeaderSubtitleText.Text = "点选（或 Tab + 空格）1–8 流派卡支持单选/组合（如 2+3），双击卡片可秒填；点击样板图可放大原图。";
            ConfirmPickBtn.Visibility = Visibility.Visible;
            CopyFullBtn.Visibility = Visibility.Collapsed;
            CopyNumbersBtn.Visibility = Visibility.Collapsed;
            CloseBtn.Content = "取消";
        }

        foreach (var n in StyleGalleryCatalog.ParseSelectedNumbers(initialSelectionText))
            _selectedNumbers.Add(n);

        BuildStyleCards();

        int startTab = initialGroup is 0 or 1 or 2 ? initialGroup : 1;
        if (_selectedNumbers.Count > 0 && initialGroup == 1 && _selectedNumbers.Min() >= 5)
            startTab = 2;
        SwitchViewTab(startTab);
        RefreshSelectionVisuals();

        SourceInitialized += (_, _) => Win32Helper.ApplyDarkTitleBar(this);
        Loaded += OnWindowLoaded;
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        DpiChanged += (_, _) => ReclampOnMonitorOrDpiChange(force: true);
        LocationChanged += (_, _) => ReclampOnMonitorOrDpiChange(force: false);
        Closed += (_, _) =>
        {
            _isClosed = true;
            try { _loadCts.Cancel(); } catch { }
            _loadCts.Dispose();
        };

        _ = LoadSheetsAsync(_loadCts.Token);
    }

    public void FocusGroup(int group)
    {
        SwitchViewTab(group is 0 or 1 or 2 ? group : 1);
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        _isClamping = true;
        try
        {
            Win32Helper.ClampWindowOnMonitor(this, Width, Height, center: true);
            _lastMonitorHandle = Win32Helper.GetWindowMonitorHandle(this);
        }
        finally
        {
            _isClamping = false;
        }
        ApplyResponsiveLayout();
    }

    private void ReclampOnMonitorOrDpiChange(bool force)
    {
        if (!IsLoaded || _isClosed || _isClamping || WindowState != WindowState.Normal) return;
        var mon = Win32Helper.GetWindowMonitorHandle(this);
        if (!force && mon == _lastMonitorHandle) return;

        _isClamping = true;
        try
        {
            _lastMonitorHandle = mon;
            Win32Helper.ClampWindowOnMonitor(this, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height, center: false);
        }
        finally
        {
            _isClamping = false;
        }
        ApplyResponsiveLayout();
    }

    private void ApplyResponsiveLayout()
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        bool compact = w < 720;

        if (compact)
        {
            HeaderTabsCol.Width = new GridLength(0);
            Grid.SetRow(HeaderTabsPanel, 1);
            Grid.SetColumn(HeaderTabsPanel, 0);
            HeaderTabsPanel.HorizontalAlignment = HorizontalAlignment.Left;
            HeaderTabsPanel.Margin = new Thickness(0, 6, 0, 0);

            FooterActionsCol.Width = new GridLength(0);
            Grid.SetRow(FooterActionsPanel, 1);
            Grid.SetColumn(FooterActionsPanel, 0);
            FooterActionsPanel.HorizontalAlignment = HorizontalAlignment.Right;
            FooterActionsPanel.Margin = new Thickness(0, 6, 0, 0);

            Group1CardsGrid.Columns = w < 540 ? 1 : 2;
            Group2CardsGrid.Columns = w < 540 ? 1 : 2;
        }
        else
        {
            HeaderTabsCol.Width = GridLength.Auto;
            Grid.SetRow(HeaderTabsPanel, 0);
            Grid.SetColumn(HeaderTabsPanel, 1);
            HeaderTabsPanel.HorizontalAlignment = HorizontalAlignment.Right;
            HeaderTabsPanel.Margin = new Thickness(12, 0, 0, 0);

            FooterActionsCol.Width = GridLength.Auto;
            Grid.SetRow(FooterActionsPanel, 0);
            Grid.SetColumn(FooterActionsPanel, 1);
            FooterActionsPanel.HorizontalAlignment = HorizontalAlignment.Right;
            FooterActionsPanel.Margin = new Thickness(12, 0, 0, 0);

            Group1CardsGrid.Columns = 2;
            Group2CardsGrid.Columns = 2;
        }
    }

    private async Task LoadSheetsAsync(CancellationToken ct)
    {
        try
        {
            var (ok1, bmp1, err1, ok2, bmp2, err2) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                bool r1 = StyleGalleryCatalog.TryLoadBitmap(_assets.Sheet1Path, out var b1, out var e1);
                ct.ThrowIfCancellationRequested();
                bool r2 = StyleGalleryCatalog.TryLoadBitmap(_assets.Sheet2Path, out var b2, out var e2);
                return (r1, b1, e1, r2, b2, e2);
            }, ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested || _isClosed) return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (_isClosed) return;
                ApplySheetState(1, ok1, bmp1, err1);
                ApplySheetState(2, ok2, bmp2, err2);
            });
        }
        catch (OperationCanceledException)
        {
            // Window closed while decoding sheets
        }
    }

    private void ApplySheetState(int group, bool ok, BitmapImage? bmp, string err)
    {
        if (group == 1)
        {
            _sheet1Bitmap = ok ? bmp : null;
            if (ok && bmp is not null)
            {
                Sheet1Image.Source = bmp;
                Sheet1Image.Visibility = Visibility.Visible;
                Sheet1MissingBox.Visibility = Visibility.Collapsed;
                Sheet1ZoomBadge.Visibility = Visibility.Visible;
                Sheet1Frame.Cursor = Cursors.Hand;
                Sheet1Frame.ToolTip = "点击放大查看 1–4 实景样板图";
                ZoomSheet1Btn.IsEnabled = true;
            }
            else
            {
                Sheet1Image.Source = null;
                Sheet1Image.Visibility = Visibility.Collapsed;
                Sheet1ZoomBadge.Visibility = Visibility.Collapsed;
                Sheet1MissingBox.Visibility = Visibility.Visible;
                Sheet1MissingText.Text = $"{err}\n预期路径：docs/assets/style-sheet-1-interface.png";
                Sheet1MissingText.Foreground = AccentWarnBrush;
                Sheet1Frame.Cursor = Cursors.Arrow;
                Sheet1Frame.ToolTip = err;
                ZoomSheet1Btn.IsEnabled = false;
            }
        }
        else
        {
            _sheet2Bitmap = ok ? bmp : null;
            if (ok && bmp is not null)
            {
                Sheet2Image.Source = bmp;
                Sheet2Image.Visibility = Visibility.Visible;
                Sheet2MissingBox.Visibility = Visibility.Collapsed;
                Sheet2ZoomBadge.Visibility = Visibility.Visible;
                Sheet2Frame.Cursor = Cursors.Hand;
                Sheet2Frame.ToolTip = "点击放大查看 5–8 实景样板图";
                ZoomSheet2Btn.IsEnabled = true;
            }
            else
            {
                Sheet2Image.Source = null;
                Sheet2Image.Visibility = Visibility.Collapsed;
                Sheet2ZoomBadge.Visibility = Visibility.Collapsed;
                Sheet2MissingBox.Visibility = Visibility.Visible;
                Sheet2MissingText.Text = $"{err}\n预期路径：docs/assets/style-sheet-2-multimedia.jpg";
                Sheet2MissingText.Foreground = AccentWarnBrush;
                Sheet2Frame.Cursor = Cursors.Arrow;
                Sheet2Frame.ToolTip = err;
                ZoomSheet2Btn.IsEnabled = false;
            }
        }
    }

    private void BuildStyleCards()
    {
        Group1CardsGrid.Children.Clear();
        Group2CardsGrid.Children.Clear();
        _cardVisuals.Clear();

        foreach (var entry in StyleGalleryCatalog.Entries)
        {
            var card = CreateStyleCard(entry);
            if (entry.SheetGroup == 1)
                Group1CardsGrid.Children.Add(card);
            else
                Group2CardsGrid.Children.Add(card);
        }
    }

    private ToggleButton CreateStyleCard(DesignStyleEntry entry)
    {
        var swatchBrush = TryParseHexBrush(entry.SwatchHex) ?? AccentSandBrush;

        var selectedPill = new Border
        {
            Background = BadgeSelectedBg,
            BorderBrush = CardBdSelected,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 1, 6, 1),
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "✓ 已选",
                Foreground = AccentSandBrush,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold
            }
        };

        var numText = new TextBlock
        {
            Text = entry.Number.ToString(),
            Foreground = AccentSandBrush,
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            FontFamily = new FontFamily("Consolas"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var numBadge = new Border
        {
            Width = 21,
            Height = 21,
            CornerRadius = new CornerRadius(6),
            Background = BadgeIdleBg,
            BorderBrush = CardBdIdle,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = numText
        };

        var swatchDot = new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = swatchBrush,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var titleStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleStack.Children.Add(numBadge);
        titleStack.Children.Add(swatchDot);
        titleStack.Children.Add(new TextBlock
        {
            Text = entry.ChineseName,
            Foreground = TextPrimaryBrush,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var headerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
        DockPanel.SetDock(selectedPill, Dock.Right);
        headerRow.Children.Add(selectedPill);
        headerRow.Children.Add(titleStack);

        var body = new StackPanel();
        body.Children.Add(headerRow);

        body.Children.Add(new TextBlock
        {
            Text = $"{entry.EnglishName} · 参考：{entry.Reference}",
            Foreground = TextMutedBrush,
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(28, 0, 0, 4)
        });

        body.Children.Add(new TextBlock
        {
            Text = entry.OneLineCue,
            Foreground = TextPrimaryBrush,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 16,
            Margin = new Thickness(0, 0, 0, 3)
        });

        body.Children.Add(new TextBlock
        {
            Text = $"适用：{entry.BestFor}",
            Foreground = TextSecondaryBrush,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 15.5
        });

        var toggle = new ToggleButton
        {
            Style = (Style)FindResource("StyleCardToggleStyle"),
            Content = body,
            Focusable = true,
            IsChecked = _selectedNumbers.Contains(entry.Number),
            ToolTip = _pickMode
                ? $"单击（或空格）选中/取消流派 {entry.Number}；双击直接填入"
                : $"单击（或空格）选中/取消流派 {entry.Number}（支持多选组合复制）"
        };
        AutomationProperties.SetName(toggle, $"流派 {entry.Number}：{entry.ChineseName}（{entry.EnglishName}）");

        toggle.Click += (_, _) =>
        {
            if (_suppressToggleSync) return;
            if (toggle.IsChecked == true)
                _selectedNumbers.Add(entry.Number);
            else
                _selectedNumbers.Remove(entry.Number);
            RefreshSelectionVisuals();
        };

        toggle.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount >= 2)
            {
                // Intercept the second press before ToggleButton's click cycle fires so release never toggles back off
                _selectedNumbers.Add(entry.Number);
                RefreshSelectionVisuals();
                if (_pickMode) ConfirmPick();
                e.Handled = true;
            }
        };

        _cardVisuals[entry.Number] = new CardVisualRefs(toggle, numBadge, numText, selectedPill);
        return toggle;
    }

    private void RefreshSelectionVisuals()
    {
        _suppressToggleSync = true;
        try
        {
            foreach (var (num, refs) in _cardVisuals)
            {
                bool selected = _selectedNumbers.Contains(num);
                refs.Toggle.IsChecked = selected;
                refs.NumberBadge.Background = selected ? CardBdSelected : BadgeIdleBg;
                refs.NumberBadge.BorderBrush = selected ? CardBdSelected : CardBdIdle;
                refs.NumberText.Foreground = selected ? TextOnAccentBrush : AccentSandBrush;
                refs.SelectedPill.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        finally
        {
            _suppressToggleSync = false;
        }

        bool hasSelection = _selectedNumbers.Count > 0;
        ClearSelectionBtn.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;

        if (hasSelection)
        {
            var full = StyleGalleryCatalog.FormatSelectionValue(_selectedNumbers);
            SelectionSummaryText.Text = $"已选：{full}";
            SelectionSummaryText.Foreground = AccentSandBrush;
        }
        else
        {
            SelectionSummaryText.Text = _pickMode
                ? "请点选（或 Tab + 空格）1–8 流派卡，支持单选/组合（如 2+3）；双击秒填"
                : "点选上方 1–8 卡片即可选中流派编号（支持多选组合如 2+3）";
            SelectionSummaryText.Foreground = TextSecondaryBrush;
        }

        CopyFullBtn.IsEnabled = hasSelection;
        CopyNumbersBtn.IsEnabled = hasSelection;
        ConfirmPickBtn.IsEnabled = hasSelection;
    }

    private void SwitchViewTab(int tab)
    {
        ActiveTab = tab;
        Group1Section.Visibility = (tab == 1 || tab == 0) ? Visibility.Visible : Visibility.Collapsed;
        Group2Section.Visibility = (tab == 2 || tab == 0) ? Visibility.Visible : Visibility.Collapsed;

        double maxImgH = tab == 0 ? 290 : 330;
        Sheet1Image.MaxHeight = maxImgH;
        Sheet2Image.MaxHeight = maxImgH;

        StyleTabButton(TabGroup1Btn, tab == 1);
        StyleTabButton(TabGroup2Btn, tab == 2);
        StyleTabButton(TabAllBtn, tab == 0);
        ContentScrollViewer.ScrollToTop();
    }

    private void StyleTabButton(Button btn, bool active)
    {
        btn.Background = active
            ? TryFindResource("BgChipActive") as Brush ?? ChipActiveBg
            : TryFindResource("BgChip") as Brush ?? ChipIdleBg;
        btn.BorderBrush = active
            ? TryFindResource("BorderAccent") as Brush ?? CardBdSelected
            : TryFindResource("BorderSubtle") as Brush ?? CardBdIdle;
        btn.Foreground = active
            ? Brushes.White
            : TryFindResource("TextSecondary") as Brush ?? TextSecondaryBrush;
        btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void TabGroup1Btn_Click(object sender, RoutedEventArgs e) => SwitchViewTab(1);
    private void TabGroup2Btn_Click(object sender, RoutedEventArgs e) => SwitchViewTab(2);
    private void TabAllBtn_Click(object sender, RoutedEventArgs e) => SwitchViewTab(0);

    private void Sheet1Image_Click(object sender, MouseButtonEventArgs e) => OpenZoomOverlay(1);
    private void Sheet2Image_Click(object sender, MouseButtonEventArgs e) => OpenZoomOverlay(2);
    private void ZoomSheet1Btn_Click(object sender, RoutedEventArgs e) => OpenZoomOverlay(1);
    private void ZoomSheet2Btn_Click(object sender, RoutedEventArgs e) => OpenZoomOverlay(2);

    private void OpenZoomOverlay(int sheetGroup)
    {
        var bmp = sheetGroup == 1 ? _sheet1Bitmap : _sheet2Bitmap;
        var path = sheetGroup == 1 ? _assets.Sheet1Path : _assets.Sheet2Path;
        if (bmp is null) return;

        _focusBeforeZoom = Keyboard.FocusedElement;
        _zoomedFilePath = path;
        ZoomImage.Source = bmp;
        ZoomTitleText.Text = sheetGroup == 1
            ? "1–4 网页、软件界面与文档 4 大流派实景图"
            : "5–8 效率程序、海报、视频与 3D 4 大流派实景图";
        MainContentGrid.IsEnabled = false;
        ZoomOverlay.Visibility = Visibility.Visible;
        ZoomCloseBtn.Focus();
    }

    private void CloseZoomOverlay()
    {
        ZoomOverlay.Visibility = Visibility.Collapsed;
        ZoomImage.Source = null;
        MainContentGrid.IsEnabled = true;

        if (_focusBeforeZoom is UIElement el && el.IsVisible && el.Focusable)
            Keyboard.Focus(el);
        _focusBeforeZoom = null;
    }

    private void CloseZoomOverlayBtn_Click(object sender, RoutedEventArgs e) => CloseZoomOverlay();

    private void ZoomOverlayBackdrop_Click(object sender, MouseButtonEventArgs e)
    {
        CloseZoomOverlay();
    }

    private void ZoomImageContainer_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void OpenZoomedExternalBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_zoomedFilePath))
            Win32Helper.OpenSafeLocalFile(_zoomedFilePath);
    }

    private void OpenDocsDirBtn_Click(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(_assets.DocsDir))
            Win32Helper.OpenPathInExplorer(_assets.DocsDir);
        else
            Win32Helper.OpenPathInExplorer(_assets.BaseDir);
    }

    private void ClearSelectionBtn_Click(object sender, RoutedEventArgs e)
    {
        _selectedNumbers.Clear();
        RefreshSelectionVisuals();
    }

    private async void CopyFullBtn_Click(object sender, RoutedEventArgs e)
    {
        var text = StyleGalleryCatalog.FormatSelectionValue(_selectedNumbers);
        await CopyWithInlineFeedbackAsync(text, CopyFullBtn);
    }

    private async void CopyNumbersBtn_Click(object sender, RoutedEventArgs e)
    {
        var text = StyleGalleryCatalog.FormatNumbersOnly(_selectedNumbers);
        await CopyWithInlineFeedbackAsync(text, CopyNumbersBtn);
    }

    private async Task CopyWithInlineFeedbackAsync(string text, Button triggerBtn)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        // Always advance epoch before attempting copy so any prior success timer cannot overwrite a newer failure
        int epoch = ++_copyFeedbackEpoch;
        CopyFullBtn.Content = CopyFullDefaultLabel;
        CopyNumbersBtn.Content = CopyNumbersDefaultLabel;

        if (!Win32Helper.TrySetClipboardText(text))
        {
            SelectionSummaryText.Text = "⚠ 剪贴板暂时被其他软件占用，请再点一次复制。";
            SelectionSummaryText.Foreground = AccentWarnBrush;
            return;
        }

        triggerBtn.Content = "✓ 已复制";
        SelectionSummaryText.Text = $"✓ 已复制：{text}";
        SelectionSummaryText.Foreground = AccentGreenBrush;

        await Task.Delay(1300);
        if (_isClosed || !IsLoaded) return;
        if (_copyFeedbackEpoch == epoch)
        {
            CopyFullBtn.Content = CopyFullDefaultLabel;
            CopyNumbersBtn.Content = CopyNumbersDefaultLabel;
            RefreshSelectionVisuals();
        }
    }

    private void ConfirmPickBtn_Click(object sender, RoutedEventArgs e) => ConfirmPick();

    private void ConfirmPick()
    {
        var value = StyleGalleryCatalog.FormatSelectionValue(_selectedNumbers);
        if (string.IsNullOrWhiteSpace(value)) return;
        SelectedStyleText = value;
        DialogResult = true;
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ZoomOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                CloseZoomOverlay();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
            {
                // Block pick confirmation while lightbox overlay is active
                e.Handled = true;
            }
            return;
        }

        // Ctrl+Enter confirms pick quickly for keyboard users
        if (_pickMode && e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && _selectedNumbers.Count > 0)
        {
            ConfirmPick();
            e.Handled = true;
        }
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static SolidColorBrush? TryParseHexBrush(string hex)
    {
        try
        {
            if (ColorConverter.ConvertFromString(hex) is Color c)
            {
                var br = new SolidColorBrush(c);
                br.Freeze();
                return br;
            }
        }
        catch { /* fallback */ }
        return null;
    }
}
