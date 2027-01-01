using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PromptDrawer.Models;
using PromptDrawer.Services;

namespace PromptDrawer.Views;

public partial class PromptComposeWindow : Window
{
    private readonly List<PromptItem> _allPrompts;
    private readonly Dictionary<string, PromptItem> _byId;
    private readonly Dictionary<string, ComposeLayerMeta> _layerByPromptId;
    private readonly ComposeQueuePayload _queuePayload;
    private readonly Func<ComposeQueuePayload, bool> _persistQueue;
    private readonly List<PromptItem> _selected = new();
    private readonly List<string> _missingPresetIds = new();

    private WorkflowPlanResult _currentPlan = new();
    private string _activePresetId = string.Empty;
    private string _activePresetName = string.Empty;
    private string _missingPresetSourceName = string.Empty;
    private ComposeLayerKey? _activeLayerFilter; // null = 全部（分层索引全览）
    private bool _isPreviewTabActive;
    private bool _warningsExpanded;
    private bool _extrasExpanded;
    private bool _suppressPreviewSync;
    private bool _suppressOptionEvents;
    private bool _previewManuallyEdited;
    private bool _planDriftedSinceManualEdit;
    private bool _saveStep1AsCardRequested;

    public ActivePlaybookRun? ResultRun { get; private set; }
    public string LaunchText { get; private set; } = string.Empty;
    public bool ShouldAutoPaste { get; private set; }
    public bool NeedsVariableFill { get; private set; }
    public PromptItem? SavedStep1Card { get; private set; }

    public PromptComposeWindow(
        IEnumerable<PromptItem> initialSelected,
        IReadOnlyList<PromptItem> allPrompts,
        ComposeQueuePayload queuePayload,
        Func<ComposeQueuePayload, bool> persistQueue,
        string? initialGoal = null,
        bool autoLoadDefaultWhenEmpty = true)
    {
        InitializeComponent();

        _allPrompts = allPrompts
            .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Id))
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        _byId = _allPrompts.ToDictionary(p => p.Id, p => p, StringComparer.OrdinalIgnoreCase);
        _layerByPromptId = _byId.ToDictionary(
            kv => kv.Key,
            kv => PromptWorkflowPlanner.ClassifyLayer(kv.Value),
            StringComparer.OrdinalIgnoreCase);

        _queuePayload = queuePayload;
        _persistQueue = persistQueue;

        if (!string.IsNullOrWhiteSpace(initialGoal))
        {
            GoalBox.Text = initialGoal.Trim();
            GoalPlaceholder.Visibility = Visibility.Collapsed;
        }

        foreach (var item in initialSelected)
        {
            if (item is not null && _selected.All(s => !s.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase)))
                _selected.Add(item);
        }

        Loaded += (_, _) => ClampToWorkArea();
        PreviewKeyDown += Window_PreviewKeyDown;

        // If opened with 0 selected cards (and not explicitly reopening an emptied run), auto-load the first preset
        if (_selected.Count == 0 && autoLoadDefaultWhenEmpty && _queuePayload.Presets.Count > 0)
        {
            ApplyPreset(_queuePayload.Presets[0], skipDirtyPrompt: true);
        }
        else
        {
            RebuildPresetsStrip();
            RecomputePlan(refreshCatalog: true);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Intercept Esc when inline save-preset bar is open so it closes the bar instead of dismissing the whole window
        if (e.Key == Key.Escape && SavePresetBar.Visibility == Visibility.Visible)
        {
            SavePresetBar.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
    }

    private void ClampToWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        double maxW = Math.Max(480, wa.Width - 24);
        double maxH = Math.Max(400, wa.Height - 24);
        if (MinWidth > maxW) MinWidth = maxW;
        if (MinHeight > maxH) MinHeight = maxH;
        if (Width > maxW) Width = maxW;
        if (Height > maxH) Height = maxH;
        Left = Math.Clamp(wa.Left + (wa.Width - Width) / 2.0, wa.Left + 8, Math.Max(wa.Left + 8, wa.Right - Width - 8));
        Top = Math.Clamp(wa.Top + (wa.Height - Height) / 2.0, wa.Top + 8, Math.Max(wa.Top + 8, wa.Bottom - Height - 8));
    }

    private ComposeLayerMeta GetLayerFor(PromptItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Id) && _layerByPromptId.TryGetValue(item.Id, out var cached))
            return cached;
        return PromptWorkflowPlanner.ClassifyLayer(item);
    }

    private bool ConfirmDiscardManualPreviewEdit(string actionLabel)
    {
        if (!_previewManuallyEdited) return true;
        var res = MessageBox.Show(this,
            $"你手动微调过 Step 1 正文，{actionLabel}后将按最新组合重新生成正文。确定继续吗？",
            "保留还是覆盖手动修改？",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        return res == MessageBoxResult.Yes;
    }

    private bool TryPersistQueueSafe()
    {
        try
        {
            return _persistQueue(_queuePayload);
        }
        catch
        {
            return false;
        }
    }

    // ==================== Row 1: Presets & Blank New ====================

    private void RebuildPresetsStrip()
    {
        PresetsStripPanel.Children.Clear();
        foreach (var preset in _queuePayload.Presets)
        {
            var container = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 6, 0) };
            bool isActive = !string.IsNullOrWhiteSpace(_activePresetId) &&
                            string.Equals(_activePresetId, preset.Id, StringComparison.OrdinalIgnoreCase);

            var btn = new Button
            {
                Content = preset.IsBuiltIn ? $"★ {preset.Name}" : preset.Name,
                Style = (Style)FindResource(isActive ? "AmberBtn" : "PillBtn"),
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5,
                ToolTip = string.IsNullOrWhiteSpace(preset.Description)
                    ? string.Join(" → ", preset.PromptIds)
                    : preset.Description
            };
            btn.Click += (_, _) => ApplyPreset(preset, skipDirtyPrompt: false);
            container.Children.Add(btn);

            if (!preset.IsBuiltIn)
            {
                var delBtn = new Button
                {
                    Content = "×",
                    Style = (Style)FindResource("GhostIconBtn"),
                    Padding = new Thickness(4, 2, 4, 2),
                    FontSize = 11,
                    Foreground = CreateBrush(242, 139, 130),
                    ToolTip = $"删除自定义预设「{preset.Name}」"
                };
                delBtn.Click += (_, _) =>
                {
                    int removedIdx = _queuePayload.Presets.FindIndex(p => p.Id == preset.Id);
                    if (removedIdx < 0) return;
                    var removed = _queuePayload.Presets[removedIdx];
                    _queuePayload.Presets.RemoveAt(removedIdx);
                    if (!TryPersistQueueSafe())
                    {
                        _queuePayload.Presets.Insert(Math.Clamp(removedIdx, 0, _queuePayload.Presets.Count), removed);
                        MessageBox.Show(this, "保存预设列表失败（写入队列文件未成功），已原位保留原预设。", "保存失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    if (string.Equals(_activePresetId, preset.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        _activePresetId = string.Empty;
                        _activePresetName = string.Empty;
                    }
                    RebuildPresetsStrip();
                };
                container.Children.Add(delBtn);
            }

            PresetsStripPanel.Children.Add(container);
        }
    }

    private void ApplyPreset(PlaybookPreset preset, bool skipDirtyPrompt)
    {
        if (!skipDirtyPrompt && !ConfirmDiscardManualPreviewEdit($"切换预设「{preset.Name}」"))
            return;

        SavePresetBar.Visibility = Visibility.Collapsed;
        _selected.Clear();
        _missingPresetIds.Clear();
        _missingPresetSourceName = string.Empty;

        foreach (var id in preset.PromptIds)
        {
            if (_byId.TryGetValue(id, out var found))
            {
                if (_selected.All(s => !s.Id.Equals(found.Id, StringComparison.OrdinalIgnoreCase)))
                    _selected.Add(found);
            }
            else if (!string.IsNullOrWhiteSpace(id))
            {
                _missingPresetIds.Add(id);
            }
        }

        if (_missingPresetIds.Count > 0)
            _missingPresetSourceName = preset.Name;

        _activePresetId = _selected.Count > 0 ? preset.Id : string.Empty;
        _activePresetName = _selected.Count > 0 ? preset.Name : string.Empty;
        _previewManuallyEdited = false;
        _planDriftedSinceManualEdit = false;
        _warningsExpanded = false;

        // Reset transient per-run flags & options so applying the same preset is always deterministic
        _saveStep1AsCardRequested = false;
        SaveCardBtn.Content = "📥 另存卡";
        SaveCardBtn.Foreground = (Brush)FindResource("TextSecondary");
        _suppressOptionEvents = true;
        UsePatchCheck.IsChecked = true;
        PrefixDupVarsCheck.IsChecked = false;
        _suppressOptionEvents = false;

        ResetPreviewBtn.Visibility = Visibility.Collapsed;
        RebuildPresetsStrip();
        RecomputePlan(refreshCatalog: true);
    }

    private void BlankNewBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardManualPreviewEdit("清空画布"))
            return;

        SavePresetBar.Visibility = Visibility.Collapsed;
        PresetNameBox.Clear();
        _selected.Clear();
        _missingPresetIds.Clear();
        _missingPresetSourceName = string.Empty;
        _activePresetId = string.Empty;
        _activePresetName = string.Empty;
        _previewManuallyEdited = false;
        _planDriftedSinceManualEdit = false;
        _warningsExpanded = false;
        _extrasExpanded = false;

        _saveStep1AsCardRequested = false;
        SaveCardBtn.Content = "📥 另存卡";
        SaveCardBtn.Foreground = (Brush)FindResource("TextSecondary");
        _suppressOptionEvents = true;
        UsePatchCheck.IsChecked = true;
        PrefixDupVarsCheck.IsChecked = false;
        _suppressOptionEvents = false;

        GoalBox.Clear();
        CatalogSearchBox.Clear();
        _activeLayerFilter = null;
        ResetPreviewBtn.Visibility = Visibility.Collapsed;
        SwitchRightTab(showPreview: false);
        RebuildPresetsStrip();
        RecomputePlan(refreshCatalog: true);
        CatalogScrollViewer.ScrollToTop();
    }

    // ==================== Left Pane: 7-Layer Index + Card Picker ====================

    private void RebuildLayerTabs()
    {
        LayerTabsPanel.Children.Clear();
        var selectedIds = _selected.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // "全部" index tab
        var allBtn = BuildLayerTabButton(
            label: $"全部 ({_allPrompts.Count})",
            selectedCount: _selected.Count,
            isActive: _activeLayerFilter is null,
            accentColor: Color.FromRgb(138, 180, 248), // Google Blue (#8AB4F8)
            tooltip: "按 0 → 4 层分组全览所有提示词");
        allBtn.Click += (_, _) =>
        {
            _activeLayerFilter = null;
            RebuildLayerTabs();
            RebuildCatalogList();
            CatalogScrollViewer.ScrollToTop();
        };
        LayerTabsPanel.Children.Add(allBtn);

        // 7 deterministic stage/mode layer tabs
        foreach (var meta in PromptWorkflowPlanner.LayerCatalog)
        {
            int totalInLayer = _allPrompts.Count(p => GetLayerFor(p).Key == meta.Key);
            int selInLayer = _allPrompts.Count(p => GetLayerFor(p).Key == meta.Key && selectedIds.Contains(p.Id));
            var btn = BuildLayerTabButton(
                label: $"{meta.Badge} {meta.ShortName}",
                selectedCount: selInLayer,
                isActive: _activeLayerFilter == meta.Key,
                accentColor: GetLayerAccentColor(meta.Key),
                tooltip: $"{meta.FullTitle}（共 {totalInLayer} 张 · {meta.BucketHint}）\n{meta.RoleHint}");
            var capturedKey = meta.Key;
            btn.Click += (_, _) =>
            {
                _activeLayerFilter = capturedKey;
                RebuildLayerTabs();
                RebuildCatalogList();
                CatalogScrollViewer.ScrollToTop();
            };
            LayerTabsPanel.Children.Add(btn);
        }

        if (_activeLayerFilter is null)
        {
            LayerHintText.Text = "按 0 → 4 层从上到下挑卡，单击选入或取消";
        }
        else
        {
            var meta = PromptWorkflowPlanner.LayerCatalog.First(m => m.Key == _activeLayerFilter.Value);
            LayerHintText.Text = $"{meta.RoleHint} · {meta.BucketHint}";
        }
    }

    private Button BuildLayerTabButton(string label, int selectedCount, bool isActive, Color accentColor, string tooltip)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = isActive ? CreateBrush(227, 227, 227) : CreateBrush(164, 170, 178),
            FontSize = 11.5,
            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (selectedCount > 0)
        {
            var badge = new Border
            {
                Background = CreateBrush(accentColor.R, accentColor.G, accentColor.B, alpha: 46),
                BorderBrush = CreateBrush(accentColor.R, accentColor.G, accentColor.B, alpha: 130),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(5, 0, 5, 0),
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = selectedCount.ToString(),
                    Foreground = CreateBrush(accentColor.R, accentColor.G, accentColor.B),
                    FontSize = 10,
                    FontFamily = new FontFamily("Consolas"),
                    FontWeight = FontWeights.Bold
                }
            };
            panel.Children.Add(badge);
        }

        return new Button
        {
            Content = panel,
            Style = (Style)FindResource("PillBtn"),
            Background = isActive
                ? CreateBrush(accentColor.R, accentColor.G, accentColor.B, alpha: 36)
                : CreateBrush(31, 33, 36),
            BorderBrush = isActive
                ? CreateBrush(accentColor.R, accentColor.G, accentColor.B, alpha: 170)
                : CreateBrush(49, 52, 57),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 5, 5),
            ToolTip = tooltip
        };
    }

    private void RebuildCatalogList()
    {
        CatalogListPanel.Children.Clear();
        var q = (CatalogSearchBox.Text ?? string.Empty).Trim();
        var selectedIds = _selected.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool MatchesQuery(PromptItem p)
        {
            if (string.IsNullOrWhiteSpace(q)) return true;
            return (p.Title ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase)
                || (p.Id ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase)
                || (p.Category ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase)
                || (p.Summary ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase)
                || (p.Tags is not null && p.Tags.Any(t => (t ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        var matchedAll = _allPrompts.Where(MatchesQuery).ToList();
        var visible = _activeLayerFilter is null
            ? matchedAll
            : matchedAll.Where(p => GetLayerFor(p).Key == _activeLayerFilter.Value).ToList();
        int otherLayersMatchCount = _activeLayerFilter is null ? 0 : Math.Max(0, matchedAll.Count - visible.Count);

        CatalogCountText.Text = _activeLayerFilter is null
            ? $"显示 {visible.Count} / {_allPrompts.Count} 张"
            : $"本层 {visible.Count} 张";

        if (visible.Count == 0)
        {
            var emptyStack = new StackPanel { Margin = new Thickness(4, 18, 4, 12), HorizontalAlignment = HorizontalAlignment.Center };
            emptyStack.Children.Add(new TextBlock
            {
                Text = _activeLayerFilter is not null && otherLayersMatchCount > 0
                    ? $"当前层未匹配「{q}」，但在其他层找到 {otherLayersMatchCount} 张卡。"
                    : "没有匹配的提示词卡片。",
                Foreground = (Brush)FindResource("TextMuted"),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            });

            if (_activeLayerFilter is not null && otherLayersMatchCount > 0)
                emptyStack.Children.Add(BuildJumpToAllMatchesButton($"切换到「全部」查看这 {otherLayersMatchCount} 张"));

            CatalogListPanel.Children.Add(emptyStack);
            return;
        }

        if (_activeLayerFilter is null)
        {
            // Grouped by deterministic 0 -> 4 layer order so "全部" is a real navigable index
            foreach (var meta in PromptWorkflowPlanner.LayerCatalog)
            {
                var groupItems = visible.Where(p => GetLayerFor(p).Key == meta.Key).ToList();
                if (groupItems.Count == 0) continue;

                CatalogListPanel.Children.Add(BuildLayerSectionHeader(meta, groupItems.Count));
                foreach (var item in groupItems)
                    CatalogListPanel.Children.Add(BuildCatalogCardRow(item, meta, selectedIds.Contains(item.Id)));
            }
        }
        else
        {
            var meta = PromptWorkflowPlanner.LayerCatalog.First(m => m.Key == _activeLayerFilter.Value);

            // Surface hits in other layers at the TOP of the list so they are immediately visible without scrolling
            if (!string.IsNullOrWhiteSpace(q) && otherLayersMatchCount > 0)
            {
                var banner = new Border
                {
                    Background = CreateBrush(24, 37, 54),
                    BorderBrush = CreateBrush(52, 85, 130),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(9, 5, 7, 5),
                    Margin = new Thickness(0, 0, 0, 7)
                };
                var row = new DockPanel();
                var jumpBtn = BuildJumpToAllMatchesButton("切到「全部」");
                jumpBtn.Margin = new Thickness(8, 0, 0, 0);
                jumpBtn.Padding = new Thickness(8, 2, 8, 2);
                DockPanel.SetDock(jumpBtn, Dock.Right);
                row.Children.Add(jumpBtn);
                row.Children.Add(new TextBlock
                {
                    Text = $"其他层另有 {otherLayersMatchCount} 张匹配「{q}」",
                    Foreground = CreateBrush(168, 199, 250),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                banner.Child = row;
                CatalogListPanel.Children.Add(banner);
            }

            foreach (var item in visible)
                CatalogListPanel.Children.Add(BuildCatalogCardRow(item, meta, selectedIds.Contains(item.Id)));
        }
    }

    private Button BuildJumpToAllMatchesButton(string label)
    {
        var btn = new Button
        {
            Content = label,
            Style = (Style)FindResource("AmberBtn"),
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 10, 0, 0),
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        btn.Click += (_, _) =>
        {
            _activeLayerFilter = null;
            RebuildLayerTabs();
            RebuildCatalogList();
            CatalogScrollViewer.ScrollToTop();
        };
        return btn;
    }

    private UIElement BuildLayerSectionHeader(ComposeLayerMeta meta, int count)
    {
        var accent = GetLayerAccentColor(meta.Key);
        var dock = new DockPanel { Margin = new Thickness(2, 10, 2, 5) };

        var rightMeta = new TextBlock
        {
            Text = $"{meta.BucketHint} · {count} 张",
            Foreground = (Brush)FindResource("TextMuted"),
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(rightMeta, Dock.Right);
        dock.Children.Add(rightMeta);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new Border
        {
            Width = 3,
            Height = 12,
            CornerRadius = new CornerRadius(1.5),
            Background = CreateBrush(accent.R, accent.G, accent.B),
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        left.Children.Add(new TextBlock
        {
            Text = meta.FullTitle,
            Foreground = CreateBrush(accent.R, accent.G, accent.B),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        dock.Children.Add(left);
        return dock;
    }

    private UIElement BuildCatalogCardRow(PromptItem item, ComposeLayerMeta meta, bool isSelected)
    {
        var accent = GetLayerAccentColor(meta.Key);
        var rowGrid = new Grid();
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Compact layer badge
        var badge = new Border
        {
            Background = CreateBrush(accent.R, accent.G, accent.B, alpha: 28),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(0, 0, 8, 0),
            MinWidth = 24,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = meta.Badge,
                Foreground = CreateBrush(accent.R, accent.G, accent.B),
                FontSize = 10.5,
                FontFamily = new FontFamily("Consolas"),
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            }
        };
        Grid.SetColumn(badge, 0);
        rowGrid.Children.Add(badge);

        // Concise card title
        var titleBlock = new TextBlock
        {
            Text = item.Title,
            Foreground = isSelected ? CreateBrush(210, 227, 252) : (Brush)FindResource("TextPrimary"),
            FontSize = 12,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(titleBlock, 1);
        rowGrid.Children.Add(titleBlock);

        // Status indicator (toggle on click)
        var status = new TextBlock
        {
            Text = isSelected ? "✓ 已选" : "+ 选入",
            Foreground = isSelected ? (Brush)FindResource("AccentCopper") : (Brush)FindResource("TextMuted"),
            FontSize = 11,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
            Margin = new Thickness(10, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(status, 2);
        rowGrid.Children.Add(status);

        var tooltipText = string.IsNullOrWhiteSpace(item.Summary)
            ? $"[{item.Id}] {item.Title}"
            : $"[{item.Id}] {item.Title}\n{item.Summary}";

        var btn = new Button
        {
            Content = rowGrid,
            Style = (Style)FindResource("GhostIconBtn"),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = isSelected ? CreateBrush(25, 42, 64) : Brushes.Transparent,
            BorderBrush = isSelected ? CreateBrush(66, 111, 173) : Brushes.Transparent,
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 3),
            ToolTip = tooltipText
        };
        var captured = item;
        btn.Click += (_, _) => ToggleCardSelection(captured);
        return btn;
    }

    private void ToggleCardSelection(PromptItem card)
    {
        if (!ConfirmDiscardManualPreviewEdit("增删卡片"))
            return;

        double savedOffset = CatalogScrollViewer.VerticalOffset;
        SavePresetBar.Visibility = Visibility.Collapsed;
        _missingPresetIds.Clear();
        _missingPresetSourceName = string.Empty;

        int existingIdx = _selected.FindIndex(s => s.Id.Equals(card.Id, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
            _selected.RemoveAt(existingIdx);
        else
            _selected.Add(card);

        _activePresetId = string.Empty;
        _activePresetName = string.Empty;
        _previewManuallyEdited = false;
        _planDriftedSinceManualEdit = false;
        ResetPreviewBtn.Visibility = Visibility.Collapsed;
        RebuildPresetsStrip();
        RecomputePlan(refreshCatalog: true);

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            CatalogScrollViewer.ScrollToVerticalOffset(savedOffset));
    }

    private void CatalogSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool hasText = !string.IsNullOrWhiteSpace(CatalogSearchBox.Text);
        CatalogSearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearCatalogSearchBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        if (IsLoaded)
        {
            RebuildCatalogList();
            CatalogScrollViewer.ScrollToTop();
        }
    }

    private void ClearCatalogSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        CatalogSearchBox.Clear();
        CatalogSearchBox.Focus();
    }

    // ==================== Right Pane: Plan Computation & Clean Rendering ====================

    private void RecomputePlan(bool refreshCatalog)
    {
        _currentPlan = PromptWorkflowPlanner.BuildPlan(
            _selected,
            _allPrompts,
            GoalBox.Text,
            useModifierPatch: UsePatchCheck.IsChecked != false,
            prefixDuplicateVars: PrefixDupVarsCheck.IsChecked == true);

        HeaderMetaText.Text = _selected.Count == 0
            ? "未选卡片"
            : $"已选 {_selected.Count} 张 · 共 {_currentPlan.Steps.Count} 步";

        // 1. Header safety badge
        var dangers = _currentPlan.Risks.Where(r => r.Severity == RiskSeverity.Danger).ToList();
        var warnings = _currentPlan.Risks.Where(r => r.Severity == RiskSeverity.Warning).ToList();

        switch (_currentPlan.MaxSeverity)
        {
            case RiskSeverity.Danger:
                SeverityBadgeBorder.Background = CreateBrush(62, 27, 26);
                SeverityBadgeBorder.BorderBrush = CreateBrush(148, 60, 54);
                SeverityBadgeText.Foreground = CreateBrush(242, 139, 130);
                SeverityBadgeText.Text = $"⛔ 高危冲突 ({dangers.Count})";
                break;
            case RiskSeverity.Warning:
                SeverityBadgeBorder.Background = CreateBrush(44, 38, 20);
                SeverityBadgeBorder.BorderBrush = CreateBrush(115, 96, 39);
                SeverityBadgeText.Foreground = CreateBrush(253, 214, 99);
                SeverityBadgeText.Text = $"⚠ 提醒 ({warnings.Count})";
                break;
            default:
                SeverityBadgeBorder.Background = CreateBrush(23, 49, 36);
                SeverityBadgeBorder.BorderBrush = CreateBrush(44, 94, 68);
                SeverityBadgeText.Foreground = CreateBrush(129, 201, 149);
                SeverityBadgeText.Text = _selected.Count == 0 ? "准备就绪" : "✓ 组合安全";
                break;
        }

        // 2. Missing preset card banner
        if (_missingPresetIds.Count > 0)
        {
            MissingPresetBorder.Visibility = Visibility.Visible;
            MissingPresetText.Text = _selected.Count == 0
                ? $"⚠ 预设「{_missingPresetSourceName}」关联的卡片均已从词库移除（{string.Join("、", _missingPresetIds)}），请从左侧重新挑卡。"
                : $"⚠ 预设「{_missingPresetSourceName}」有 {_missingPresetIds.Count} 张卡片已从词库移除（{string.Join("、", _missingPresetIds)}），当前仅加载剩余卡片。";
        }
        else
        {
            MissingPresetBorder.Visibility = Visibility.Collapsed;
        }

        // 3. Danger risks (never hidden)
        DangerRisksPanel.Children.Clear();
        DangerRisksPanel.Visibility = dangers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var risk in dangers)
            DangerRisksPanel.Children.Add(BuildRiskCard(risk, isDanger: true));

        // 4. Soft warnings (collapsed to 1 quiet row by default to reduce visual clutter)
        SoftWarningsListPanel.Children.Clear();
        if (warnings.Count > 0)
        {
            SoftWarningsContainer.Visibility = Visibility.Visible;
            var firstTitle = warnings[0].Title;
            ToggleWarningsText.Text = _warningsExpanded
                ? $"⚠ {warnings.Count} 条提醒（点此收起） ▴"
                : $"⚠ {warnings.Count} 条提醒：{firstTitle} ▾";
            ToggleWarningsBtn.ToolTip = ToggleWarningsText.Text;
            foreach (var w in warnings)
                SoftWarningsListPanel.Children.Add(BuildRiskCard(w, isDanger: false));
            SoftWarningsListPanel.Visibility = _warningsExpanded ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            SoftWarningsContainer.Visibility = Visibility.Collapsed;
            _warningsExpanded = false;
        }

        // 5. Duplicate variables guard (compact, always visible when present)
        bool showDupVars = _currentPlan.DuplicateVariables.Count > 0;
        DupVarsBorder.Visibility = showDupVars ? Visibility.Visible : Visibility.Collapsed;
        if (showDupVars)
        {
            var summary = string.Join("；", _currentPlan.DuplicateVariables.Select(d =>
                $"{{{{{d.VariableName}}}}}（{string.Join(" / ", d.SourceTitles)}）"));
            DupVarsWarningText.Text = $"⚠ 同名变量槽位：{summary}";
        }

        // 6. Clean Bucketed Steps (or quiet 3-line empty state)
        StepsPanel.Children.Clear();
        if (_currentPlan.Steps.Count == 0)
        {
            var emptyBox = new Border
            {
                Background = CreateBrush(27, 28, 30),
                BorderBrush = CreateBrush(45, 47, 51),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(16, 18, 16, 18),
                Margin = new Thickness(0, 4, 0, 4)
            };
            var emptyStack = new StackPanel();
            emptyStack.Children.Add(new TextBlock
            {
                Text = "空白画布 · 3 步造新连招",
                Foreground = (Brush)FindResource("TextPrimary"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 8)
            });
            emptyStack.Children.Add(new TextBlock
            {
                Text = "1. 在左侧按 0 → 4 层依次点选卡片\n2. 系统自动纠偏顺序并分好本轮 / 下一轮 / 完工后\n3. 点左下角「💾 存预设」起名保存",
                Foreground = (Brush)FindResource("TextSecondary"),
                FontSize = 12,
                LineHeight = 22
            });
            emptyBox.Child = emptyStack;
            StepsPanel.Children.Add(emptyBox);
        }
        else
        {
            foreach (var step in _currentPlan.Steps)
            {
                var (border, badgeBg, badgeFg) = step.Bucket switch
                {
                    StepBucketKind.MergeNow => (CreateBrush(47, 80, 128), CreateBrush(26, 46, 76), CreateBrush(168, 199, 250)),
                    StepBucketKind.NextTurn => (CreateBrush(83, 62, 120), CreateBrush(42, 33, 59), CreateBrush(215, 174, 251)),
                    _ => (CreateBrush(44, 94, 68), CreateBrush(23, 49, 36), CreateBrush(129, 201, 149))
                };

                var stepBorder = new Border
                {
                    Background = CreateBrush(27, 28, 30),
                    BorderBrush = border,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(11, 8, 11, 8),
                    Margin = new Thickness(0, 0, 0, 7),
                    ToolTip = step.Reason
                };
                var sp = new StackPanel();

                var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                var badge = new Border
                {
                    Background = badgeBg,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = $"Step {step.StepNumber} · {step.BucketLabel}",
                        Foreground = badgeFg,
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold
                    }
                };
                DockPanel.SetDock(badge, Dock.Left);
                header.Children.Add(badge);

                header.Children.Add(new TextBlock
                {
                    Text = $"{step.Prompts.Count} 张卡",
                    Foreground = (Brush)FindResource("TextMuted"),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right
                });
                sp.Children.Add(header);

                var cardsWrap = new WrapPanel();
                foreach (var p in step.Prompts)
                {
                    var layer = GetLayerFor(p);
                    var accent = GetLayerAccentColor(layer.Key);
                    var chip = new Border
                    {
                        Background = CreateBrush(35, 37, 41),
                        BorderBrush = CreateBrush(58, 61, 67),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(7, 4, 4, 4),
                        Margin = new Thickness(0, 0, 6, 5)
                    };
                    var chipRow = new StackPanel { Orientation = Orientation.Horizontal };
                    chipRow.Children.Add(new TextBlock
                    {
                        Text = layer.Badge,
                        Foreground = CreateBrush(accent.R, accent.G, accent.B),
                        FontSize = 10.5,
                        FontFamily = new FontFamily("Consolas"),
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(0, 0, 5, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    chipRow.Children.Add(new TextBlock
                    {
                        Text = PromptWorkflowPlanner.ShortTitle(p),
                        Foreground = (Brush)FindResource("TextPrimary"),
                        FontSize = 11.5,
                        VerticalAlignment = VerticalAlignment.Center,
                        ToolTip = p.Title
                    });
                    var rmBtn = new Button
                    {
                        Content = "×",
                        Style = (Style)FindResource("GhostIconBtn"),
                        Padding = new Thickness(4, 0, 4, 0),
                        Margin = new Thickness(4, 0, 0, 0),
                        FontSize = 11,
                        Foreground = CreateBrush(242, 139, 130),
                        ToolTip = $"移出《{p.Title}》"
                    };
                    var captured = p;
                    rmBtn.Click += (_, _) => ToggleCardSelection(captured);
                    chipRow.Children.Add(rmBtn);
                    chip.Child = chipRow;
                    cardsWrap.Children.Add(chip);
                }
                sp.Children.Add(cardsWrap);
                stepBorder.Child = sp;
                StepsPanel.Children.Add(stepBorder);
            }
        }

        // 7. Quiet follow-up relay notice on BOTH tabs
        if (_currentPlan.Steps.Count > 1)
        {
            int followUpCount = _currentPlan.Steps.Count - 1;
            SkeletonQueueHintText.Text = $"📌 启动后先发 Step 1，其余 {followUpCount} 步自动钉在抽屉顶部接力条（重启不丢）";
            SkeletonQueueHintText.Visibility = Visibility.Visible;

            var followUps = string.Join(" → ", _currentPlan.Steps.Skip(1).Select(s => $"Step {s.StepNumber}({s.BucketLabel}) {s.Label}"));
            QueueNoticeText.Text = $"📌 后续接力条（重启不丢）：{followUps}";
            QueueNoticeBorder.Visibility = Visibility.Visible;
        }
        else
        {
            SkeletonQueueHintText.Visibility = Visibility.Collapsed;
            QueueNoticeBorder.Visibility = Visibility.Collapsed;
        }

        // 8. Quiet collapsible drawer for Modifier Patch toggle + Complementary Suggestions
        bool showPatchOpt = _currentPlan.HasApplicableModifierPatch;
        bool hasComplements = _currentPlan.Complements.Count > 0;
        UsePatchCheck.Visibility = showPatchOpt ? Visibility.Visible : Visibility.Collapsed;

        ComplementsPanel.Children.Clear();
        foreach (var comp in _currentPlan.Complements)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var addBtn = new Button
            {
                Content = "+ 加入",
                Style = (Style)FindResource("AmberBtn"),
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            var targetCard = comp.Prompt;
            addBtn.Click += (_, _) => ToggleCardSelection(targetCard);
            DockPanel.SetDock(addBtn, Dock.Right);
            row.Children.Add(addBtn);

            var layer = GetLayerFor(targetCard);
            var info = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            info.Children.Add(new TextBlock
            {
                Text = $"[{layer.Badge} {layer.ShortName}] {PromptWorkflowPlanner.ShortTitle(targetCard)}",
                Foreground = (Brush)FindResource("TextPrimary"),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = targetCard.Title
            });
            info.Children.Add(new TextBlock
            {
                Text = comp.Reason,
                Foreground = (Brush)FindResource("TextSecondary"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap
            });
            row.Children.Add(info);
            ComplementsPanel.Children.Add(row);
        }

        if (showPatchOpt || hasComplements)
        {
            ExtrasContainer.Visibility = Visibility.Visible;
            var parts = new List<string>();
            if (hasComplements) parts.Add($"🧩 补卡推荐 ({_currentPlan.Complements.Count})");
            if (showPatchOpt) parts.Add("⚙ 补丁压缩");
            ToggleExtrasText.Text = string.Join(" · ", parts) + (_extrasExpanded ? " ▴" : " ▾");
            ToggleExtrasBtn.ToolTip = ToggleExtrasText.Text;
            ExtrasBodyPanel.Visibility = _extrasExpanded ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            ExtrasContainer.Visibility = Visibility.Collapsed;
            _extrasExpanded = false;
        }

        // 9. Cross-tab hazard/dup-var banner on Preview tab (never hides hazards while reading preview)
        var previewAlerts = new List<string>();
        if (dangers.Count > 0) previewAlerts.Add($"⛔ {dangers.Count} 项高危冲突");
        if (showDupVars) previewAlerts.Add($"⚠ {_currentPlan.DuplicateVariables.Count} 组同名变量");
        if (_missingPresetIds.Count > 0) previewAlerts.Add($"⚠ 预设缺 {_missingPresetIds.Count} 张卡");
        if (previewAlerts.Count > 0)
        {
            PreviewAlertText.Text = string.Join(" · ", previewAlerts) + "（点此回编排页查看）";
            PreviewAlertBtn.ToolTip = PreviewAlertText.Text;
            PreviewAlertBtn.Visibility = Visibility.Visible;
        }
        else
        {
            PreviewAlertBtn.Visibility = Visibility.Collapsed;
        }

        // 10. Sync Step 1 Preview (respect manual edit and surface drift clearly)
        if (!_previewManuallyEdited)
        {
            _suppressPreviewSync = true;
            PreviewBox.Text = _currentPlan.Step1MergedText;
            _suppressPreviewSync = false;
        }
        ManualDriftBorder.Visibility = (_previewManuallyEdited && _planDriftedSinceManualEdit)
            ? Visibility.Visible
            : Visibility.Collapsed;

        UpdatePreviewMetaAndButtons();
        if (refreshCatalog)
        {
            RebuildLayerTabs();
            RebuildCatalogList();
        }
    }

    private UIElement BuildRiskCard(ComposeRiskNotice risk, bool isDanger)
    {
        var card = new Border
        {
            Background = isDanger ? CreateBrush(49, 24, 23) : CreateBrush(35, 31, 20),
            BorderBrush = isDanger ? CreateBrush(140, 59, 54) : CreateBrush(96, 80, 36),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 6)
        };
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = (isDanger ? "⛔ " : "⚠ ") + risk.Title,
            Foreground = isDanger ? CreateBrush(242, 139, 130) : CreateBrush(253, 214, 99),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        sp.Children.Add(new TextBlock
        {
            Text = risk.Detail,
            Foreground = CreateBrush(202, 206, 212),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 2)
        });
        sp.Children.Add(new TextBlock
        {
            Text = "→ " + risk.ActionHint,
            Foreground = isDanger ? CreateBrush(253, 214, 99) : CreateBrush(129, 201, 149),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap
        });
        card.Child = sp;
        return card;
    }

    private void UpdatePreviewMetaAndButtons()
    {
        var txt = PreviewBox.Text ?? string.Empty;
        var vars = ExtractVariablesFromText(txt);
        bool hasSteps = _currentPlan.Steps.Count > 0;
        PreviewBox.IsReadOnly = !hasSteps;

        if (!hasSteps)
        {
            PreviewMetaText.Text = "尚未选卡：请先在左侧按 0 → 4 层挑至少 1 张卡";
        }
        else
        {
            PreviewMetaText.Text = vars.Count > 0
                ? $"Step 1 共 {txt.Length} 字 · 含 {vars.Count} 个可填槽位（可直接微调）"
                : $"Step 1 共 {txt.Length} 字（可直接微调）";
        }

        TabSkeletonBtn.Content = hasSteps
            ? $"连招编排 ({_currentPlan.Steps.Count} 步)"
            : "连招编排";

        string editedDot = _previewManuallyEdited ? " •" : string.Empty;
        TabPreviewBtn.Content = (hasSteps && txt.Length > 0)
            ? $"Step 1 预览 ({txt.Length} 字){editedDot}"
            : "Step 1 预览";

        bool canLaunch = hasSteps && !string.IsNullOrWhiteSpace(txt);
        CopyStep1Btn.IsEnabled = canLaunch;
        PasteStep1Btn.IsEnabled = canLaunch;
        SaveCardBtn.IsEnabled = canLaunch;
        SavePresetBtn.IsEnabled = _selected.Count > 0;
        FillVarsStep1Btn.Visibility = (canLaunch && vars.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
        ResetPreviewBtn.Visibility = (_isPreviewTabActive && _previewManuallyEdited) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SwitchRightTab(bool showPreview)
    {
        _isPreviewTabActive = showPreview;
        SkeletonTabView.Visibility = showPreview ? Visibility.Collapsed : Visibility.Visible;
        PreviewTabView.Visibility = showPreview ? Visibility.Visible : Visibility.Collapsed;

        TabSkeletonBtn.BorderBrush = showPreview ? Brushes.Transparent : (Brush)FindResource("AccentCopper");
        TabSkeletonBtn.Foreground = showPreview ? (Brush)FindResource("TextSecondary") : (Brush)FindResource("TextPrimary");
        TabSkeletonBtn.FontWeight = showPreview ? FontWeights.Normal : FontWeights.SemiBold;

        TabPreviewBtn.BorderBrush = showPreview ? (Brush)FindResource("AccentCopper") : Brushes.Transparent;
        TabPreviewBtn.Foreground = showPreview ? (Brush)FindResource("TextPrimary") : (Brush)FindResource("TextSecondary");
        TabPreviewBtn.FontWeight = showPreview ? FontWeights.SemiBold : FontWeights.Normal;

        ResetPreviewBtn.Visibility = (showPreview && _previewManuallyEdited) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TabSkeletonBtn_Click(object sender, RoutedEventArgs e) => SwitchRightTab(showPreview: false);
    private void TabPreviewBtn_Click(object sender, RoutedEventArgs e) => SwitchRightTab(showPreview: true);

    private void PreviewAlertBtn_Click(object sender, RoutedEventArgs e)
    {
        SwitchRightTab(showPreview: false);
        SkeletonTabView.ScrollToTop();
    }

    private void SeverityBadgeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPlan.Risks.Count == 0 && _missingPresetIds.Count == 0) return;
        SwitchRightTab(showPreview: false);
        if (_currentPlan.Risks.Any(r => r.Severity == RiskSeverity.Warning))
        {
            _warningsExpanded = true;
            SoftWarningsListPanel.Visibility = Visibility.Visible;
            int wCount = _currentPlan.Risks.Count(r => r.Severity == RiskSeverity.Warning);
            ToggleWarningsText.Text = $"⚠ {wCount} 条提醒（点此收起） ▴";
            ToggleWarningsBtn.ToolTip = ToggleWarningsText.Text;
        }
        SkeletonTabView.ScrollToTop();
    }

    private void ToggleWarningsBtn_Click(object sender, RoutedEventArgs e)
    {
        _warningsExpanded = !_warningsExpanded;
        SoftWarningsListPanel.Visibility = _warningsExpanded ? Visibility.Visible : Visibility.Collapsed;
        var warnings = _currentPlan.Risks.Where(r => r.Severity == RiskSeverity.Warning).ToList();
        if (warnings.Count > 0)
        {
            ToggleWarningsText.Text = _warningsExpanded
                ? $"⚠ {warnings.Count} 条提醒（点此收起） ▴"
                : $"⚠ {warnings.Count} 条提醒：{warnings[0].Title} ▾";
            ToggleWarningsBtn.ToolTip = ToggleWarningsText.Text;
        }
    }

    private void ToggleExtrasBtn_Click(object sender, RoutedEventArgs e)
    {
        _extrasExpanded = !_extrasExpanded;
        ExtrasBodyPanel.Visibility = _extrasExpanded ? Visibility.Visible : Visibility.Collapsed;
        var parts = new List<string>();
        if (_currentPlan.Complements.Count > 0) parts.Add($"🧩 补卡推荐 ({_currentPlan.Complements.Count})");
        if (_currentPlan.HasApplicableModifierPatch) parts.Add("⚙ 补丁压缩");
        ToggleExtrasText.Text = string.Join(" · ", parts) + (_extrasExpanded ? " ▴" : " ▾");
        ToggleExtrasBtn.ToolTip = ToggleExtrasText.Text;
    }

    private static List<string> ExtractVariablesFromText(string text)
    {
        var temp = new PromptItem { Content = text };
        return temp.ExtractVariables();
    }

    private void GoalBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        GoalPlaceholder.Visibility = string.IsNullOrWhiteSpace(GoalBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        if (!IsLoaded) return;
        if (_previewManuallyEdited)
            _planDriftedSinceManualEdit = true;
        RecomputePlan(refreshCatalog: false);
    }

    private void PlanOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressOptionEvents) return;
        if (_previewManuallyEdited && !ConfirmDiscardManualPreviewEdit("修改合体选项"))
        {
            if (sender is CheckBox cb)
            {
                _suppressOptionEvents = true;
                cb.IsChecked = cb.IsChecked != true;
                _suppressOptionEvents = false;
            }
            return;
        }
        _previewManuallyEdited = false;
        _planDriftedSinceManualEdit = false;
        ResetPreviewBtn.Visibility = Visibility.Collapsed;
        RecomputePlan(refreshCatalog: false);
    }

    private void PreviewBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_suppressPreviewSync && IsLoaded)
            _previewManuallyEdited = true;
        UpdatePreviewMetaAndButtons();
    }

    private void ResetPreviewBtn_Click(object sender, RoutedEventArgs e)
    {
        _previewManuallyEdited = false;
        _planDriftedSinceManualEdit = false;
        ManualDriftBorder.Visibility = Visibility.Collapsed;
        _suppressPreviewSync = true;
        PreviewBox.Text = _currentPlan.Step1MergedText;
        _suppressPreviewSync = false;
        UpdatePreviewMetaAndButtons();
    }

    // ==================== Footer: Save Preset, Save Card, Launch ====================

    private void OpenSavePresetBar_Click(object sender, RoutedEventArgs e)
    {
        if (_selected.Count == 0) return;
        PresetNameBox.Text = string.IsNullOrWhiteSpace(_activePresetName)
            ? string.Join(" → ", _currentPlan.Steps.Take(2).Select(s => s.Label))
            : _activePresetName;
        SavePresetBar.Visibility = Visibility.Visible;
        PresetNameBox.Focus();
        PresetNameBox.SelectAll();
    }

    private void PresetNameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ConfirmSavePreset_Click(sender, e);
        }
    }

    private void CancelSavePreset_Click(object sender, RoutedEventArgs e)
        => SavePresetBar.Visibility = Visibility.Collapsed;

    private void ConfirmSavePreset_Click(object sender, RoutedEventArgs e)
    {
        if (_selected.Count == 0 || _currentPlan.Steps.Count == 0)
        {
            SavePresetBar.Visibility = Visibility.Collapsed;
            MessageBox.Show(this, "当前未选中任何卡片，无法保存空白连招预设。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var name = (PresetNameBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show(this, "请先填写连招预设名称。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_queuePayload.Presets.Any(p => p.IsBuiltIn && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, $"「{name}」与内置预设重名，请换一个自定义名称。", "名称冲突", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var ids = _currentPlan.Steps.SelectMany(s => s.PromptIds).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0)
        {
            SavePresetBar.Visibility = Visibility.Collapsed;
            MessageBox.Show(this, "未找到可保存的有效卡片编号。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var desc = string.Join(" → ", _currentPlan.Steps.Select(s => $"Step {s.StepNumber}({s.BucketLabel}) {s.Label}"));
        var existing = _queuePayload.Presets.FirstOrDefault(p => !p.IsBuiltIn && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            var removedRefs = existing.PromptIds
                .Where(oldId => !ids.Contains(oldId, StringComparer.OrdinalIgnoreCase))
                .ToList();
            var removedHint = removedRefs.Count > 0
                ? $"\n覆盖后将移除原有卡片引用：{string.Join("、", removedRefs)}"
                : string.Empty;
            var confirmOverwrite = MessageBox.Show(this,
                $"已存在同名自定义预设「{existing.Name}」。{removedHint}\n\n确定用当前卡片组合覆盖它吗？",
                "确认覆盖预设", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirmOverwrite != MessageBoxResult.Yes) return;
        }

        PlaybookPreset? added = null;
        string? prevDesc = existing?.Description;
        List<string>? prevIds = existing is not null ? new List<string>(existing.PromptIds) : null;
        string? prevUpdatedAt = existing?.UpdatedAt;
        if (existing is not null)
        {
            existing.PromptIds = ids;
            existing.Description = desc;
            existing.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        }
        else
        {
            added = new PlaybookPreset
            {
                Id = "custom-" + Guid.NewGuid().ToString("N")[..8],
                Name = name,
                Description = desc,
                PromptIds = ids,
                IsBuiltIn = false,
                UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };
            _queuePayload.Presets.Add(added);
        }

        if (!TryPersistQueueSafe())
        {
            if (added is not null) _queuePayload.Presets.Remove(added);
            else if (existing is not null && prevIds is not null)
            {
                existing.PromptIds = prevIds;
                existing.Description = prevDesc ?? string.Empty;
                existing.UpdatedAt = prevUpdatedAt ?? string.Empty;
            }
            MessageBox.Show(this, "保存预设失败（队列文件锁忙或磁盘异常），请稍后重试。", "保存失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _missingPresetIds.Clear();
        _missingPresetSourceName = string.Empty;
        MissingPresetBorder.Visibility = Visibility.Collapsed;
        var savedPreset = existing ?? added!;
        _activePresetId = savedPreset.Id;
        _activePresetName = savedPreset.Name;
        SavePresetBar.Visibility = Visibility.Collapsed;
        RebuildPresetsStrip();
    }

    private void SaveStep1AsCard_Click(object sender, RoutedEventArgs e)
    {
        var text = (PreviewBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        _saveStep1AsCardRequested = !_saveStep1AsCardRequested;
        SaveCardBtn.Content = _saveStep1AsCardRequested ? "✓ 启动时另存" : "📥 另存卡";
        SaveCardBtn.Foreground = _saveStep1AsCardRequested
            ? CreateBrush(129, 201, 149)
            : (Brush)FindResource("TextSecondary");
    }

    private void LaunchPlaybook(bool autoPaste, bool fillVars)
    {
        var text = (PreviewBox.Text ?? string.Empty).Trim();
        if (_currentPlan.Steps.Count == 0 || string.IsNullOrWhiteSpace(text)) return;

        if (_previewManuallyEdited && _planDriftedSinceManualEdit)
        {
            var confirmDrift = MessageBox.Show(this,
                "你刚才修改了「本次目的」，但 Step 1 正文保留了你之前手动微调的版本（未包含新目的）。\n点「是」按当前手动正文启动；点「否」先回去同步重置。",
                "正文与目标不一致提醒", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirmDrift != MessageBoxResult.Yes)
            {
                SwitchRightTab(showPreview: true);
                return;
            }
        }

        if (_currentPlan.MaxSeverity == RiskSeverity.Danger)
        {
            var dangerLines = string.Join("\n",
                _currentPlan.Risks.Where(r => r.Severity == RiskSeverity.Danger).Select(r => $"• {r.Title}"));
            var confirm = MessageBox.Show(this,
                $"当前组合存在以下高危冲突（系统已尽量拆成独立步骤）：\n\n{dangerLines}\n\n确定继续启动吗？",
                "高危组合确认", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
        }

        if (_saveStep1AsCardRequested)
        {
            var step1 = _currentPlan.Steps.FirstOrDefault();
            var defaultTitle = step1 is not null ? $"合体：{step1.Label}" : "自定义合体提示词";
            var cls = PromptClassifier.Classify(defaultTitle, text);
            SavedStep1Card = new PromptItem
            {
                Title = defaultTitle,
                Category = cls.Category,
                Summary = $"由连招编排台合成保存（源卡：{string.Join(" + ", step1?.PromptIds ?? new List<string>())}）",
                Content = text,
                Source = "连招合成保存",
                ModelHint = "通用",
                Tags = new List<string> { "连招合体" }
            };
        }

        var runName = !string.IsNullOrWhiteSpace(_activePresetName)
            ? _activePresetName
            : (!string.IsNullOrWhiteSpace(GoalBox.Text) ? GoalBox.Text.Trim() : (_currentPlan.Steps.FirstOrDefault()?.Label ?? "自定义连招"));
        if (runName.Length > 22) runName = runName[..22] + "…";

        var run = new ActivePlaybookRun
        {
            Name = runName,
            Goal = (GoalBox.Text ?? string.Empty).Trim(),
            StartedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Steps = _currentPlan.Steps.Select((s, idx) => new PlaybookStepRecord
            {
                Label = s.Label,
                Bucket = s.Bucket,
                PromptIds = new List<string>(s.PromptIds),
                MergedText = idx == 0 ? text : s.MergedText,
                Reason = s.Reason,
                Completed = false
            }).ToList()
        };

        ResultRun = run;
        LaunchText = text;
        ShouldAutoPaste = autoPaste;
        NeedsVariableFill = fillVars;
        DialogResult = true;
    }

    private void CopyStep1Btn_Click(object sender, RoutedEventArgs e) => LaunchPlaybook(autoPaste: false, fillVars: false);
    private void FillVarsStep1Btn_Click(object sender, RoutedEventArgs e) => LaunchPlaybook(autoPaste: false, fillVars: true);
    private void PasteStep1Btn_Click(object sender, RoutedEventArgs e) => LaunchPlaybook(autoPaste: true, fillVars: false);

    private void OpenStyleGalleryBtn_Click(object sender, RoutedEventArgs e)
    {
        var firstDesign = _selected.FirstOrDefault(StyleGalleryCatalog.IsDesignStylePrompt);
        var win = new StyleGalleryWindow(
            PromptStore.ResolveProjectBaseDir(),
            pickMode: false,
            initialGroup: StyleGalleryCatalog.RecommendInitialGroup(firstDesign))
        {
            Owner = this
        };
        win.ShowDialog();
    }

    private static Color GetLayerAccentColor(ComposeLayerKey key) => key switch
    {
        ComposeLayerKey.Calibration => Color.FromRgb(138, 180, 248),    // 0 Google Blue (#8AB4F8)
        ComposeLayerKey.Contract => Color.FromRgb(120, 217, 236),       // 1 Google Cyan (#78D9EC)
        ComposeLayerKey.ExecuteCore => Color.FromRgb(253, 214, 99),     // 2 Google Yellow (#FDD663)
        ComposeLayerKey.ExecuteModifier => Color.FromRgb(129, 201, 149),// 2+ Google Green (#81C995)
        ComposeLayerKey.ExecuteMedia => Color.FromRgb(197, 138, 249),   // 2🎬 Gemini Lavender (#C58AF9)
        ComposeLayerKey.Critique => Color.FromRgb(242, 139, 130),       // 3 Google Red (#F28B82)
        _ => Color.FromRgb(128, 203, 196)                               // 4 Google Teal (#80CBC4)
    };

    private static SolidColorBrush CreateBrush(byte r, byte g, byte b, byte alpha = 255)
    {
        var br = new SolidColorBrush(Color.FromArgb(alpha, r, g, b));
        br.Freeze();
        return br;
    }
}
