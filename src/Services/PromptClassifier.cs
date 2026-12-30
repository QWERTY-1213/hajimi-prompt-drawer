using System.Text.RegularExpressions;
using PromptDrawer.Models;

namespace PromptDrawer.Services;

public sealed record ClassificationResult(
    string Category,
    int Score,
    bool IsFallback,
    string MatchedSummary);

public sealed record SplitPromptDraft(
    int Index,
    string SuggestedTitle,
    string Content,
    ClassificationResult Classification);

public sealed record MultiPromptSplitResult(
    IReadOnlyList<SplitPromptDraft> Items,
    bool HasCollectionCue,
    bool ShouldAutoSplit);

/// <summary>
/// Zero-dependency, deterministic weighted classifier & numbered multi-prompt splitter.
/// Single source of truth used across SocialImport, Clipboard quick-save, Mobile/Feishu sync,
/// and CLI `--reclassify-inbox`.
/// </summary>
public static class PromptClassifier
{
    private const int MinClassifyScore = 4;

    private sealed record KeywordRule(string Token, int Weight, bool IsAsciiWord, Regex? WordRegex);
    private sealed record CategoryRuleSet(string Category, KeywordRule[] Rules);

    private static readonly CategoryRuleSet[] RuleSets =
    {
        BuildRules(PromptCategories.ReviewPlanCategory,
            strong: new[]
            {
                "复盘", "人生规划", "职业规划", "年度规划", "季度规划", "精力分配", "精力配额",
                "历史包袱", "认知成本", "冗余代码", "多余步骤", "砍掉多余", "极简剪枝",
                "沉淀成项目规则", "沉淀成规则", "沉淀为规则", "post-mortem", "postmortem",
                "compounding engineering", "后悔最小化", "返工", "回滚", "二阶影响", "三阶影响",
                "二阶、三阶", "二阶三阶", "目标倒推", "现实约束", "先问底牌", "减法审计",
                "技术债清理", "死代码", "伪勤奋", "codeslop",
                "全局规划", "前沿校准", "破局重构", "不可能任务", "防作弊铁笼", "妄想式",
                "技术选型", "开源方案", "自造轮子", "降维升级", "证伪阈值", "选型铁律"
            },
            medium: new[]
            {
                "规划", "迭代", "根因", "预防", "复发", "简化方案", "删减", "剪枝", "取舍",
                "优先级", "里程碑", "时间管理", "机会成本", "底线", "可逆性", "长期维护成本",
                "精简", "停工", "抉择", "减法"
            }),

        BuildRules("🧩 上下文与Agent",
            strong: new[]
            {
                "agent", "subagent", "子代理", "mcp", "skill", "skills", "claude.md", "agents.md",
                "context engineering", "上下文工程", "工作流编排", "多智能体", "multi-agent",
                "tool calling", "工具调用", "长期记忆", "prompt injection", "提示词注入",
                "消毒隔离", "harness", "cursorrules", "agentic", "hook"
            },
            medium: new[]
            {
                "工作流", "workflow", "自动化", "编排", "上下文", "token", "工具链",
                "系统提示", "system prompt", "智能体", "记忆库", "memory"
            }),

        BuildRules(PromptCategories.DesignCategory,
            strong: new[]
            {
                "美化设计", "界面美化", "界面设计", "ui美化", "ui设计", "网页美化", "网页设计",
                "wpf界面", "wpf 界面", "桌面界面", "客户端界面", "小程序界面", "视觉设计",
                "交互设计", "视觉规范", "视觉dna", "视觉宪法", "design tokens", "design token",
                "设计系统", "design system", "oklch", "反ai模板", "廉价ai模板", "模板味",
                "卡片汤", "no card soup", "anti-slop", "无痛整容", "存量翻新", "impeccable",
                "视觉红队", "视觉走查", "ui走查", "微交互", "弹簧动效", "liquid glass",
                "material 3", "bento", "瑞士网格", "暖纸报刊", "新粗野", "neo-brutalism",
                "brutalism", "broadsheet", "海报设计", "海报排版", "封面设计", "封面排版",
                "封面图设计", "封面图美化", "高点击封面", "信息图", "网格留白", "截图美化", "截图精修", "精修截图",
                "图片精修", "图片美化", "多图统一", "数据可视化", "图表美化", "echarts",
                "mermaid", "mermaid美化", "mermaid图", "架构图美化", "流程图美化", "svg图标", "svg架构图",
                "数据墨水比", "视频包装", "remotion", "manim", "调色参数", "调色规范",
                "字幕排版", "字幕美学", "ppt美化", "slidev", "marp", "文档排版", "版式设计",
                "shader", "webgl", "three.js", "品牌vi", "空间视觉", "触控安全区", "高dpi"
            },
            medium: new[]
            {
                "美化", "界面", "配色方案", "配色", "色板", "字阶", "留白", "排版", "版式",
                "视觉层级", "对比度", "wcag", "动效", "圆角", "流派", "审美", "去土味",
                "影调", "调色", "质感", "前端设计", "界面翻新", "图标集", "精修", "海报", "架构图", "流程图"
            }),

        BuildRules("💻 编程与审查",
            strong: new[]
            {
                "代码审查", "code review", "pr审查", "pull request", "git diff", "git 历史", "git历史",
                "重构", "debug", "调试", "报错", "堆栈", "stack trace", "单元测试", "回归测试",
                "sql", "数据库", "架构设计", "接口设计", "api设计", "算法", "前端", "后端",
                "typescript", "python", "c#", "react", "docker", "性能优化", "内存泄漏",
                "竞态", "四段契约", "out of scope", "done-when"
            },
            medium: new[]
            {
                "代码", "bug", "pr", "git", "wpf", "函数", "模块", "编译", "脚本", "软件", "开发",
                "工程", "编程", "技术栈", "验收标准", "测试用例", "api"
            }),

        BuildRules("🎬 生图与视频",
            strong: new[]
            {
                "生图", "文生图", "图生图", "midjourney", "stable diffusion", "flux",
                "nano banana", "seedream", "可灵", "kling", "veo", "sora", "runway",
                "分镜", "运镜", "景别", "打光", "构图", "摄影棚", "角色一致性",
                "语音旁白", "配乐", "tts", "lyria", "封面图", "插画"
            },
            medium: new[]
            {
                "画面", "光影", "镜头", "电影感", "画风", "配色", "像素", "16:9", "9:16",
                "4k", "质感", "视觉", "视频生成", "剪辑", "bgm", "参考图"
            }),

        BuildRules("✍️ 写作与去AI味",
            strong: new[]
            {
                "去ai味", "去 ai 味", "ai味儿", "润色", "改写", "口播稿", "短视频脚本",
                "爆款标题", "公众号", "小红书", "推文", "公文", "邮件改写", "文风",
                "叙事", "金句", "黄金3秒", "完播率", "降重", "播客脚本"
            },
            medium: new[]
            {
                "文案", "写作", "文章", "段落", "表达", "语气", "开头", "钩子",
                "读者", "口语化", "故事", "稿件"
            }),

        BuildRules("🔍 调研与核验",
            strong: new[]
            {
                "深度调研", "deep research", "事实核查", "fact check", "信源核验", "一手信源",
                "文献综述", "论文精读", "财报分析", "竞品分析", "行业研究", "研报",
                "数据核验", "口径核验", "引用溯源", "幻觉检测"
            },
            medium: new[]
            {
                "调研", "检索", "信源", "参考文献", "数据表", "csv", "财务", "论文",
                "报告", "证据链", "核实", "时效", "财报"
            }),

        BuildRules("⚙️ 提示词元工程",
            strong: new[]
            {
                "提示词元工程", "meta prompt", "元提示词", "提示词优化", "prompt优化",
                "洗稿提纯", "提示词重构", "提示词评测", "prompt eval", "few-shot",
                "模板化", "槽位化", "角色设定框架", "提示词框架", "元提示"
            },
            medium: new[]
            {
                "提示词模板", "prompt template", "占位符", "输出约束", "结构化提示词",
                "打磨提示词", "提示词库"
            }),

        BuildRules("🧠 推理与深度分析",
            strong: new[]
            {
                "第一性原理", "红队", "压力测试", "反阿谀", "敌意审稿", "苏格拉底",
                "思维对练", "反事实", "承重假设", "最强反对者", "批判性思维",
                "逻辑漏洞", "辩证", "决策树", "贝叶斯", "费曼", "主动回忆",
                "闪卡", "跨领域", "解释阶梯"
            },
            medium: new[]
            {
                "推理", "深度分析", "底层需求", "底层逻辑", "本质原因", "反例",
                "假设", "边界情况", "论证", "漏洞", "本质", "思维模型"
            })
    };

    private static readonly Regex StripUrlRegex = new(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex StripDouyinNoiseRegex = new(
        @"(复制此链接，打开Dou音搜索，直接观看视频！|^\d+\.\d+[ \t]+(?=[^\n]*[@/:])[A-Za-z0-9@/:._\- \t]{3,36}$)",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex NumberedLineRegex = new(
        @"^([ \t]*)(?:(?:第\s*)?(\d{1,2})\s*([\.、\)）:：])(?![0-9])\s*|([①②③④⑤⑥⑦⑧⑨⑩⑪⑫⑬⑭⑮⑯⑰⑱⑲⑳])\s*)(.+?)\s*$",
        RegexOptions.Compiled);

    private static readonly Regex CollectionCueRegex = new(
        @"(?:(?:\d+|[二两三四五六七八九十百几多]+)\s*(?:个|条|句|套|款|招).{0,12}(?:提示词|prompt|指令|模板|技巧))|(?:(?:提示词|prompt).{0,8}(?:合集|汇总|清单|大全|收藏|分享))|(?:最爱说.{0,10}prompt)|(?:\btop\s+\d+\s+prompts?\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SinglePromptPreambleCueRegex = new(
        @"(?:按以下|按下面|按顺序|依次输出|输出格式|步骤如下|要求如下|硬性约束|请按以下|必须包含以下|严格执行以下|<[a-z][a-z0-9_]{1,28}>)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StandaloneXmlTagLineRegex = new(
        @"^\s*</?[a-z][a-z0-9_]{1,28}>\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex TrailingSocialTagLineRegex = new(
        @"^(?:[#@][\p{L}\p{N}_\-]+[\p{P}\p{S}]*\s*)+$",
        RegexOptions.Compiled);

    private static readonly string CircledDigits = "①②③④⑤⑥⑦⑧⑨⑩⑪⑫⑬⑭⑮⑯⑰⑱⑲⑳";

    private static CategoryRuleSet BuildRules(string category, string[] strong, string[] medium)
    {
        // Order longest tokens first so substring subsumption checks work cleanly
        var list = new List<KeywordRule>(strong.Length + medium.Length);
        foreach (var t in strong.OrderByDescending(s => s.Length)) list.Add(MakeRule(t, 4));
        foreach (var t in medium.OrderByDescending(s => s.Length)) list.Add(MakeRule(t, 2));
        return new CategoryRuleSet(category, list.ToArray());
    }

    private static KeywordRule MakeRule(string token, int weight)
    {
        var lower = token.ToLowerInvariant();
        bool pureAsciiWord = lower.Length > 0 && lower.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '.' || c == ' ');
        Regex? rx = null;
        if (pureAsciiWord)
        {
            var escaped = Regex.Escape(lower);
            rx = new Regex($@"(?<![a-z0-9]){escaped}(?![a-z0-9])", RegexOptions.Compiled);
        }
        return new KeywordRule(lower, weight, pureAsciiWord, rx);
    }

    private static bool MatchesRule(string loweredText, KeywordRule rule)
    {
        if (string.IsNullOrEmpty(loweredText)) return false;
        return rule.IsAsciiWord && rule.WordRegex is not null
            ? rule.WordRegex.IsMatch(loweredText)
            : loweredText.Contains(rule.Token, StringComparison.Ordinal);
    }

    /// <summary>
    /// Single source of truth for deciding whether content is merely an unextracted
    /// Douyin/Bilibili link/share-code rather than real prompt text that cites a URL.
    /// </summary>
    public static bool IsBareSocialLink(string? content)
    {
        if (string.IsNullOrWhiteSpace(content) || !SocialExtractor.LooksLikeSocialLink(content))
            return false;
        var normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
        var stripped = StripDouyinNoiseRegex.Replace(StripUrlRegex.Replace(normalized, " "), " ").Trim();
        return stripped.Length < 20;
    }

    public static ClassificationResult Classify(string? title, string? content, string? fallbackCategory = null)
    {
        var fallback = string.IsNullOrWhiteSpace(fallbackCategory)
            ? PromptCategories.InboxCategory
            : fallbackCategory;

        var rawTitle = (title ?? string.Empty).Trim();
        var rawContent = (content ?? string.Empty).Trim();

        if (string.IsNullOrEmpty(rawTitle) && string.IsNullOrEmpty(rawContent))
            return new ClassificationResult(fallback, 0, true, "空内容兜底");

        // Bare unextracted social links ALWAYS remain in Inbox regardless of title length
        if (IsBareSocialLink(rawContent))
            return new ClassificationResult(fallback, 0, true, "待提取链接兜底");

        var titleLower = rawTitle.ToLowerInvariant();
        var contentLower = rawContent.ToLowerInvariant();

        string bestCat = fallback;
        int bestScore = 0;
        int bestTitleHits = 0;
        int bestHitCount = 0;
        var bestHits = new List<string>();

        foreach (var set in RuleSets)
        {
            int score = 0;
            int titleHits = 0;
            var hits = new List<string>();

            foreach (var rule in set.Rules)
            {
                // Avoid double-counting shorter token subsumed by an already-matched longer token in same category
                if (hits.Any(h => h.Contains(rule.Token, StringComparison.Ordinal)))
                    continue;

                bool inTitle = MatchesRule(titleLower, rule);
                bool inContent = !inTitle && MatchesRule(contentLower, rule);
                if (inTitle)
                {
                    score += rule.Weight * 2;
                    titleHits++;
                    hits.Add(rule.Token);
                }
                else if (inContent)
                {
                    score += rule.Weight;
                    hits.Add(rule.Token);
                }
            }

            bool isBetter = score > bestScore
                            || (score == bestScore && score > 0 && titleHits > bestTitleHits)
                            || (score == bestScore && score > 0 && titleHits == bestTitleHits && hits.Count > bestHitCount);
            if (isBetter)
            {
                bestScore = score;
                bestTitleHits = titleHits;
                bestHitCount = hits.Count;
                bestCat = set.Category;
                bestHits = hits;
            }
        }

        if (bestScore < MinClassifyScore)
            return new ClassificationResult(fallback, bestScore, true, "未命中强特征，保留收件箱");

        var summary = string.Join("/", bestHits.Take(3));
        return new ClassificationResult(bestCat, bestScore, false, summary);
    }

    public static MultiPromptSplitResult AnalyzeMultiPrompts(string? title, string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return new MultiPromptSplitResult(Array.Empty<SplitPromptDraft>(), false, false);

        var rawLines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();

        // Strip trailing hashtag/@mention-only lines from the END backwards (never break mid-content!)
        while (rawLines.Count > 0)
        {
            var tail = rawLines[^1].Trim();
            if (string.IsNullOrEmpty(tail) || TrailingSocialTagLineRegex.IsMatch(tail))
                rawLines.RemoveAt(rawLines.Count - 1);
            else
                break;
        }

        // Pre-parse lines with indentation, blank-line separator, numbering & delimiter metadata
        var parsed = new List<(int Indent, string Trimmed, int Num, string Delim, string Body, bool PrecededByBlank)>(rawLines.Count);
        bool sawBlank = false;
        foreach (var rl in rawLines)
        {
            var trimmed = rl.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                sawBlank = true;
                continue;
            }
            var m = NumberedLineRegex.Match(rl);
            if (m.Success)
            {
                int indent = CountIndent(m.Groups[1].Value);
                int num = ParseItemNumber(m.Groups[2].Value, m.Groups[4].Value);
                string delim = !string.IsNullOrEmpty(m.Groups[3].Value) ? m.Groups[3].Value : "①";
                string body = m.Groups[5].Value.Trim();
                parsed.Add((indent, trimmed, num, delim, body, sawBlank));
            }
            else
            {
                parsed.Add((CountIndent(rl), trimmed, -1, string.Empty, string.Empty, sawBlank));
            }
            sawBlank = false;
        }

        var preambleLines = new List<string>();
        var rawItems = new List<(int Num, List<string> Lines)>();
        bool started = false;
        int rootIndent = 0;
        string rootDelim = string.Empty;
        int lastNum = 0;
        bool inSubList = false;
        int subLastNum = 0;
        string subDelim = string.Empty;
        bool subHadInternalBlank = false;

        for (int i = 0; i < parsed.Count; i++)
        {
            var entry = parsed[i];

            if (entry.Num > 0 && entry.Body.Length >= 1)
            {
                if (!started)
                {
                    if (entry.Num == 1)
                    {
                        started = true;
                        rootIndent = entry.Indent;
                        rootDelim = entry.Delim;
                        lastNum = 1;
                        inSubList = false;
                        subLastNum = 0;
                        subDelim = string.Empty;
                        subHadInternalBlank = false;
                        rawItems.Add((1, new List<string> { entry.Body }));
                        continue;
                    }
                }
                else
                {
                    // Any strictly deeper indentation (>= 1 space/tab beyond rootIndent) is a nested sub-item
                    if (entry.Indent > rootIndent)
                    {
                        rawItems[^1].Lines.Add(entry.Trimmed);
                        continue;
                    }

                    // A restart at `1.` inside an already-started list begins an unindented nested sub-list
                    if (entry.Num == 1)
                    {
                        inSubList = true;
                        subLastNum = 1;
                        subDelim = entry.Delim;
                        subHadInternalBlank = false;
                        rawItems[^1].Lines.Add(entry.Trimmed);
                        continue;
                    }

                    if (inSubList)
                    {
                        bool isNextTopLevel = entry.Num > lastNum && entry.Num <= lastNum + 2;
                        bool isSubContinuation = entry.Num == subLastNum + 1;

                        // Case 1: Number resets downward or jumps out of sub-list into next top-level item (e.g. sub 1,2,3 -> top 2)
                        if (isNextTopLevel && !isSubContinuation)
                        {
                            lastNum = entry.Num;
                            inSubList = false;
                            subLastNum = 0;
                            subDelim = string.Empty;
                            subHadInternalBlank = false;
                            rawItems.Add((entry.Num, new List<string> { entry.Body }));
                            continue;
                        }

                        // Case 2: Collision where entry.Num == subLastNum + 1 == lastNum + 1
                        if (isSubContinuation)
                        {
                            // A sub-list started with `1.` always takes at least `2.` unless delimiter clearly reverted to rootDelim.
                            bool delimRevertedToRoot = subDelim != rootDelim && entry.Delim == rootDelim;
                            bool cleanBlankSectionBreak = entry.PrecededByBlank && !subHadInternalBlank && subLastNum >= 2;
                            bool repeatsLater = HasLaterTopLevelNumber(parsed, i + 1, entry.Num, rootIndent);

                            if (isNextTopLevel && !repeatsLater && (delimRevertedToRoot || cleanBlankSectionBreak))
                            {
                                lastNum = entry.Num;
                                inSubList = false;
                                subLastNum = 0;
                                subDelim = string.Empty;
                                subHadInternalBlank = false;
                                rawItems.Add((entry.Num, new List<string> { entry.Body }));
                                continue;
                            }

                            if (entry.PrecededByBlank) subHadInternalBlank = true;
                            subLastNum = entry.Num;
                            rawItems[^1].Lines.Add(entry.Trimmed);
                            continue;
                        }

                        // Any other number (e.g. out-of-order sub-number) stays inside current item
                        rawItems[^1].Lines.Add(entry.Trimmed);
                        continue;
                    }

                    bool isNextCandidate = entry.Num > lastNum && entry.Num <= lastNum + 2;
                    if (isNextCandidate)
                    {
                        lastNum = entry.Num;
                        rawItems.Add((entry.Num, new List<string> { entry.Body }));
                        continue;
                    }
                }
            }

            if (!started) preambleLines.Add(entry.Trimmed);
            else if (rawItems.Count > 0) rawItems[^1].Lines.Add(entry.Trimmed);
        }

        if (rawItems.Count < 2 || rawItems.Count > 30)
            return new MultiPromptSplitResult(Array.Empty<SplitPromptDraft>(), false, false);

        var drafts = new List<SplitPromptDraft>(rawItems.Count);
        var lengths = new List<int>(rawItems.Count);

        foreach (var (num, itemLines) in rawItems)
        {
            var merged = string.Join("\n", itemLines).Trim();
            if (merged.Length < 8)
                return new MultiPromptSplitResult(Array.Empty<SplitPromptDraft>(), false, false);

            lengths.Add(merged.Length);
            var itemTitle = BuildSplitTitle(merged, num);
            var cls = Classify(itemTitle, merged);
            drafts.Add(new SplitPromptDraft(num, itemTitle, merged, cls));
        }

        lengths.Sort();
        int medianLen = lengths[lengths.Count / 2];
        if (medianLen < 12)
            return new MultiPromptSplitResult(Array.Empty<SplitPromptDraft>(), false, false);

        var preambleText = string.Join("\n", preambleLines);
        var preambleAndTitle = $"{title ?? string.Empty}\n{preambleText}";
        bool hasCollectionCue = CollectionCueRegex.IsMatch(preambleAndTitle);
        bool hasSinglePromptStepCue = SinglePromptPreambleCueRegex.IsMatch(preambleAndTitle)
                                      || StandaloneXmlTagLineRegex.IsMatch(content);
        bool shouldAutoSplit = drafts.Count >= 2 && hasCollectionCue && !hasSinglePromptStepCue;

        return new MultiPromptSplitResult(drafts, hasCollectionCue, shouldAutoSplit);
    }

    private static bool HasLaterTopLevelNumber(
        List<(int Indent, string Trimmed, int Num, string Delim, string Body, bool PrecededByBlank)> parsed,
        int startIdx,
        int targetNum,
        int rootIndent)
    {
        for (int j = startIdx; j < parsed.Count; j++)
        {
            if (parsed[j].Indent > rootIndent) continue;
            if (parsed[j].Num == targetNum) return true;
            if (parsed[j].Num == 1) return false;
        }
        return false;
    }

    private static int CountIndent(string lineOrLeading)
    {
        int count = 0;
        foreach (char c in lineOrLeading)
        {
            if (c == ' ') count++;
            else if (c == '\t') count += 2;
            else break;
        }
        return count;
    }

    private static int ParseItemNumber(string digitGroup, string circledGroup)
    {
        if (!string.IsNullOrEmpty(digitGroup) && int.TryParse(digitGroup, out int n))
            return n;
        if (!string.IsNullOrEmpty(circledGroup))
        {
            int idx = CircledDigits.IndexOf(circledGroup[0]);
            if (idx >= 0) return idx + 1;
        }
        return -1;
    }

    private static string BuildSplitTitle(string content, int index)
    {
        var firstLine = content.Split('\n')[0].Trim();
        var clause = firstLine.Split(new[] { '。', '！', '？', '!', '?', '；', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim() ?? firstLine;
        clause = clause.TrimStart('【', '[', '「', '“', '"', '-', '*', '·', ' ');
        if (string.IsNullOrWhiteSpace(clause)) clause = $"提示词 #{index}";
        return clause.Length <= 26 ? clause : clause[..26] + "…";
    }

    public static int ReclassifyInboxOnDisk(string? baseDir = null)
    {
        var root = string.IsNullOrWhiteSpace(baseDir) ? PromptStore.ResolveProjectBaseDir() : baseDir;
        using var store = new PromptStore(root);
        int scanned = 0;
        int moved = 0;

        bool ok = store.UpdatePrompts(prompts =>
        {
            scanned = prompts.Count;
            foreach (var item in prompts)
            {
                if (!string.Equals(item.Category, PromptCategories.InboxCategory, StringComparison.Ordinal))
                    continue;
                if (IsBareSocialLink(item.Content))
                    continue;

                var cls = Classify(item.Title, item.Content);
                if (!cls.IsFallback && !string.Equals(cls.Category, item.Category, StringComparison.Ordinal))
                {
                    item.Category = cls.Category;
                    moved++;
                    Console.WriteLine($"RECLASSIFIED [{item.Id}] -> {cls.Category} (score={cls.Score}, hits={cls.MatchedSummary}) | {item.Title}");
                }
            }
            return moved > 0;
        });

        if (!ok)
        {
            Console.Error.WriteLine("FAILED to save reclassified prompts.");
            return 1;
        }

        Console.WriteLine($"RECLASSIFY_SUMMARY: scanned={scanned}, moved={moved}");
        return 0;
    }
}
