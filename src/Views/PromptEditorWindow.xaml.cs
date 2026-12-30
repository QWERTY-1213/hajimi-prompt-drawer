using System.Windows;
using PromptDrawer.Models;
using PromptDrawer.Services;

namespace PromptDrawer.Views;

public partial class PromptEditorWindow : Window
{
    private readonly PromptItem _item;
    private readonly bool _isNew;
    public PromptItem? ResultItem { get; private set; }

    public PromptEditorWindow(PromptItem item, bool isNew)
    {
        InitializeComponent();
        _item = item;
        _isNew = isNew;
        HeaderTitle.Text = isNew ? "新建提示词" : "编辑提示词";
        Title = HeaderTitle.Text;

        foreach (var cat in PromptCategories.Editable) CategoryCombo.Items.Add(cat);
        CategoryCombo.SelectedItem = PromptCategories.Editable.Contains(item.Category)
            ? item.Category
            : PromptCategories.Editable[0];

        TitleBox.Text = item.Title;
        SourceBox.Text = string.IsNullOrWhiteSpace(item.Source) ? "自建" : item.Source;
        ModelBox.Text = string.IsNullOrWhiteSpace(item.ModelHint) ? "通用" : item.ModelHint;
        TagsBox.Text = string.Join(", ", item.Tags);
        SummaryBox.Text = item.Summary;
        UrlBox.Text = item.SourceUrl;
        ContentBox.Text = item.Content;
        PinnedCheck.IsChecked = item.Pinned;

        Loaded += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(TitleBox.Text)) TitleBox.Focus();
            else ContentBox.Focus();
        };
    }

    private void PasteFromClip_Click(object sender, RoutedEventArgs e)
    {
        var clip = Win32Helper.TryGetClipboardText().Trim();
        if (string.IsNullOrWhiteSpace(clip))
        {
            MessageBox.Show(this, "当前剪贴板里没有文本。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ContentBox.Text = clip;
        if (string.IsNullOrWhiteSpace(TitleBox.Text))
        {
            var first = clip.Split('\n')[0].Trim();
            TitleBox.Text = first.Length > 28 ? first[..28] + "…" : first;
        }
        if (_isNew && string.Equals(CategoryCombo.SelectedItem?.ToString(), PromptCategories.InboxCategory, StringComparison.Ordinal))
        {
            var cls = PromptClassifier.Classify(TitleBox.Text, clip);
            if (!cls.IsFallback && PromptCategories.Editable.Contains(cls.Category))
                CategoryCombo.SelectedItem = cls.Category;
        }
    }

    private void SaveBtn_Click(object sender, RoutedEventArgs e)
    {
        var content = ContentBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(content))
        {
            MessageBox.Show(this, "提示词正文不能为空。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var title = TitleBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            var first = content.Split('\n')[0].Trim();
            title = first.Length > 28 ? first[..28] + "…" : first;
        }

        _item.Title = title;
        _item.Category = CategoryCombo.SelectedItem?.ToString() ?? PromptCategories.Editable[0];
        _item.Source = string.IsNullOrWhiteSpace(SourceBox.Text) ? "自建" : SourceBox.Text.Trim();
        _item.ModelHint = string.IsNullOrWhiteSpace(ModelBox.Text) ? "通用" : ModelBox.Text.Trim();
        _item.Summary = SummaryBox.Text.Trim();
        _item.SourceUrl = UrlBox.Text.Trim();
        _item.Content = content;
        _item.Pinned = PinnedCheck.IsChecked == true;
        _item.Tags = TagsBox.Text
            .Split(new[] { ',', '，', ' ', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _item.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

        ResultItem = _item;
        DialogResult = true;
    }
}
