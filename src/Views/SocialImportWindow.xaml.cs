using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using PromptDrawer.Models;
using PromptDrawer.Services;
using Forms = System.Windows.Forms;

namespace PromptDrawer.Views;

public partial class SocialImportWindow : Window
{
    private readonly string _nodeExe;
    private readonly string _scriptsDir;
    private readonly DispatcherTimer _reclassifyTimer;
    private CancellationTokenSource? _extractCts;
    private SocialExtractResult? _lastResult;
    private MultiPromptSplitResult? _lastSplit;
    private bool _isUpdatingUi;
    private bool _userPickedCategory;
    private bool _userToggledSplit;
    private bool _pendingReclassify;

    public IReadOnlyList<PromptItem> CreatedPrompts { get; private set; } = Array.Empty<PromptItem>();
    public PromptItem? CreatedPrompt => CreatedPrompts.Count > 0 ? CreatedPrompts[0] : null;

    public SocialImportWindow(string prefill, string nodeExe, string scriptsDir)
    {
        InitializeComponent();
        _nodeExe = nodeExe;
        _scriptsDir = scriptsDir;

        _reclassifyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(130) };
        _reclassifyTimer.Tick += (_, _) =>
        {
            _reclassifyTimer.Stop();
            _pendingReclassify = false;
            if (IsLoaded) RefreshClassificationAndSplitUi();
        };

        _isUpdatingUi = true;
        foreach (var cat in PromptCategories.Editable) CategoryCombo.Items.Add(cat);
        CategoryCombo.SelectedItem = PromptCategories.InboxCategory;
        _isUpdatingUi = false;

        Loaded += (_, _) => ClampToWorkArea();
        Closing += (_, _) =>
        {
            _reclassifyTimer.Stop();
            try { _extractCts?.Cancel(); } catch { }
            _extractCts?.Dispose();
            _extractCts = null;
        };

        if (!string.IsNullOrWhiteSpace(prefill))
        {
            LinkInputBox.Text = prefill;
            Loaded += async (_, _) => await RunExtractAsync();
        }
        else
        {
            Loaded += (_, _) => LinkInputBox.Focus();
        }
    }

    private void ClampToWorkArea()
    {
        Rect wa = SystemParameters.WorkArea;
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            var source = PresentationSource.FromVisual(this);
            if (handle != IntPtr.Zero && source?.CompositionTarget is not null)
            {
                var screen = Forms.Screen.FromHandle(handle);
                var waPx = screen.WorkingArea;
                var m = source.CompositionTarget.TransformFromDevice;
                wa = new Rect(m.Transform(new Point(waPx.Left, waPx.Top)), m.Transform(new Point(waPx.Right, waPx.Bottom)));
            }
        }
        catch { /* fallback to primary work area */ }

        if (wa.Width > 300 && Width > wa.Width - 40) Width = Math.Max(MinWidth, wa.Width - 40);
        if (wa.Height > 300 && Height > wa.Height - 40) Height = Math.Max(MinHeight, wa.Height - 40);
        if (Top + Height > wa.Bottom) Top = Math.Max(wa.Top + 10, wa.Bottom - Height - 10);
        if (Left + Width > wa.Right) Left = Math.Max(wa.Left + 10, wa.Right - Width - 10);
        if (Top < wa.Top) Top = wa.Top + 10;
        if (Left < wa.Left) Left = wa.Left + 10;
    }

    private void PasteLinkBtn_Click(object sender, RoutedEventArgs e)
    {
        var clip = Win32Helper.TryGetClipboardText().Trim();
        if (!string.IsNullOrWhiteSpace(clip)) LinkInputBox.Text = clip;
    }

    private async void ExtractBtn_Click(object sender, RoutedEventArgs e) => await RunExtractAsync();

    private async Task RunExtractAsync()
    {
        var raw = LinkInputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            ExtractStatusText.Text = "请先粘贴 B站链接 / BV号 或 抖音分享口令。";
            return;
        }

        // Reset stale state from previous extraction so metadata never bleeds across items
        _reclassifyTimer.Stop();
        _pendingReclassify = false;
        try { _extractCts?.Cancel(); } catch { }
        _extractCts?.Dispose();
        _extractCts = new CancellationTokenSource();
        _lastResult = null;
        _lastSplit = null;
        _userPickedCategory = false;
        _userToggledSplit = false;

        _isUpdatingUi = true;
        CandidateCombo.Items.Clear();
        TitleBox.Clear();
        ResultContentBox.Clear();
        CategoryCombo.SelectedItem = PromptCategories.InboxCategory;
        CategoryCombo.IsEnabled = true;
        CategoryCombo.ToolTip = null;
        SplitMultiCheck.IsChecked = false;
        SplitMultiCheck.Visibility = Visibility.Collapsed;
        SplitMultiCheckText.Text = string.Empty;
        AutoClassifyHintText.Text = "提取后自动按内容归类";
        _isUpdatingUi = false;

        ExtractBtn.IsEnabled = false;
        ExtractStatusText.Text = "⏳ 正在联网提取简介与高赞/置顶评论…";

        var res = await SocialExtractor.ExtractAsync(raw, _nodeExe, _scriptsDir, _extractCts.Token);
        if (!IsLoaded) return;

        ExtractBtn.IsEnabled = true;

        if (!res.Ok)
        {
            ExtractStatusText.Text = $"⚠️ 提取受限：{res.Error}";
            if (!string.IsNullOrWhiteSpace(res.ExtractedText))
            {
                _isUpdatingUi = true;
                ResultContentBox.Text = res.ExtractedText;
                _isUpdatingUi = false;
                RefreshClassificationAndSplitUi();
            }
            return;
        }

        _lastResult = res;
        _isUpdatingUi = true;
        TitleBox.Text = string.IsNullOrWhiteSpace(res.Title) ? $"{res.Platform} 采集提示词" : res.Title;
        foreach (var c in res.Candidates) CandidateCombo.Items.Add(c.Label);
        if (CandidateCombo.Items.Count > 0)
        {
            CandidateCombo.SelectedIndex = 0;
            ResultContentBox.Text = res.Candidates[0].Text;
        }
        else
        {
            ResultContentBox.Text = res.ExtractedText;
        }
        _isUpdatingUi = false;

        RefreshClassificationAndSplitUi();

        ExtractStatusText.Text = string.IsNullOrWhiteSpace(res.Warning)
            ? $"✓ 已从 {res.Platform}（UP/作者：{res.Author}）提取到 {res.Candidates.Count} 段候选文本"
            : $"✓ 已提取（提示：{res.Warning}）";
    }

    private void CandidateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || _lastResult is null) return;
        int idx = CandidateCombo.SelectedIndex;
        if (idx >= 0 && idx < _lastResult.Candidates.Count)
        {
            _reclassifyTimer.Stop();
            _pendingReclassify = false;
            _userPickedCategory = false;
            _userToggledSplit = false;
            _isUpdatingUi = true;
            ResultContentBox.Text = _lastResult.Candidates[idx].Text;
            _isUpdatingUi = false;
            RefreshClassificationAndSplitUi();
        }
    }

    private void ContentOrTitle_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingUi || !IsLoaded) return;
        _pendingReclassify = true;
        _reclassifyTimer.Stop();
        _reclassifyTimer.Start();
    }

    private void CategoryCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || !IsLoaded) return;
        _userPickedCategory = true;
        var picked = CategoryCombo.SelectedItem?.ToString() ?? PromptCategories.InboxCategory;
        AutoClassifyHintText.Text = $"已手动指定分类：{picked}";
    }

    private void SplitMultiCheck_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi || !IsLoaded) return;
        _userToggledSplit = true;
        UpdateSplitModeUi();
    }

    private void RefreshClassificationAndSplitUi()
    {
        var title = TitleBox.Text.Trim();
        var content = ResultContentBox.Text.Trim();

        if (string.IsNullOrEmpty(content))
        {
            _lastSplit = null;
            _userPickedCategory = false;
            _userToggledSplit = false;
            _isUpdatingUi = true;
            SplitMultiCheck.Visibility = Visibility.Collapsed;
            SplitMultiCheck.IsChecked = false;
            SplitMultiCheckText.Text = string.Empty;
            CategoryCombo.SelectedItem = PromptCategories.InboxCategory;
            CategoryCombo.IsEnabled = true;
            AutoClassifyHintText.Text = "提取后自动按内容归类";
            _isUpdatingUi = false;
            return;
        }

        var cls = PromptClassifier.Classify(title, content);
        _lastSplit = PromptClassifier.AnalyzeMultiPrompts(title, content);

        _isUpdatingUi = true;
        if (!_userPickedCategory && PromptCategories.Editable.Contains(cls.Category))
            CategoryCombo.SelectedItem = cls.Category;

        if (_lastSplit.Items.Count >= 2)
        {
            var dist = _lastSplit.Items
                .GroupBy(x => x.Classification.Category)
                .OrderByDescending(g => g.Count())
                .Take(3)
                .Select(g => $"{g.Key}×{g.Count()}");
            SplitMultiCheckText.Text = $"按编号拆分为 {_lastSplit.Items.Count} 张独立卡并逐条自动归类（{string.Join(" · ", dist)}）";
            SplitMultiCheck.Visibility = Visibility.Visible;
            if (!_userToggledSplit)
                SplitMultiCheck.IsChecked = _lastSplit.ShouldAutoSplit;
        }
        else
        {
            _userToggledSplit = false;
            SplitMultiCheck.Visibility = Visibility.Collapsed;
            SplitMultiCheck.IsChecked = false;
            SplitMultiCheckText.Text = string.Empty;
        }
        _isUpdatingUi = false;

        UpdateSplitModeUi(cls);
    }

    private void UpdateSplitModeUi(ClassificationResult? singleCls = null)
    {
        bool splitActive = SplitMultiCheck.Visibility == Visibility.Visible
                           && SplitMultiCheck.IsChecked == true
                           && _lastSplit is not null
                           && _lastSplit.Items.Count >= 2;

        CategoryCombo.IsEnabled = !splitActive;
        CategoryCombo.ToolTip = splitActive ? "拆分模式下将按每条内容分别自动归类" : null;
        if (splitActive)
        {
            int catCount = _lastSplit!.Items.Select(x => x.Classification.Category).Distinct().Count();
            AutoClassifyHintText.Text = $"✨ 拆分模式：将存为 {_lastSplit.Items.Count} 张卡，自动分入 {catCount} 个分类";
        }
        else if (_userPickedCategory)
        {
            var picked = CategoryCombo.SelectedItem?.ToString() ?? PromptCategories.InboxCategory;
            AutoClassifyHintText.Text = $"已手动指定分类：{picked}";
        }
        else
        {
            var cls = singleCls ?? PromptClassifier.Classify(TitleBox.Text.Trim(), ResultContentBox.Text.Trim());
            AutoClassifyHintText.Text = cls.IsFallback
                ? $"未命中细分特征，暂放「{cls.Category}」（可左侧改选）"
                : $"✨ 自动归类：{cls.Category}（命中：{cls.MatchedSummary}）";
        }
    }

    private void CopyOnlyBtn_Click(object sender, RoutedEventArgs e)
    {
        var text = ResultContentBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;
        bool ok = Win32Helper.TrySetClipboardText(text);
        ExtractStatusText.Text = ok ? "✓ 已复制到剪贴板！" : "⚠️ 剪贴板暂时被占用，请重试。";
    }

    private void SaveToDrawerBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingReclassify)
        {
            _reclassifyTimer.Stop();
            _pendingReclassify = false;
            RefreshClassificationAndSplitUi();
        }

        var content = ResultContentBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(content))
        {
            MessageBox.Show(this, "提取正文为空，请先提取或手动粘贴提示词内容。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var platform = string.IsNullOrWhiteSpace(_lastResult?.Platform) ? "抖音/B站" : _lastResult!.Platform;
        var author = _lastResult?.Author ?? string.Empty;
        var sourceLabel = string.IsNullOrWhiteSpace(author) ? platform : $"{platform} · {author}";
        var sourceUrl = _lastResult?.Url ?? string.Empty;
        var baseTitle = string.IsNullOrWhiteSpace(TitleBox.Text) ? $"{platform}采集提示词" : TitleBox.Text.Trim();

        bool splitActive = SplitMultiCheck.Visibility == Visibility.Visible
                           && SplitMultiCheck.IsChecked == true
                           && _lastSplit is not null
                           && _lastSplit.Items.Count >= 2;

        if (splitActive)
        {
            var created = new List<PromptItem>(_lastSplit!.Items.Count);
            foreach (var draft in _lastSplit.Items)
            {
                created.Add(new PromptItem
                {
                    Title = draft.SuggestedTitle,
                    Category = draft.Classification.Category,
                    Source = sourceLabel,
                    SourceUrl = sourceUrl,
                    Summary = $"拆分自 {platform} 合集《{(baseTitle.Length > 20 ? baseTitle[..20] + "…" : baseTitle)}》（第 {draft.Index} 条）",
                    Content = draft.Content,
                    ModelHint = "通用",
                    Tags = new List<string> { platform, "采集", "自动拆分" }
                });
            }
            CreatedPrompts = created;
        }
        else
        {
            var chosenCategory = CategoryCombo.SelectedItem?.ToString();
            if (string.IsNullOrWhiteSpace(chosenCategory))
                chosenCategory = PromptClassifier.Classify(baseTitle, content).Category;

            CreatedPrompts = new[]
            {
                new PromptItem
                {
                    Title = baseTitle,
                    Category = chosenCategory,
                    Source = sourceLabel,
                    SourceUrl = sourceUrl,
                    Summary = $"采集自 {platform}，已自动归类至「{chosenCategory}」，可配合洗稿提纯器精炼。",
                    Content = content,
                    ModelHint = "通用",
                    Tags = new List<string> { platform, "采集" }
                }
            };
        }

        DialogResult = true;
    }
}
