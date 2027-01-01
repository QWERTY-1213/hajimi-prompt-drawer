using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PromptDrawer.Models;

public sealed class PromptItem : INotifyPropertyChanged
{
    private string _id = Guid.NewGuid().ToString("N")[..10];
    private string _title = string.Empty;
    private string _category = PromptCategories.InboxCategory;
    private string _summary = string.Empty;
    private string _content = string.Empty;
    private string _source = "自建";
    private string _sourceUrl = string.Empty;
    private string _techniqueNote = string.Empty;
    private string _modelHint = "通用";
    private List<string> _tags = new();
    private bool _pinned;
    private int _useCount;
    private string _createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    private string _updatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    private bool _isExpanded;
    private bool _isConfirmingDelete;
    private string _copyFeedback = string.Empty;
    private bool _isSelectedForCompose;
    private int _composeSelectOrder;
    private string _searchMatchBadge = string.Empty;
    private string _searchMatchReason = string.Empty;

    [JsonPropertyName("id")]
    public string Id { get => _id; set => SetField(ref _id, value); }

    [JsonPropertyName("title")]
    public string Title { get => _title; set => SetField(ref _title, value); }

    [JsonPropertyName("category")]
    public string Category
    {
        get => _category;
        set
        {
            if (SetField(ref _category, value))
                OnPropertyChanged(nameof(HasStyleGallery));
        }
    }

    [JsonPropertyName("summary")]
    public string Summary { get => _summary; set => SetField(ref _summary, value); }

    [JsonPropertyName("content")]
    public string Content
    {
        get => _content;
        set
        {
            if (SetField(ref _content, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasVariables));
                OnPropertyChanged(nameof(VariablesSummary));
                OnPropertyChanged(nameof(PreviewSnippet));
                OnPropertyChanged(nameof(IsSocialLinkCard));
                OnPropertyChanged(nameof(HasStyleGallery));
            }
        }
    }

    [JsonPropertyName("source")]
    public string Source { get => _source; set => SetField(ref _source, value ?? string.Empty); }

    [JsonPropertyName("sourceUrl")]
    public string SourceUrl
    {
        get => _sourceUrl;
        set
        {
            if (SetField(ref _sourceUrl, value ?? string.Empty))
                OnPropertyChanged(nameof(HasSourceUrl));
        }
    }

    [JsonPropertyName("techniqueNote")]
    public string TechniqueNote
    {
        get => _techniqueNote;
        set
        {
            if (SetField(ref _techniqueNote, value ?? string.Empty))
                OnPropertyChanged(nameof(HasTechniqueNote));
        }
    }

    [JsonPropertyName("modelHint")]
    public string ModelHint { get => _modelHint; set => SetField(ref _modelHint, value ?? "通用"); }

    [JsonPropertyName("tags")]
    public List<string> Tags
    {
        get => _tags;
        set
        {
            if (SetField(ref _tags, value ?? new List<string>()))
                OnPropertyChanged(nameof(TagsDisplay));
        }
    }

    [JsonPropertyName("pinned")]
    public bool Pinned { get => _pinned; set => SetField(ref _pinned, value); }

    [JsonPropertyName("useCount")]
    public int UseCount { get => _useCount; set => SetField(ref _useCount, value); }

    [JsonPropertyName("createdAt")]
    public string CreatedAt { get => _createdAt; set => SetField(ref _createdAt, value ?? string.Empty); }

    [JsonPropertyName("updatedAt")]
    public string UpdatedAt { get => _updatedAt; set => SetField(ref _updatedAt, value ?? string.Empty); }

    [JsonIgnore]
    public bool IsExpanded { get => _isExpanded; set => SetField(ref _isExpanded, value); }

    [JsonIgnore]
    public bool IsConfirmingDelete { get => _isConfirmingDelete; set => SetField(ref _isConfirmingDelete, value); }

    [JsonIgnore]
    public string CopyFeedback { get => _copyFeedback; set => SetField(ref _copyFeedback, value); }

    [JsonIgnore]
    public bool IsSelectedForCompose
    {
        get => _isSelectedForCompose;
        set
        {
            if (SetField(ref _isSelectedForCompose, value))
                OnPropertyChanged(nameof(ComposeSelectBadge));
        }
    }

    [JsonIgnore]
    public int ComposeSelectOrder
    {
        get => _composeSelectOrder;
        set
        {
            if (SetField(ref _composeSelectOrder, value))
                OnPropertyChanged(nameof(ComposeSelectBadge));
        }
    }

    [JsonIgnore]
    public string ComposeSelectBadge => IsSelectedForCompose
        ? (ComposeSelectOrder > 0 ? $"✓ 已选 #{ComposeSelectOrder}" : "✓ 已选")
        : "+ 选入连招";

    [JsonIgnore]
    public string SearchMatchBadge
    {
        get => _searchMatchBadge;
        set
        {
            if (SetField(ref _searchMatchBadge, value ?? string.Empty))
                OnPropertyChanged(nameof(HasSearchMatchBadge));
        }
    }

    [JsonIgnore]
    public string SearchMatchReason
    {
        get => _searchMatchReason;
        set
        {
            if (SetField(ref _searchMatchReason, value ?? string.Empty))
                OnPropertyChanged(nameof(HasSearchMatchReason));
        }
    }

    [JsonIgnore]
    public bool HasSearchMatchBadge => !string.IsNullOrWhiteSpace(SearchMatchBadge);

    [JsonIgnore]
    public bool HasSearchMatchReason => !string.IsNullOrWhiteSpace(SearchMatchReason);

    [JsonIgnore]
    public bool HasSourceUrl => !string.IsNullOrWhiteSpace(SourceUrl);

    [JsonIgnore]
    public bool HasTechniqueNote => !string.IsNullOrWhiteSpace(TechniqueNote);

    // Matches {{slot}} ONLY when not wrapped in inline backticks like `{{变量名}}`
    public static readonly Regex VarRegex = new(@"(?<!`)\{\{\s*([^{}]+?)\s*\}\}(?!`)", RegexOptions.Compiled);

    public List<string> ExtractVariables()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (Match m in VarRegex.Matches(Content ?? string.Empty))
        {
            var name = m.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(name) && seen.Add(name))
                list.Add(name);
        }
        return list;
    }

    [JsonIgnore]
    public bool HasVariables => ExtractVariables().Count > 0;

    [JsonIgnore]
    public bool IsSocialLinkCard => PromptDrawer.Services.PromptClassifier.IsBareSocialLink(Content);

    [JsonIgnore]
    public bool HasStyleGallery => PromptDrawer.Services.StyleGalleryCatalog.IsDesignStylePrompt(this);

    [JsonIgnore]
    public string VariablesSummary
    {
        get
        {
            var vars = ExtractVariables();
            return vars.Count == 0 ? string.Empty : $"含 {vars.Count} 个可填槽位: {string.Join(" / ", vars.Take(4))}";
        }
    }

    [JsonIgnore]
    public string TagsDisplay => Tags.Count == 0 ? string.Empty : string.Join(" · ", Tags.Take(5));

    [JsonIgnore]
    public string PreviewSnippet
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Summary)) return Summary;
            var clean = (Content ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return clean.Length <= 88 ? clean : clean[..88] + "…";
        }
    }

    public PromptItem Clone() => new()
    {
        Id = Id,
        Title = Title,
        Category = Category,
        Summary = Summary,
        Content = Content,
        Source = Source,
        SourceUrl = SourceUrl,
        TechniqueNote = TechniqueNote,
        ModelHint = ModelHint,
        Tags = new List<string>(Tags),
        Pinned = Pinned,
        UseCount = UseCount,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
        IsExpanded = IsExpanded
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? prop = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(prop);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public sealed class PromptStorePayload
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("updatedAt")]
    public string UpdatedAt { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    [JsonPropertyName("prompts")]
    public List<PromptItem> Prompts { get; set; } = new();
}

public sealed class AppSettings
{
    [JsonPropertyName("dockRight")]
    public bool DockRight { get; set; } = true;

    [JsonPropertyName("alwaysOnTop")]
    public bool AlwaysOnTop { get; set; } = true;

    [JsonPropertyName("autoCollapseAfterCopy")]
    public bool AutoCollapseAfterCopy { get; set; } = false;

    [JsonPropertyName("autoCollapseAfterPaste")]
    public bool AutoCollapseAfterPaste { get; set; } = true;

    [JsonPropertyName("autoCopyIncomingMobile")]
    public bool AutoCopyIncomingMobile { get; set; } = true;

    [JsonPropertyName("watchFeishuInbox")]
    public bool WatchFeishuInbox { get; set; } = false;

    [JsonPropertyName("drawerWidth")]
    public double DrawerWidth { get; set; } = 480;

    [JsonPropertyName("pillTopRatio")]
    public double PillTopRatio { get; set; } = 0.34;

    [JsonPropertyName("lanPort")]
    public int LanPort { get; set; } = 18765;

    [JsonPropertyName("feishuInboxPath")]
    public string FeishuInboxPath { get; set; } = string.Empty;

    [JsonPropertyName("nodeExePath")]
    public string NodeExePath { get; set; } = "node";

    [JsonPropertyName("aiSearchProvider")]
    public string AiSearchProvider { get; set; } = "auto";

    [JsonPropertyName("aiSearchModel")]
    public string AiSearchModel { get; set; } = string.Empty;

    [JsonPropertyName("aiSearchEndpoint")]
    public string AiSearchEndpoint { get; set; } = string.Empty;

    [JsonPropertyName("aiSearchApiKeyEnvVar")]
    public string AiSearchApiKeyEnvVar { get; set; } = string.Empty;

    [JsonPropertyName("aiSearchTimeoutSeconds")]
    public int AiSearchTimeoutSeconds { get; set; } = 15;

    [JsonPropertyName("aiSearchConsentedEndpoints")]
    public List<string> AiSearchConsentedEndpoints { get; set; } = new();
}

public sealed class SocialExtractResult
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("extractedText")]
    public string ExtractedText { get; set; } = string.Empty;

    [JsonPropertyName("candidates")]
    public List<SocialCandidate> Candidates { get; set; } = new();

    [JsonPropertyName("warning")]
    public string Warning { get; set; } = string.Empty;

    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;
}

public sealed class SocialCandidate
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
}

public static class PromptCategories
{
    public const string InboxCategory = "📥 抖音/B站与自建";
    public const string ReviewPlanCategory = "🧭 复盘与规划";
    public const string DesignCategory = "🎨 美化设计";

    public static readonly string[] All =
    {
        "全部",
        "★ 置顶",
        "🧠 推理与深度分析",
        "🧩 上下文与Agent",
        ReviewPlanCategory,
        "💻 编程与审查",
        DesignCategory,
        "✍️ 写作与去AI味",
        "🎬 生图与视频",
        "🔍 调研与核验",
        "⚙️ 提示词元工程",
        InboxCategory
    };

    public static readonly string[] Editable =
    {
        InboxCategory,
        "🧠 推理与深度分析",
        "🧩 上下文与Agent",
        ReviewPlanCategory,
        "💻 编程与审查",
        DesignCategory,
        "✍️ 写作与去AI味",
        "🎬 生图与视频",
        "🔍 调研与核验",
        "⚙️ 提示词元工程"
    };
}

// ==================== Workflow Playbook & Compose Models ====================

public enum PromptStage
{
    Calibration = 0, // 选型 / 现实约束校准
    Contract = 1,    // 契约 / 规划拓扑
    Execute = 2,     // 执行 / 生成 / 精讲 / 润色
    Critique = 3,    // 独立红队 / 审稿 / 代码审查 / 交叉核验
    PostMortem = 4   // 完工后验尸 / 复盘沉淀
}

public enum ComposeLayerKey
{
    Calibration = 0,
    Contract = 1,
    ExecuteCore = 2,
    ExecuteModifier = 3,
    ExecuteMedia = 4,
    Critique = 5,
    PostMortem = 6
}

public sealed record ComposeLayerMeta(
    ComposeLayerKey Key,
    string Badge,
    string ShortName,
    string FullTitle,
    string RoleHint,
    string BucketHint,
    PromptStage Stage);

public enum PromptMode
{
    Standard,
    MultiTurnGate,     // 多轮逐问 / 每次只提1题
    AdversarialReview, // 红队 / 敌意审稿 / Diff 挑错
    PureModifier,      // 纯修饰通道（去AI味 / 省Token / 防注入）
    StrictFormat,      // 严格结构化输出（如纯 JSON Schema）
    MediaGen,          // 生图 / 视频 / 音频生成
    PostMortem         // 事后验尸 / 复盘沉淀
}

public enum RiskSeverity
{
    Safe = 0,
    Warning = 1,
    Danger = 2
}

public enum StepBucketKind
{
    MergeNow = 0,      // 本轮合体（可安全融合，只复制 1 次）
    NextTurn = 1,      // 下一轮接力（避免同轮打架/自审手软）
    AfterComplete = 2  // 完工后触发（避免开工前无“尸体”废 Token）
}

public sealed record PromptWorkflowProfile(
    PromptStage Stage,
    PromptMode Mode,
    string Axis,
    string StageShortLabel,
    string? ShortModifierPatch = null);

public sealed record ComposeRiskNotice(
    RiskSeverity Severity,
    string Code,
    string Title,
    string Detail,
    string ActionHint);

public sealed class PlannedStep
{
    public int StepNumber { get; set; }
    public StepBucketKind Bucket { get; set; }
    public string BucketLabel { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public List<string> PromptIds { get; set; } = new();
    public List<PromptItem> Prompts { get; set; } = new();
    public string MergedText { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public sealed record ComplementarySuggestion(
    PromptItem Prompt,
    string Reason,
    PromptStage TargetStage);

public sealed record DuplicateVariableNotice(
    string VariableName,
    IReadOnlyList<string> SourceTitles);

public sealed class WorkflowPlanResult
{
    public RiskSeverity MaxSeverity { get; set; } = RiskSeverity.Safe;
    public bool WasReordered { get; set; }
    public string ReorderSummary { get; set; } = string.Empty;
    public List<ComposeRiskNotice> Risks { get; set; } = new();
    public List<PlannedStep> Steps { get; set; } = new();
    public List<ComplementarySuggestion> Complements { get; set; } = new();
    public List<DuplicateVariableNotice> DuplicateVariables { get; set; } = new();
    public bool HasApplicableModifierPatch { get; set; }
    public string Step1MergedText => Steps.FirstOrDefault()?.MergedText ?? string.Empty;
}

public sealed class PlaybookStepRecord
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("bucket")]
    public StepBucketKind Bucket { get; set; } = StepBucketKind.MergeNow;

    [JsonPropertyName("promptIds")]
    public List<string> PromptIds { get; set; } = new();

    [JsonPropertyName("mergedText")]
    public string MergedText { get; set; } = string.Empty;

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;

    [JsonPropertyName("completed")]
    public bool Completed { get; set; }
}

public sealed class PlaybookPreset
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("promptIds")]
    public List<string> PromptIds { get; set; } = new();

    [JsonPropertyName("isBuiltIn")]
    public bool IsBuiltIn { get; set; }

    [JsonPropertyName("updatedAt")]
    public string UpdatedAt { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
}

public sealed class ActivePlaybookRun
{
    [JsonPropertyName("runId")]
    public string RunId { get; set; } = Guid.NewGuid().ToString("N")[..8];

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("goal")]
    public string Goal { get; set; } = string.Empty;

    [JsonPropertyName("startedAt")]
    public string StartedAt { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    [JsonPropertyName("steps")]
    public List<PlaybookStepRecord> Steps { get; set; } = new();

    [JsonIgnore]
    public int CompletedCount => Steps.Count(s => s.Completed);

    [JsonIgnore]
    public PlaybookStepRecord? NextPendingStep => Steps.FirstOrDefault(s => !s.Completed);

    [JsonIgnore]
    public int NextPendingIndex => Steps.FindIndex(s => !s.Completed);
}

public sealed class ComposeQueuePayload
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("updatedAt")]
    public string UpdatedAt { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    [JsonPropertyName("activeRun")]
    public ActivePlaybookRun? ActiveRun { get; set; }

    [JsonPropertyName("presets")]
    public List<PlaybookPreset> Presets { get; set; } = new();
}
