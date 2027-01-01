using System.Windows;
using System.Windows.Controls;
using PromptDrawer.Models;
using PromptDrawer.Services;

namespace PromptDrawer.Views;

public partial class VariableFillWindow : Window
{
    private readonly PromptItem _item;
    private readonly string _baseDir;
    private readonly List<(string Name, TextBox Box)> _inputs = new();
    private (string Name, TextBox Box)? _primaryStyleSlot;
    public string RenderedText { get; private set; } = string.Empty;
    public bool ShouldAutoPaste { get; private set; }

    public VariableFillWindow(PromptItem item, string? baseDir = null)
    {
        InitializeComponent();
        _item = item;
        _baseDir = string.IsNullOrWhiteSpace(baseDir) ? PromptStore.ResolveProjectBaseDir() : baseDir;
        PromptTitleText.Text = $"⚡ 填参复用：{item.Title}";

        var vars = item.ExtractVariables();
        bool hasAnyStyleSlot = false;
        foreach (var v in vars)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            bool isStyleSlot = StyleGalleryCatalog.IsStyleVariableName(v);
            if (isStyleSlot) hasAnyStyleSlot = true;

            var tb = new TextBox
            {
                Style = (Style)FindResource("DarkTextBox"),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 150,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            tb.TextChanged += (_, _) => RebuildPreview();

            if (isStyleSlot)
            {
                var labelRow = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                var pickBtn = new Button
                {
                    Content = "🖼 看图选流派",
                    Style = (Style)FindResource("AmberBtn"),
                    Padding = new Thickness(8, 2.5, 8, 2.5),
                    FontSize = 11,
                    Margin = new Thickness(8, 0, 0, 0),
                    ToolTip = "打开 8 大美化流派实景图鉴，点击卡片自动填入此槽位"
                };
                var slotName = v;
                pickBtn.Click += (_, _) => OpenStylePickerForSlot(slotName, tb);
                DockPanel.SetDock(pickBtn, Dock.Right);
                labelRow.Children.Add(pickBtn);

                labelRow.Children.Add(new TextBlock
                {
                    Text = $"{{{{{v}}}}}",
                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(168, 199, 250)),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                });
                panel.Children.Add(labelRow);
                _primaryStyleSlot ??= (v, tb);
            }
            else
            {
                panel.Children.Add(new TextBlock
                {
                    Text = $"{{{{{v}}}}}",
                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(168, 199, 250)),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 3)
                });
            }

            panel.Children.Add(tb);
            FieldsPanel.Children.Add(panel);
            _inputs.Add((v, tb));
        }

        if (hasAnyStyleSlot || StyleGalleryCatalog.IsDesignStylePrompt(item))
        {
            StyleGalleryHeaderBtn.Visibility = Visibility.Visible;
            StyleGalleryHeaderBtn.ToolTip = _primaryStyleSlot is not null
                ? "查看 8 大美化流派实景对照图，点选即可自动填入流派槽位"
                : "查看 8 大美化流派实景对照图（可放大看图并复制流派编号）";
        }

        RebuildPreview();
        SourceInitialized += (_, _) => Win32Helper.ApplyDarkTitleBar(this);
        Loaded += (_, _) => _inputs.FirstOrDefault().Box?.Focus();
    }

    private void StyleGalleryHeaderBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_primaryStyleSlot is { } slot)
        {
            OpenStylePickerForSlot(slot.Name, slot.Box);
            return;
        }

        var win = new StyleGalleryWindow(
            _baseDir,
            pickMode: false,
            initialGroup: StyleGalleryCatalog.RecommendInitialGroup(_item))
        {
            Owner = this
        };
        win.ShowDialog();
    }

    private void OpenStylePickerForSlot(string slotName, TextBox targetBox)
    {
        var win = new StyleGalleryWindow(
            _baseDir,
            pickMode: true,
            initialGroup: StyleGalleryCatalog.RecommendInitialGroup(_item),
            initialSelectionText: targetBox.Text,
            slotLabel: slotName)
        {
            Owner = this
        };

        if (win.ShowDialog() == true && !string.IsNullOrWhiteSpace(win.SelectedStyleText))
        {
            targetBox.Text = StyleGalleryCatalog.ApplyPickedStyle(targetBox.Text, win.SelectedStyleText);
            targetBox.CaretIndex = targetBox.Text.Length;
            targetBox.Focus();
        }
    }

    private void RebuildPreview()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, box) in _inputs)
        {
            if (!string.IsNullOrEmpty(box.Text)) map[name] = box.Text;
        }

        // Single-pass replacement prevents secondary interpolation if a user value itself contains {{...}}
        PreviewBox.Text = PromptItem.VarRegex.Replace(_item.Content, m =>
        {
            var key = m.Groups[1].Value.Trim();
            return map.TryGetValue(key, out var val) ? val : m.Value;
        });
    }

    private bool ConfirmIfUnfilled()
    {
        int unfilled = _inputs.Count(x => string.IsNullOrWhiteSpace(x.Box.Text));
        if (unfilled == 0) return true;
        var res = MessageBox.Show(this, $"还有 {unfilled} 个占位符未填写（将在正文中保留原样），确定直接复制吗？",
            "未填项提醒", MessageBoxButton.YesNo, MessageBoxImage.Question);
        return res == MessageBoxResult.Yes;
    }

    private void CopyOnlyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmIfUnfilled()) return;
        RenderedText = PreviewBox.Text;
        ShouldAutoPaste = false;
        DialogResult = true;
    }

    private void CopyAndPasteBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmIfUnfilled()) return;
        RenderedText = PreviewBox.Text;
        ShouldAutoPaste = true;
        DialogResult = true;
    }
}
