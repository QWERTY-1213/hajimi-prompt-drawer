using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using PromptDrawer.Models;

namespace PromptDrawer.Services;

public sealed record DesignStyleEntry(
    int Number,
    int SheetGroup,
    string ChineseName,
    string EnglishName,
    string OneLineCue,
    string BestFor,
    string Reference,
    string SwatchHex);

public sealed record StyleGalleryAssets(
    string BaseDir,
    string DocsDir,
    string GalleryMarkdownPath,
    string Sheet1Path,
    string Sheet2Path,
    bool MarkdownExists,
    bool Sheet1Exists,
    bool Sheet2Exists);

public static class StyleGalleryCatalog
{
    public const string Group1Title = "1–4 网页 · 界面 · 文档";
    public const string Group2Title = "5–8 程序 · 海报 · 视频 · 3D";

    public const long MaxImageFileBytes = 16L * 1024 * 1024; // 16 MiB file cap
    public const int MaxSourceEdgePixels = 10_000;
    public const long MaxSourceTotalPixels = 40_000_000L; // 40 MP decompression-bomb guard
    public const int MaxDecodedPixelWidth = 2200;

    // Matches ONLY leading style-number list (e.g. "2", "2+3", "流派 2+3") so we can strictly verify
    // any parenthesized description against the catalog's own generated label before allowing replacement.
    private static readonly Regex LeadingStyleNumbersRegex = new(
        @"^\s*(?:流派\s*)?([1-8](?:\s*[+,，、/]\s*[1-8])*)",
        RegexOptions.Compiled);

    private static readonly Regex SingleDigitRegex = new(@"[1-8]", RegexOptions.Compiled);

    private static readonly HashSet<string> Group2PreferredPromptIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "ds-02", "ds-05", "ds-06", "ds-08", "ds-10"
    };

    // Specific visual/aesthetic slot keywords (intentionally avoids bare "风格" to prevent false positives on "写作风格"/"代码风格")
    private static readonly string[] StyleSlotKeywords =
    {
        "流派", "审美标准", "目标质感", "材质调性", "视觉风格", "设计风格", "界面风格", "配色风格", "画风"
    };

    public static IReadOnlyList<DesignStyleEntry> Entries { get; } = new List<DesignStyleEntry>
    {
        new(
            1, 1,
            "暖纸报刊典藏风", "Editorial Broadsheet",
            "暖米白纸底 #F6F3EC + 衬线大标题 + 1px 细线 + 博物馆级大留白",
            "知识网站、阅读器、长文/Markdown 排版、深度汇报 PPT、研究看板",
            "《纽约客》、高端美术馆画册",
            "#E6D7B9"),
        new(
            2, 1,
            "极简工业暗色风", "Linear Dark Craft",
            "深石墨黑底 #0D0E11 + 1px 锐利微光边框 + 等宽数据字体 + 单点精准高亮",
            "SaaS 网页、开发工具、数据看板、桌面效率软件、架构演示页",
            "Linear、Vercel、Raycast",
            "#5E6AD2"),
        new(
            3, 1,
            "苹果液态玻璃 + 便当格", "Apple Liquid Glass + Bento",
            "浅珠灰底 + 磨砂半透明悬浮导航条 + 错落圆角 Bento 网格卡",
            "产品官网首页、iOS/小程序、作品集、功能卖点展示图",
            "Apple 官网、Apple HIG",
            "#78D9EC"),
        new(
            4, 1,
            "瑞士国际网格风", "Swiss Grid Minimalism",
            "强理性数学分栏 + 超大粗黑无衬线标题 + 极致黑白对比 + 一抹朱红/钴蓝",
            "硬核视频封面、信息图海报、极简发布会 PPT、学术/工程图表",
            "瑞士国际平面设计、包豪斯画报",
            "#E5484D"),
        new(
            5, 2,
            "谷歌低眩光暗夜体系", "Material 3 Expressive Dark",
            "暖炭灰多级表面分层 + 柔色胶囊主按钮 + 弹簧微动效 + 久看不累眼",
            "Windows 桌面程序（WPF/Tauri/Electron）、高频效率工具 App、暗黑小程序",
            "Google Material 3 Expressive",
            "#8AB4F8"),
        new(
            6, 2,
            "新粗野撞色波普风", "Neo-Brutalism Pop",
            "奶油黄/高饱和底 + 2px 实心黑描边 + 硬偏移投影 + 强撞色色块，一眼吸睛",
            "短视频/小红书高点击信息图、知识卡片、潮酷专题页、营销海报封面",
            "Gumroad、Figma 活动页",
            "#FDD663"),
        new(
            7, 2,
            "电影胶片光影风", "Cinematic Film Look",
            "暖钨丝主光 × 冷青灰暗部影调 + 轻微 35mm 胶片颗粒 + 极简宽银幕字幕",
            "B站/抖音精剪视频包装、调色统一、片头字幕、摄影/人物精修",
            "A24 电影、头部数码测评频道",
            "#E09F5A"),
        new(
            8, 2,
            "触感 3D 与空间微光风", "Tactile 3D & Spatial",
            "磨砂亚克力 / 哑光陶瓷 / 拉丝金属材质 + 柔和顶光折射 + 干净纯色影棚底",
            "品牌主视觉 KV、3D 网页首屏（Three.js/TSL Shader）、发布会片头、品牌 VI",
            "Spline、硬件发布会主视觉",
            "#C58AF9")
    };

    private static readonly Dictionary<int, DesignStyleEntry> ByNumber =
        Entries.ToDictionary(e => e.Number);

    public static IReadOnlyList<DesignStyleEntry> GetEntriesForGroup(int sheetGroup)
        => Entries.Where(e => e.SheetGroup == sheetGroup).ToList();

    public static StyleGalleryAssets ResolveAssets(string? baseDir)
    {
        var resolvedBase = ResolveBaseDirWithDocs(baseDir);
        var docsDir = Path.Combine(resolvedBase, "docs");
        var assetsDir = Path.Combine(docsDir, "assets");
        var mdPath = Path.Combine(docsDir, "design-style-gallery.md");
        var sheet1Path = Path.Combine(assetsDir, "style-sheet-1-interface.png");
        var sheet2Path = Path.Combine(assetsDir, "style-sheet-2-multimedia.jpg");

        return new StyleGalleryAssets(
            resolvedBase,
            docsDir,
            mdPath,
            sheet1Path,
            sheet2Path,
            File.Exists(mdPath),
            File.Exists(sheet1Path),
            File.Exists(sheet2Path));
    }

    private static string ResolveBaseDirWithDocs(string? baseDir)
    {
        var start = string.IsNullOrWhiteSpace(baseDir) ? PromptStore.ResolveProjectBaseDir() : baseDir;
        var cur = start;
        for (int i = 0; i < 6; i++)
        {
            if (Directory.Exists(Path.Combine(cur, "docs", "assets")) ||
                File.Exists(Path.Combine(cur, "docs", "design-style-gallery.md")))
                return cur;
            var parent = Directory.GetParent(cur);
            if (parent is null) break;
            cur = parent.FullName;
        }
        return start;
    }

    public static bool IsStyleVariableName(string? varName)
    {
        if (string.IsNullOrWhiteSpace(varName)) return false;
        foreach (var kw in StyleSlotKeywords)
        {
            if (varName.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsDesignStylePrompt(PromptItem? item)
    {
        if (item is null) return false;
        if (string.Equals(item.Category, PromptCategories.DesignCategory, StringComparison.Ordinal))
            return true;
        foreach (var v in item.ExtractVariables())
        {
            if (IsStyleVariableName(v)) return true;
        }
        var content = item.Content ?? string.Empty;
        return content.Contains("流派编号", StringComparison.Ordinal) ||
               content.Contains("风格流派速选", StringComparison.Ordinal);
    }

    public static int RecommendInitialGroup(PromptItem? item)
    {
        if (item is null) return 1;
        if (!string.IsNullOrWhiteSpace(item.Id) && Group2PreferredPromptIds.Contains(item.Id))
            return 2;
        return 1;
    }

    public static List<int> ParseSelectedNumbers(string? text)
    {
        return TrySplitGeneratedStylePrefix(text, out var nums, out _) ? nums : new List<int>();
    }

    /// <summary>
    /// Strictly recognizes ONLY pure number specs ("2", "2+3", "流派 2+3") or exact catalog-generated
    /// labels ("2（极简工业暗色风 Linear Dark Craft）"), with optional single-line or multi-line
    /// suffix after an outside-parentheses semicolon (; / ；).
    /// Custom parenthesized notes such as "2（高对比、不要蓝色）" or "2（高对比；不要蓝色）" return false
    /// so user free-text is never mis-parsed or silently wiped.
    /// </summary>
    public static bool TrySplitGeneratedStylePrefix(string? text, out List<int> numbers, out string suffix)
    {
        numbers = new List<int>();
        suffix = string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var m = LeadingStyleNumbersRegex.Match(text);
        if (!m.Success) return false;

        var rawNums = new List<int>();
        foreach (Match dm in SingleDigitRegex.Matches(m.Groups[1].Value))
        {
            if (int.TryParse(dm.Value, out int num))
                rawNums.Add(num);
        }
        var canonical = NormalizeSelection(rawNums);
        if (canonical.Count == 0) return false;

        int pos = m.Length;
        while (pos < text.Length && (text[pos] == ' ' || text[pos] == '\t')) pos++;

        // Pure number spec with nothing after it
        if (pos >= text.Length)
        {
            numbers = canonical;
            return true;
        }

        // Pure number spec followed directly by outside separator ; / ； (preserves raw multiline/whitespace suffix verbatim)
        if (text[pos] == '；' || text[pos] == ';')
        {
            numbers = canonical;
            suffix = text[(pos + 1)..];
            return true;
        }

        // Parenthesized description: must EXACTLY match the catalog's generated description for these numbers
        if (text[pos] == '（' || text[pos] == '(')
        {
            char closeCh = text[pos] == '（' ? '）' : ')';
            int closeIdx = text.IndexOf(closeCh, pos + 1);
            if (closeIdx < 0) return false;

            var inside = text.Substring(pos + 1, closeIdx - pos - 1).Trim();
            if (!IsExactCatalogDescription(canonical, inside))
                return false;

            int afterPos = closeIdx + 1;
            while (afterPos < text.Length && (text[afterPos] == ' ' || text[afterPos] == '\t')) afterPos++;

            if (afterPos >= text.Length)
            {
                numbers = canonical;
                return true;
            }

            if (text[afterPos] == '；' || text[afterPos] == ';')
            {
                numbers = canonical;
                suffix = text[(afterPos + 1)..];
                return true;
            }

            return false;
        }

        // Trailing non-separator text like "3D 风格" or "1px 细线" -> NOT a generated style spec
        return false;
    }

    private static bool IsExactCatalogDescription(IReadOnlyList<int> canonicalNumbers, string insideParentheses)
    {
        if (canonicalNumbers.Count == 1)
        {
            var e = ByNumber[canonicalNumbers[0]];
            return string.Equals(insideParentheses, $"{e.ChineseName} {e.EnglishName}", StringComparison.Ordinal) ||
                   string.Equals(insideParentheses, e.ChineseName, StringComparison.Ordinal);
        }

        var expectedNames = string.Join(" + ", canonicalNumbers.Select(n => ByNumber[n].ChineseName));
        return string.Equals(insideParentheses, expectedNames, StringComparison.Ordinal);
    }

    /// <summary>
    /// Non-destructively merges a picked style value into an existing slot box:
    /// replaces exact catalog-generated prefixes cleanly (preserving any single-line or multi-line
    /// suffix after an outside semicolon), while keeping arbitrary user free-text completely intact.
    /// </summary>
    public static string ApplyPickedStyle(string? existingText, string pickedStyle)
    {
        var cleanPick = (pickedStyle ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanPick)) return existingText ?? string.Empty;

        var rawExisting = existingText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawExisting)) return cleanPick;

        if (TrySplitGeneratedStylePrefix(rawExisting, out _, out var rawSuffix))
            return string.IsNullOrWhiteSpace(rawSuffix) ? cleanPick : $"{cleanPick}；{rawSuffix}";

        if (rawExisting.StartsWith(cleanPick, StringComparison.Ordinal))
            return rawExisting;

        return $"{cleanPick}；{rawExisting}";
    }

    public static string FormatNumbersOnly(IEnumerable<int> selectedNumbers)
    {
        var clean = NormalizeSelection(selectedNumbers);
        return clean.Count == 0 ? string.Empty : string.Join("+", clean);
    }

    public static string FormatSelectionValue(IEnumerable<int> selectedNumbers)
    {
        var clean = NormalizeSelection(selectedNumbers);
        if (clean.Count == 0) return string.Empty;
        if (clean.Count == 1)
        {
            var e = ByNumber[clean[0]];
            return $"{e.Number}（{e.ChineseName} {e.EnglishName}）";
        }
        var code = string.Join("+", clean);
        var names = string.Join(" + ", clean.Select(n => ByNumber[n].ChineseName));
        return $"{code}（{names}）";
    }

    private static List<int> NormalizeSelection(IEnumerable<int> selectedNumbers)
    {
        var clean = new List<int>();
        var seen = new HashSet<int>();
        foreach (var n in selectedNumbers)
        {
            if (ByNumber.ContainsKey(n) && seen.Add(n))
                clean.Add(n);
        }
        clean.Sort();
        return clean;
    }

    /// <summary>
    /// Decodes a local PNG/JPG into a frozen BitmapImage via MemoryStream with strict file-size and
    /// pixel-dimension guards so oversized/decompression-bomb files cannot freeze or OOM the app,
    /// and the OS file handle is released immediately.
    /// </summary>
    public static bool TryLoadBitmap(string filePath, out BitmapImage? bitmap, out string error)
    {
        bitmap = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            error = $"未找到样板图文件：{Path.GetFileName(filePath)}";
            return false;
        }

        try
        {
            byte[] bytes;
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length <= 0)
                {
                    error = $"样板图为空文件：{Path.GetFileName(filePath)}";
                    return false;
                }
                if (fs.Length > MaxImageFileBytes)
                {
                    error = $"样板图体积超限（>{MaxImageFileBytes / (1024 * 1024)} MB）：{Path.GetFileName(filePath)}";
                    return false;
                }
                bytes = new byte[fs.Length];
                fs.ReadExactly(bytes);
            }

            // Inspect header dimensions before full pixel decode to block decompression bombs
            int srcWidth;
            int srcHeight;
            using (var probeMs = new MemoryStream(bytes, writable: false))
            {
                var decoder = BitmapDecoder.Create(probeMs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                if (decoder.Frames.Count == 0)
                {
                    error = $"样板图无有效图像帧：{Path.GetFileName(filePath)}";
                    return false;
                }
                srcWidth = decoder.Frames[0].PixelWidth;
                srcHeight = decoder.Frames[0].PixelHeight;
                if (srcWidth <= 0 || srcHeight <= 0)
                {
                    error = $"样板图尺寸无效：{Path.GetFileName(filePath)}";
                    return false;
                }
                if (srcWidth > MaxSourceEdgePixels || srcHeight > MaxSourceEdgePixels ||
                    (long)srcWidth * srcHeight > MaxSourceTotalPixels)
                {
                    error = $"样板图分辨率超限（{srcWidth}×{srcHeight}）：{Path.GetFileName(filePath)}";
                    return false;
                }
            }

            using var ms = new MemoryStream(bytes, writable: false);
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (srcWidth > MaxDecodedPixelWidth)
                img.DecodePixelWidth = MaxDecodedPixelWidth;
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();

            if (img.PixelWidth <= 0 || img.PixelHeight <= 0)
            {
                error = $"样板图解码后尺寸无效：{Path.GetFileName(filePath)}";
                return false;
            }

            bitmap = img;
            return true;
        }
        catch (Exception ex)
        {
            error = $"样板图读取失败（{Path.GetFileName(filePath)}）：{ex.Message}";
            return false;
        }
    }
}
