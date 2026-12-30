using System.Windows;
using System.Windows.Controls;
using PromptDrawer.Models;

namespace PromptDrawer.Views;

public partial class VariableFillWindow : Window
{
    private readonly PromptItem _item;
    private readonly List<(string Name, TextBox Box)> _inputs = new();
    public string RenderedText { get; private set; } = string.Empty;
    public bool ShouldAutoPaste { get; private set; }

    public VariableFillWindow(PromptItem item)
    {
        InitializeComponent();
        _item = item;
        PromptTitleText.Text = $"⚡ 填参复用：{item.Title}";

        var vars = item.ExtractVariables();
        foreach (var v in vars)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            panel.Children.Add(new TextBlock
            {
                Text = $"{{{{{v}}}}}",
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(168, 199, 250)),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 3)
            });

            var tb = new TextBox
            {
                Style = (Style)FindResource("DarkTextBox"),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 84,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            tb.TextChanged += (_, _) => RebuildPreview();
            panel.Children.Add(tb);
            FieldsPanel.Children.Add(panel);
            _inputs.Add((v, tb));
        }

        RebuildPreview();
        Loaded += (_, _) => _inputs.FirstOrDefault().Box?.Focus();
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
