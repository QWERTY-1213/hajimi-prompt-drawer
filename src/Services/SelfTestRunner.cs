using System.IO;
using System.Net.Sockets;
using System.Text;
using PromptDrawer.Models;

namespace PromptDrawer.Services;

/// <summary>
/// Built-in deterministic C# verification suite executed via `PromptDrawer.exe --self-test`.
/// Proves QR ISO/IEC 18004 round-trip & RS zero-syndrome, LanPushServer HTTP security & framing,
/// PromptStore atomic write/quarantine recovery, Feishu incremental watcher, and variable parser.
/// </summary>
public static class SelfTestRunner
{
    public static int RunAll()
    {
        var results = new List<string>();
        try
        {
            TestQrCodeAllVersionsAndDecode(results);
            TestVariableExtractionAndNoBacktickLeak(results);
            TestPromptStoreAtomicAndCorruptRecovery(results);
            Task.Run(() => TestLanPushServerSecurityAndFlowAsync(results)).GetAwaiter().GetResult();
            Task.Run(() => TestFeishuWatcherIncrementalAndMalformedLineAsync(results)).GetAwaiter().GetResult();
            TestPromptClassifierAndMultiSplit(results);
            TestWorkflowPlannerAndPlaybookQueue(results);
            Task.Run(() => TestSmartSearchEngineAndAiContractAsync(results)).GetAwaiter().GetResult();
            TestStyleGalleryCatalogAndAssets(results);

            foreach (var r in results) Console.WriteLine(r);
            Console.WriteLine($"ALL {results.Count} C# SELF-TESTS PASSED.");
            return 0;
        }
        catch (Exception ex)
        {
            foreach (var r in results) Console.WriteLine(r);
            Console.Error.WriteLine($"SELF-TEST FAILED: {ex}");
            return 1;
        }
    }

    private static void TestQrCodeAllVersionsAndDecode(List<string> results)
    {
        string[] samples =
        {
            "http://1.2.3.4/",                                                  // V1 (15B)
            "http://192.168.1.5:8080/p",                                        // V2 (25B)
            "http://192.168.1.105:18765/?t=ABCD2345",                           // V3 (39B, real LAN URL)
            "http://192.168.123.234:18765/?t=ABCDEFGH&mode=lan&verify=true123", // V4 (65B)
            new string('A', 106),                                               // V5 boundary
            new string('Q', 134),                                               // V6 exact max capacity (2 blocks!)
        };
        foreach (var s in samples)
        {
            var matrix = QrCodeGenerator.EncodeMatrix(s);
            var decoded = QrCodeGenerator.DecodeAndVerifyMatrix(matrix);
            if (decoded != s)
                throw new InvalidOperationException($"QR round-trip mismatch for len={s.Length}: got len={decoded.Length}");
        }
        results.Add($"PASS [QR]: V1..V6 + 134B multi-block RS syndrome=0 & exact round-trip ({samples.Length} vectors)");
    }

    private static void TestVariableExtractionAndNoBacktickLeak(List<string> results)
    {
        var item = new PromptItem
        {
            Content = "把需求改写成 `{{变量名}}` 格式，输入为 {{核心主题}} 与 {{目标受众}}。"
        };
        var vars = item.ExtractVariables();
        if (vars.Count != 2 || vars[0] != "核心主题" || vars[1] != "目标受众")
            throw new InvalidOperationException($"Variable extraction failed: {string.Join(",", vars)}");
        results.Add("PASS [Vars]: Backticked `{{变量名}}` ignored; real {{slots}} extracted cleanly");
    }

    private static void TestPromptStoreAtomicAndCorruptRecovery(List<string> results)
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), "promptdrawer-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpRoot);
        try
        {
            using var store = new PromptStore(tmpRoot);
            var warnings = new List<string>();
            store.StoreWarning += w => warnings.Add(w);

            var p1 = new PromptItem { Id = "t1", Title = "测试1", Content = "正文1" };
            var p2 = new PromptItem { Id = "t2", Title = "测试2", Content = "正文2" };
            if (!store.SavePrompts(new[] { p1 })) throw new InvalidOperationException("Save 1 failed");
            if (!store.SavePrompts(new[] { p1, p2 })) throw new InvalidOperationException("Save 2 failed");

            // Corrupt main file; LoadPrompts must quarantine it, restore .bak to main, and preserve backup on next save
            File.WriteAllText(store.PromptsPath, "{BROKEN JSON!!!", Encoding.UTF8);
            var recovered = store.LoadPrompts();
            if (recovered.Count != 1 || recovered[0].Id != "t1")
                throw new InvalidOperationException($"Expected 1 recovered prompt from .bak, got {recovered.Count}");
            if (warnings.Count == 0)
                throw new InvalidOperationException("Expected StoreWarning on corrupted JSON recovery");
            if (!Directory.GetFiles(store.DataDir, "prompts.corrupted.*.json").Any())
                throw new InvalidOperationException("Corrupted file was not quarantined");

            // Save after recovery and verify backup is valid JSON (not corrupted bytes!)
            var p3 = new PromptItem { Id = "t3", Title = "恢复后新存", Content = "恢复后正文" };
            if (!store.SavePrompts(new[] { recovered[0], p3 }))
                throw new InvalidOperationException("Post-recovery save failed");
            var bakText = File.ReadAllText(store.PromptsPath + ".bak", Encoding.UTF8);
            if (bakText.Contains("BROKEN"))
                throw new InvalidOperationException(".bak was overwritten with corrupted main file!");

            results.Add("PASS [Store]: Atomic save + .bak backup + corrupted JSON quarantine & safe post-recovery save");
        }
        finally
        {
            try { Directory.Delete(tmpRoot, true); } catch { }
        }
    }

    private static async Task TestLanPushServerSecurityAndFlowAsync(List<string> results)
    {
        using var srv = new LanPushServer();
        var received = new List<MobilePromptSubmission>();
        srv.OnPromptReceivedAsync = sub =>
        {
            received.Add(sub);
            return Task.FromResult(new MobilePushAck(true, true, "OK"));
        };
        if (!srv.Start("127.0.0.1", 19876)) throw new InvalidOperationException("Failed to start LanPushServer");

        // 1. Missing token -> 403
        var r403 = await RawHttpAsync("127.0.0.1", srv.Port, "GET / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
        if (!r403.StartsWith("HTTP/1.1 403")) throw new InvalidOperationException($"Expected 403, got: {r403.Split('\n')[0]}");

        // 2. Chunked rejected -> 501
        var r501 = await RawHttpAsync("127.0.0.1", srv.Port,
            $"POST /api/push HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Token: {srv.Token}\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n");
        if (!r501.StartsWith("HTTP/1.1 501")) throw new InvalidOperationException($"Expected 501, got: {r501.Split('\n')[0]}");

        // 3. Duplicate Content-Length -> 400
        var r400Dup = await RawHttpAsync("127.0.0.1", srv.Port,
            $"POST /api/push HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Token: {srv.Token}\r\nContent-Length: 2\r\nContent-Length: 2\r\n\r\n{{}}");
        if (!r400Dup.StartsWith("HTTP/1.1 400")) throw new InvalidOperationException($"Expected 400 dup CL, got: {r400Dup.Split('\n')[0]}");

        // 4. Truncated body -> 400
        var r400Trunc = await RawHttpAsync("127.0.0.1", srv.Port,
            $"POST /api/push HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Token: {srv.Token}\r\nContent-Length: 50\r\n\r\n{{\"a\":1}}");
        if (!r400Trunc.StartsWith("HTTP/1.1 400")) throw new InvalidOperationException($"Expected 400 truncated, got: {r400Trunc.Split('\n')[0]}");

        // 5. Valid POST -> 200 & awaited callback
        var body = "{\"title\":\"测试手机词\",\"content\":\"这是一条从手机传来的测试提示词\",\"copyNow\":true}";
        var bodyBytes = Encoding.UTF8.GetByteCount(body);
        var r200 = await RawHttpAsync("127.0.0.1", srv.Port,
            $"POST /api/push HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Token: {srv.Token}\r\nContent-Length: {bodyBytes}\r\n\r\n{body}");
        if (!r200.StartsWith("HTTP/1.1 200") || received.Count != 1 || received[0].Title != "测试手机词")
            throw new InvalidOperationException($"Valid POST failed: {r200}");

        // 6. Token rotation on restart
        var oldToken = srv.Token;
        srv.Start("127.0.0.1", srv.Port);
        if (srv.Token == oldToken) throw new InvalidOperationException("Token did not rotate on restart");

        results.Add("PASS [LanServer]: 403/501/400-dup/400-trunc/200-ack + token rotation verified");
    }

    private static async Task TestFeishuWatcherIncrementalAndMalformedLineAsync(List<string> results)
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "promptdrawer-feishu-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var inbox = Path.Combine(tmpDir, "inbox.jsonl");
            File.WriteAllText(inbox, "{\"messageId\":\"old1\",\"text\":\"#提示词 旧消息\"}\n", Encoding.UTF8);

            var captured = new List<FeishuPromptEvent>();
            using var watcher = new FeishuInboxWatcher(inbox, tmpDir, enabled: true);
            watcher.OnPromptCapturedAsync = ev => { captured.Add(ev); return Task.FromResult(true); };

            await Task.Delay(2000); // First run marks old1 seen
            if (captured.Count != 0) throw new InvalidOperationException("Old message should not be imported");

            // Append 1 malformed line + 1 valid triggered line
            File.AppendAllText(inbox, "{BROKEN LINE\n{\"messageId\":\"new1\",\"text\":\"#提示词 新标题\\n这是飞书正文\"}\n", Encoding.UTF8);
            await Task.Delay(4500);
            if (captured.Count != 1 || captured[0].Title != "新标题" || captured[0].Content != "这是飞书正文")
                throw new InvalidOperationException($"Feishu watcher failed: count={captured.Count}");

            results.Add("PASS [Feishu]: Incremental offset + old-chat skip + malformed-line isolation");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static void TestPromptClassifierAndMultiSplit(List<string> results)
    {
        // 1. Core domain classification & fallback boundaries
        var cases = new (string Title, string Content, string Expected)[]
        {
            ("Agent 全局复盘沉淀规则", "全面复盘最近返工、回滚与历史包袱，砍掉多余步骤和冗余代码，沉淀成项目规则。", PromptCategories.ReviewPlanCategory),
            ("现实约束倒推人生规划", "不要鸡汤，先问底牌再推演未来一年的人生规划与精力分配，评估二阶三阶后果与后悔最小化。", PromptCategories.ReviewPlanCategory),
            ("", "请对下方 <target> 执行「不可能任务（妄想式）破局重构」。防作弊铁笼：严禁删减测试与回滚路径，不坏功能精简冗余代码并跑对比基准。", PromptCategories.ReviewPlanCategory),
            ("", "对下方 <plan> 执行全局规划前沿校准与技术选型审计，优先对标 GitHub 与硅谷成熟开源方案和 Rust 预编译降维升级，砍掉自造轮子并设证伪阈值。", PromptCategories.ReviewPlanCategory),
            ("C# WPF 代码审查与重构", "帮我做 PR审查 与 Git diff 重构，检查内存泄漏、并发竞态并补单元测试。", "💻 编程与审查"),
            ("Midjourney 电影感分镜生图", "人物摄影棚打光与构图提示词，锁定角色一致性，16:9 画面，可灵运镜。", "🎬 生图与视频"),
            ("小红书口播稿去AI味润色", "把这段稿件改写为高完播率短视频脚本，前3秒加钩子，彻底去AI味。", "✍️ 写作与去AI味"),
            ("论文精读与财报数据核验", "执行深度调研与一手信源核验，逐项检查财报口径核验与引用溯源。", "🔍 调研与核验"),
            ("MCP 子代理上下文工程", "设计 Multi-Agent 子代理与 MCP 工具调用工作流编排，编写 CLAUDE.md 防提示词注入。", "🧩 上下文与Agent"),
            ("野生提示词模板化重构", "做提示词元工程与洗稿提纯，将这段文本做成槽位化 Prompt模板并设计 few-shot 评测。", "⚙️ 提示词元工程"),
            ("红队压力测试反阿谀", "请用第一性原理与苏格拉底思维对练，挑出最致命的承重假设与反事实逻辑漏洞。", "🧠 推理与深度分析"),
            ("跨媒介视觉 DNA 与 Design Tokens", "用 8 大流派与 OKLCH Design Tokens 制定界面美化设计系统，封杀廉价AI模板味与卡片汤。", PromptCategories.DesignCategory),
            ("存量丑界面无痛整容翻新", "套用 Impeccable 设计动词对现有界面做存量翻新与视觉走查，不动业务逻辑只改配色方案与排版。", PromptCategories.DesignCategory),
            ("Remotion 视频包装与调色字幕美学", "用 Remotion 与 Manim 做视频包装动效字卡，配套电影级调色规范与字幕排版安全区。", PromptCategories.DesignCategory),
            ("经济学人 ECharts 图表与 PPT 去土味", "用数据墨水比美化 ECharts SVG 数据可视化与 Slidev PPT美化，彻底消灭卡片汤。", PromptCategories.DesignCategory),
            ("抖音商品海报设计", "给抖音做海报设计，突出商品卖点并预留网格留白与清晰字阶。", PromptCategories.DesignCategory),
            ("美化设计 WPF 界面", "帮我设计 WPF 界面，适配 Windows 高DPI 清晰度与低眩光配色方案。", PromptCategories.DesignCategory),
            ("软件截图精修与多图统一", "把软件裸截图做精修截图包装并统一多图视觉质感。", PromptCategories.DesignCategory),
            ("美化 Mermaid 架构图", "把这份 Mermaid 架构图美化一下，去掉默认土配色并优化排版。", PromptCategories.DesignCategory),
            ("封面图设计", "做一个高点击率 B站 封面图设计，强化中文主标题层级与网格留白。", PromptCategories.DesignCategory),
            ("随便记一句", "今天午饭吃黄焖鸡还是牛肉面呢，想想再说。", PromptCategories.InboxCategory),
            ("抖音分享", "https://v.douyin.com/iRNBho6u/ 复制此链接，打开Dou音搜索，直接观看视频！", PromptCategories.InboxCategory),
            ("分享 10 个 Agent 复盘提示词合集长标题", "https://v.douyin.com/iRNBho6u/", PromptCategories.InboxCategory),
        };

        foreach (var (title, content, expected) in cases)
        {
            var r = PromptClassifier.Classify(title, content);
            if (r.Category != expected)
                throw new InvalidOperationException($"Classify mismatch for '{title}': expected '{expected}', got '{r.Category}' (score={r.Score}, hits={r.MatchedSummary})");
        }

        // 1b. Bare link vs real prompt containing a reference Bilibili link & CRLF / numeric / English safety
        var refPrompt = "帮我做 C# WPF 代码审查与重构，检查内存泄漏并补单元测试，参考案例 https://www.bilibili.com/video/BV1GJ411x7h7";
        if (PromptClassifier.IsBareSocialLink(refPrompt))
            throw new InvalidOperationException("Real prompt citing a Bilibili URL was falsely marked as bare social link");
        if (PromptClassifier.Classify("代码审查参考", refPrompt).Category != "💻 编程与审查")
            throw new InvalidOperationException("Real prompt citing Bilibili URL failed to classify into 编程与审查");
        var multiLineDouyin = "1.0\n  hello world prompt text with https://v.douyin.com/iRNBho6u/ and extra context";
        if (PromptClassifier.IsBareSocialLink(multiLineDouyin))
            throw new InvalidOperationException("StripDouyinNoiseRegex swallowed subsequent English line!");
        var englishPromptWithNum = "1.5 write a clean summary for https://www.bilibili.com/video/BV1GJ411x7h7";
        if (PromptClassifier.IsBareSocialLink(englishPromptWithNum))
            throw new InvalidOperationException("English prompt starting with decimal was falsely stripped as Douyin noise!");
        var realDouyinCrlf = "7.89 C@a.nD 05/12 rre:/ \r\nhttps://v.douyin.com/iRNBho6u/ 复制此链接，打开Dou音搜索，直接观看视频！";
        if (!PromptClassifier.IsBareSocialLink(realDouyinCrlf))
            throw new InvalidOperationException("Real Douyin CRLF share code with date header was not detected as bare link!");

        // 2. ASCII word-boundary protection (prompt != PR, https != TTS, digital != git)
        var boundary = PromptClassifier.Classify("普通说明", "Visit https://example.com for digital prompt notes without domain cues.");
        if (!boundary.IsFallback || boundary.Category != PromptCategories.InboxCategory)
            throw new InvalidOperationException($"ASCII word boundary leaked: got {boundary.Category} ({boundary.MatchedSummary})");

        // 3. Multi-prompt numbered splitting on synthetic 10-prompt collection
        var sampleCollection10 = """
            整理 10 条高频 Agent 工作流提示词合集，适合复盘、推理与架构减法：
            1. 请从第一性原理出发，拆解当前问题的承重假设并找出最核心的逻辑漏洞。
            2. 动手前先追问 3 个最影响架构走向的模糊前提，再给出备选方案与权衡表。
            3.不要直接顺着我的问题定义写代码，先核查背后真正想解决的底层目标。
            4. 除了直接收益，继续推演这项改动在未来三个月的二阶、三阶影响与维护成本。
            5. 对比其他成熟领域或开源项目里的同类解法，说明为何不该继续自造轮子。
            6. 先假设当前方案会失败，站在最强反对者的视角列出反例、失效边界与止损线。
            7. 深入审计整个代码库的 Git 历史与模块依赖，列出可以安全删除的历史包袱与冗余代码。
            8. 模拟明天新工程师接手本项目，标出认知成本最高的模块并给出减法重构方案。
            9. 复盘最近 30 天里所有返工、回滚与慢构建记录，找出拖慢交付节奏的共性卡点。
            10.  全面复盘本阶段暴露的 Bug、返工、回滚和重复修改，把共性根因沉淀成项目规则或者 Skill。
            #AI提示词 #效率工具 @示例作者
            """;
        var multi = PromptClassifier.AnalyzeMultiPrompts("整理 10 条高频 Agent 工作流提示词合集", sampleCollection10);
        if (multi.Items.Count != 10 || !multi.ShouldAutoSplit)
            throw new InvalidOperationException($"Expected 10 auto-split items, got count={multi.Items.Count}, auto={multi.ShouldAutoSplit}");
        if (multi.Items[0].Classification.Category != "🧠 推理与深度分析")
            throw new InvalidOperationException($"Item #1 misclassified: {multi.Items[0].Classification.Category}");
        if (multi.Items[9].Classification.Category != PromptCategories.ReviewPlanCategory)
            throw new InvalidOperationException($"Item #10 misclassified: {multi.Items[9].Classification.Category}");
        if (multi.Items[9].Content.Contains("#AI提示词") || multi.Items[9].Content.Contains("@示例作者"))
            throw new InvalidOperationException("Trailing social hashtags/@mention were not stripped from last item");

        // 3b. Edge cases: short first-line heading, mid-content #TODO, 1-space & 2-space indented sub-numbers, blank-separated unindented sub-list, Chinese numerals, prose "输出格式"
        var edgeCollection = """
            分享三个提示词合集：
            1. 红队
            帮我找这个方案的致命漏洞，并按清晰的步骤列出输出格式要求。
             1. 单空格缩进子步骤先找承重假设
             2. 单空格缩进子步骤再给反例
            #TODO
            2. 复盘
            全面复盘近期返工、回滚与历史包袱，沉淀为项目规则。
            1. 无缩进子项一
            2. 无缩进子项二

            3. 减法
            砍掉项目多余步骤与冗余代码，保留最小闭环。
            #效率 #Prompt @作者A
            """;
        var edgeSplit = PromptClassifier.AnalyzeMultiPrompts("分享三个提示词合集", edgeCollection);
        if (edgeSplit.Items.Count != 3 || !edgeSplit.ShouldAutoSplit)
            throw new InvalidOperationException($"Edge collection split failed: count={edgeSplit.Items.Count}, auto={edgeSplit.ShouldAutoSplit}");
        if (!edgeSplit.Items[0].Content.Contains("#TODO") || !edgeSplit.Items[0].Content.Contains("单空格缩进子步骤再给反例"))
            throw new InvalidOperationException("Mid-content #TODO or 1-space indented sub-step was corrupted");
        if (!edgeSplit.Items[1].Content.Contains("无缩进子项二") || edgeSplit.Items[2].Content.Contains("@作者A"))
            throw new InvalidOperationException("Blank-separated unindented sub-list or trailing @mention handling failed");

        // 3c. R2 Counterexample A: 3+ unindented sub-items inside item 1 followed by top-level 2 & 3 (NO blank lines)
        var counterA = """
            分享三个提示词合集：
            1. 提示词一标题
            说明需要严格完成以下三点：
            1. 子步骤一先拆解承重假设
            2. 子步骤二列出最强反例
            3. 子步骤三输出最小修复项
            2. 提示词二标题
            全面复盘近期代码库的历史包袱与返工根因并沉淀规则。
            3. 提示词三标题
            砍掉项目多余步骤与冗余代码，只保留最小可用闭环。
            """;
        var splitA = PromptClassifier.AnalyzeMultiPrompts("分享三个提示词合集", counterA);
        if (splitA.Items.Count != 3 || !splitA.ShouldAutoSplit
            || !splitA.Items[0].Content.Contains("子步骤三输出最小修复项")
            || !splitA.Items[1].SuggestedTitle.Contains("提示词二标题")
            || !splitA.Items[2].SuggestedTitle.Contains("提示词三标题"))
            throw new InvalidOperationException($"R2 Counterexample A failed: count={splitA.Items.Count}, titles={string.Join("|", splitA.Items.Select(x => x.SuggestedTitle))}");

        // 3d. R2 Counterexample B: Single prompt containing unindented sub-list must NOT split
        var counterB = """
            分享几个实用提示词技巧：
            1. 核心目标说明与背景设定，请务必严格遵循以下两条原则：
            1. 无缩进子步骤甲先核对原始事实与约束
            2. 无缩进子步骤乙再输出极简行动清单
            """;
        var splitB = PromptClassifier.AnalyzeMultiPrompts("分享几个实用提示词技巧", counterB);
        if (splitB.Items.Count != 0 || splitB.ShouldAutoSplit)
            throw new InvalidOperationException($"R2 Counterexample B failed: expected 0 split items, got count={splitB.Items.Count}, auto={splitB.ShouldAutoSplit}");

        // 3e. R2 Counterexample C: Last item of 2-item list has 4 unindented sub-items (must NOT invent fake #3/#4)
        var counterC = """
            分享两个提示词合集：
            1. 第一条提示词：从第一性原理拆解本质问题并提出最小修复方案。
            2. 第二条提示词：执行四步深度复盘：
            1. 子步一列出所有返工记录
            2. 子步二做五问根因分析
            3. 子步三沉淀为项目负面规则
            4. 子步四添加自动化预检脚本
            """;
        var splitC = PromptClassifier.AnalyzeMultiPrompts("分享两个提示词合集", counterC);
        if (splitC.Items.Count != 2 || !splitC.Items[1].Content.Contains("子步四添加自动化预检脚本"))
            throw new InvalidOperationException($"R2 Counterexample C failed: expected 2 items, got count={splitC.Items.Count}");

        // 4. Single structured prompt with numbered steps (including <workflow> & collection-like title) must NOT auto-split
        var singleStructured = """
            1. 收集核心需求与约束边界，不急着写大段代码
            2. 梳理最小闭环与模块职责，砍掉多余胶水步骤
            3. 输出可自动验证的回归验收清单
            <workflow>
            {{当前流程说明}}
            </workflow>
            """;
        var singleCheck = PromptClassifier.AnalyzeMultiPrompts("分享 3 个提高工作效率的提示词技巧", singleStructured);
        if (singleCheck.ShouldAutoSplit)
            throw new InvalidOperationException("Single structured prompt with <workflow> must NOT auto-split even with collection-like title");
        var rp07StyleCheck = PromptClassifier.AnalyzeMultiPrompts("土豆姐不可能任务提示词", "1. 裁判不可篡改\n2. 零测试先锁基线\n3. 禁止删容错\n<target>\n{{项目现状}}\n</target>");
        if (rp07StyleCheck.ShouldAutoSplit)
            throw new InvalidOperationException("rp-07 style single prompt with <target> must NOT auto-split");
        var rp08StyleCheck = PromptClassifier.AnalyzeMultiPrompts("全局规划前沿校准提示词", "1. 3行结论\n2. 对照表\n3. 退路\n4. PoC\n<plan>\n{{当前计划}}\n</plan>");
        if (rp08StyleCheck.ShouldAutoSplit)
            throw new InvalidOperationException("rp-08 style single prompt with <plan> must NOT auto-split");

        // 5. ReclassifyInboxOnDisk in isolated temp dir (including ref-link item & idempotency check)
        var tmpRoot = Path.Combine(Path.GetTempPath(), "promptdrawer-recls-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpRoot);
        try
        {
            const string fixedStamp = "2026-12-30 11:50:15";
            using (var store = new PromptStore(tmpRoot))
            {
                store.SavePrompts(new[]
                {
                    new PromptItem { Id = "u1", Title = "整理 10 条高频 Agent 工作流提示词合集", Category = PromptCategories.InboxCategory, Content = sampleCollection10, UpdatedAt = fixedStamp },
                    new PromptItem { Id = "u2", Title = "长标题待提取抖音复盘合集", Category = PromptCategories.InboxCategory, Content = "https://v.douyin.com/iRNBho6u/", UpdatedAt = fixedStamp },
                    new PromptItem { Id = "u3", Title = "保留自定分类", Category = "✍️ 写作与去AI味", Content = "全面复盘历史包袱和冗余代码", UpdatedAt = fixedStamp },
                    new PromptItem { Id = "u4", Title = "带参考链接的代码审查", Category = PromptCategories.InboxCategory, Content = refPrompt, UpdatedAt = fixedStamp }
                });
            }
            if (PromptClassifier.ReclassifyInboxOnDisk(tmpRoot) != 0)
                throw new InvalidOperationException("ReclassifyInboxOnDisk returned non-zero");

            using var verifyStore = new PromptStore(tmpRoot);
            var after = verifyStore.LoadPrompts().ToDictionary(p => p.Id);
            if (after["u1"].Category != PromptCategories.ReviewPlanCategory || after["u1"].UpdatedAt != fixedStamp)
                throw new InvalidOperationException($"u1 expected ReviewPlan & preserved UpdatedAt, got {after["u1"].Category} / {after["u1"].UpdatedAt}");
            if (after["u2"].Category != PromptCategories.InboxCategory)
                throw new InvalidOperationException($"u2 long-title bare link should stay in Inbox, got {after["u2"].Category}");
            if (after["u3"].Category != "✍️ 写作与去AI味")
                throw new InvalidOperationException($"u3 custom category should not be overwritten, got {after["u3"].Category}");
            if (after["u4"].Category != "💻 编程与审查")
                throw new InvalidOperationException($"u4 prompt citing Bilibili link expected 编程与审查, got {after["u4"].Category}");

            // Idempotency: second run must keep file hash unchanged
            var hashBefore = File.ReadAllText(verifyStore.PromptsPath, Encoding.UTF8);
            if (PromptClassifier.ReclassifyInboxOnDisk(tmpRoot) != 0)
                throw new InvalidOperationException("Second ReclassifyInboxOnDisk failed");
            var hashAfter = File.ReadAllText(verifyStore.PromptsPath, Encoding.UTF8);
            if (!string.Equals(hashBefore, hashAfter, StringComparison.Ordinal))
                throw new InvalidOperationException("ReclassifyInboxOnDisk is not idempotent!");
        }
        finally
        {
            try { Directory.Delete(tmpRoot, true); } catch { }
        }

        results.Add("PASS [Classifier]: 12 vectors + bare-link SSOT + ASCII boundary + nested/short/tag multi-split + XML guard + idempotent reclassify");
    }

    private static void TestWorkflowPlannerAndPlaybookQueue(List<string> results)
    {
        var dev01 = new PromptItem { Id = "dev-01", Title = "Vibe Coding 四段契约启动包", Category = "💻 编程与审查", Content = "先输出四段契约并停下来等我拍板。\n需求：{{核心目标}}\n环境：{{运行环境}}" };
        var rp08 = new PromptItem { Id = "rp-08", Title = "全局规划前沿校准器", Category = PromptCategories.ReviewPlanCategory, Content = "执行硅谷前沿技术选型校准。\n环境：{{运行环境}}\n计划：{{当前计划}}" };
        var rt01 = new PromptItem { Id = "rt-01", Title = "标准红队压力测试协议", Category = "🧠 推理与深度分析", Content = "严格红队压力测试，按 7 项依次输出。\n<input>{{待压测方案}}</input>" };
        var rt02 = new PromptItem { Id = "rt-02", Title = "敌意审稿人公关预演", Category = "🧠 推理与深度分析", Content = "模拟挑剔观众拆台。\n<draft>{{待发稿件}}</draft>" };
        var rt03 = new PromptItem { Id = "rt-03", Title = "多轮苏格拉底思维对练官", Category = "🧠 推理与深度分析", Content = "每次只提 1 个最致命的问题，严禁一次性甩出长篇清单。" };
        var rp01 = new PromptItem { Id = "rp-01", Title = "Agent 全局复盘闭环引擎", Category = PromptCategories.ReviewPlanCategory, Content = "全面复盘 Bug、返工与回滚并沉淀成规则。" };
        var wr01 = new PromptItem { Id = "wr-01", Title = "高强度去 AI 味重写引擎", Category = "✍️ 写作与去AI味", Content = "去 AI 味重写，格式参考 `{{变量名}}`，正文：{{目标文本}}" };
        var dev06 = new PromptItem { Id = "dev-06", Title = "结构化输出与严格 JSON Schema", Category = "💻 编程与审查", Content = "只输出严格 JSON Schema 契约。" };
        var av01 = new PromptItem { Id = "av-01", Title = "Nano Banana 叙事级生图公式", Category = "🎬 生图与视频", Content = "主体+光影+镜头叙事级生图提示词。" };
        var mp03 = new PromptItem { Id = "mp-03", Title = "Caveman 极简省 Token 直出", Category = "⚙️ 提示词元工程", Content = "极简省词回答，去掉一切客套。" };
        var rt04 = new PromptItem { Id = "rt-04", Title = "极简直白 4 阶精讲", Category = "🧠 推理与深度分析", Content = "4 阶爬坡精讲与最小手算数值例。" };
        var customDouyin = new PromptItem { Id = "custom-dy", Title = "自定义野生复盘卡", Category = PromptCategories.InboxCategory, Content = "事后复盘最近一周的返工与回滚，沉淀为项目规则。" };
        var ds01 = new PromptItem { Id = "ds-01", Title = "跨媒介视觉 DNA 与 Design Tokens 宪法", Category = PromptCategories.DesignCategory, Content = "8大流派编号速选与 OKLCH 视觉规范。\n作品：{{产品或作品名称}}" };
        var dev04 = new PromptItem { Id = "dev-04", Title = "Anthropic 四维高质感网页与前端界面规范", Category = PromptCategories.DesignCategory, Content = "封杀廉价 AI 模板味的高质感前端实现。\n页面：{{页面名称与核心用途}}" };
        var ds03 = new PromptItem { Id = "ds-03", Title = "物理级微交互与弹簧动效工程规范", Category = PromptCategories.DesignCategory, Content = "弹簧物理参数与 GPU 合成层微交互规范。" };
        var ds04 = new PromptItem { Id = "ds-04", Title = "存量丑界面无痛整容减法翻新器", Category = PromptCategories.DesignCategory, Content = "不动业务逻辑只改视觉层级与配色。" };
        var ds11 = new PromptItem { Id = "ds-11", Title = "多模态视觉红队走查官", Category = PromptCategories.DesignCategory, Content = "截图/代码 6 维视觉红队验收。" };
        var lib = new[] { dev01, rp08, rt01, rt02, rt03, rp01, wr01, dev06, av01, mp03, rt04, customDouyin, ds01, dev04, ds03, ds04, ds11 };

        // 1. Real mini-program case: inverted order (dev-01 before rp-08) + rt-01 + rp-01
        var miniPlan = PromptWorkflowPlanner.BuildPlan(new[] { dev01, rp08, rt01, rp01 }, lib, goal: "做一个轻量复习微信小程序", useModifierPatch: true, prefixDuplicateVars: true);
        if (!miniPlan.WasReordered || !miniPlan.Risks.Any(r => r.Code == "CAUSAL_ORDER_INVERTED"))
            throw new InvalidOperationException("Failed to detect inverted causal order (dev-01 before rp-08)");
        if (miniPlan.Steps.Count != 3 ||
            miniPlan.Steps[0].Bucket != StepBucketKind.MergeNow ||
            miniPlan.Steps[0].PromptIds.Count != 2 ||
            miniPlan.Steps[0].PromptIds[0] != "rp-08" ||
            miniPlan.Steps[0].PromptIds[1] != "dev-01")
            throw new InvalidOperationException($"Step 1 fusion mismatch: count={miniPlan.Steps.Count}, ids={string.Join(",", miniPlan.Steps.FirstOrDefault()?.PromptIds ?? new())}");
        if (miniPlan.Steps[1].Bucket != StepBucketKind.NextTurn || miniPlan.Steps[1].PromptIds[0] != "rt-01")
            throw new InvalidOperationException("Step 2 must split rt-01 into NextTurn");
        if (miniPlan.Steps[2].Bucket != StepBucketKind.AfterComplete || miniPlan.Steps[2].PromptIds[0] != "rp-01")
            throw new InvalidOperationException("Step 3 must move rp-01 into AfterComplete");
        if (!miniPlan.DuplicateVariables.Any(d => d.VariableName == "运行环境") ||
            !miniPlan.Step1MergedText.Contains("[全局规划前沿校准] 运行环境"))
            throw new InvalidOperationException("Duplicate variable detection or prefix isolation failed");

        // 2. Paradigm hard conflict: rt-01 (single-shot) + rt-03 (multi-turn)
        var clashPlan = PromptWorkflowPlanner.BuildPlan(new[] { rt01, rt03 }, lib);
        if (clashPlan.MaxSeverity != RiskSeverity.Danger || !clashPlan.Risks.Any(r => r.Code == "SINGLE_VS_MULTITURN_CLASH") || clashPlan.Steps.Count < 2)
            throw new InvalidOperationException("rt-01 + rt-03 must trigger Danger and split steps");

        // 3. Cross-modality hard conflict: dev-01 + av-01
        var modPlan = PromptWorkflowPlanner.BuildPlan(new[] { dev01, av01 }, lib);
        if (modPlan.MaxSeverity != RiskSeverity.Danger || !modPlan.Risks.Any(r => r.Code == "MODALITY_CLASH") || modPlan.Steps.Count < 2)
            throw new InvalidOperationException("dev-01 + av-01 must trigger MODALITY_CLASH Danger and split");

        // 4. Strict JSON vs MultiTurnGate + order-invariant dev-06 + dev-01 fusion + 3-card Step 1 heading
        var jsonClash = PromptWorkflowPlanner.BuildPlan(new[] { dev06, rt03 }, lib);
        if (jsonClash.MaxSeverity != RiskSeverity.Danger || !jsonClash.Risks.Any(r => r.Code == "STRICT_FORMAT_VS_MULTITURN"))
            throw new InvalidOperationException("dev-06 + rt-03 must trigger STRICT_FORMAT_VS_MULTITURN Danger");

        var revContract = PromptWorkflowPlanner.BuildPlan(new[] { dev06, dev01 }, lib);
        var fwdContract = PromptWorkflowPlanner.BuildPlan(new[] { dev01, dev06 }, lib);
        if (revContract.Steps.Count != 1 || fwdContract.Steps.Count != 1 ||
            revContract.Steps[0].PromptIds[0] != "dev-01" || revContract.Steps[0].PromptIds[1] != "dev-06")
            throw new InvalidOperationException("dev-06 + dev-01 must fuse order-invariantly into 1 step with dev-01 first");

        var triStep1 = PromptWorkflowPlanner.BuildPlan(new[] { rp08, dev01, dev06 }, lib);
        if (!triStep1.Step1MergedText.Contains("### 互补模块 3："))
            throw new InvalidOperationException("3-part Step 1 fusion must label 3rd part as 互补模块 3 instead of duplicate 模块二");

        // 5. High overlap warning: rt-01 + rt-02
        var overlapPlan = PromptWorkflowPlanner.BuildPlan(new[] { rt01, rt02 }, lib);
        if (!overlapPlan.Risks.Any(r => r.Code == "HIGH_OVERLAP"))
            throw new InvalidOperationException("rt-01 + rt-02 must trigger HIGH_OVERLAP warning");

        // 6. Safe modifier patch + no backtick variable leak: dev-01 + wr-01
        var modPatchPlan = PromptWorkflowPlanner.BuildPlan(new[] { dev01, wr01 }, lib, useModifierPatch: true);
        if (!modPatchPlan.HasApplicableModifierPatch || !modPatchPlan.Step1MergedText.Contains("附加正向约束"))
            throw new InvalidOperationException("dev-01 + wr-01 should compress wr-01 as lightweight modifier patch");
        if (modPatchPlan.DuplicateVariables.Any(d => d.VariableName == "变量名"))
            throw new InvalidOperationException("Backticked variable leaked into DuplicateVariables");

        // 7. Missing-stage complementary recommendations (zero hallucinated IDs) + custom card heuristic
        var compPlan = PromptWorkflowPlanner.BuildPlan(new[] { dev01, customDouyin }, lib);
        if (compPlan.Steps.Last().Bucket != StepBucketKind.AfterComplete)
            throw new InvalidOperationException("Custom post-mortem prompt heuristic failed to bucket into AfterComplete");
        var libIds = lib.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (compPlan.Complements.Count == 0 ||
            !compPlan.Complements.All(c => libIds.Contains(c.Prompt.Id) && c.Prompt.Id != "dev-01" && c.Prompt.Id != "custom-dy") ||
            !compPlan.Complements.Any(c => c.Prompt.Id == "rt-01" || c.Prompt.Id == "rp-08"))
            throw new InvalidOperationException("Complementary recommendations invalid or hallucinated");

        // 8. Persistent ComposeQueueStore atomic save, reload across restart, and corrupted recovery
        var tmpDir = Path.Combine(Path.GetTempPath(), "promptdrawer-queue-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            using (var qs = new ComposeQueueStore(tmpDir))
            {
                var init = qs.Load();
                if (init.Presets.Count < 6 ||
                    !init.Presets.Any(p => p.Id == "preset-ui-design-full") ||
                    !init.Presets.Any(p => p.Id == "preset-ui-facelift"))
                    throw new InvalidOperationException($"Expected >=6 built-in presets including design presets, got {init.Presets.Count}");
                init.ActiveRun = new ActivePlaybookRun
                {
                    Name = "小程序全周期",
                    Steps = miniPlan.Steps.Select(s => new PlaybookStepRecord
                    {
                        Label = s.Label,
                        Bucket = s.Bucket,
                        PromptIds = s.PromptIds,
                        MergedText = s.MergedText,
                        Completed = s.StepNumber == 1
                    }).ToList()
                };
                if (!qs.Save(init)) throw new InvalidOperationException("ComposeQueueStore save 1 failed");
                if (!qs.Save(init)) throw new InvalidOperationException("ComposeQueueStore save 2 (.bak) failed");
            }

            // Simulate restart reload
            using (var qs2 = new ComposeQueueStore(tmpDir))
            {
                var reloaded = qs2.Load();
                if (reloaded.ActiveRun is null || reloaded.ActiveRun.CompletedCount != 1 || reloaded.ActiveRun.NextPendingIndex != 1)
                    throw new InvalidOperationException("ComposeQueueStore failed to restore active playbook progress after restart");

                // Simulate corruption -> must quarantine and restore from .bak
                File.WriteAllText(qs2.QueuePath, "{CORRUPTED", Encoding.UTF8);
                var recovered = qs2.Load();
                if (recovered.ActiveRun is null || recovered.ActiveRun.Name != "小程序全周期")
                    throw new InvalidOperationException("ComposeQueueStore failed to recover from .bak");

                // Atomic Update preserves activeRun while adding custom preset
                bool updated = qs2.Update(d => d.Presets.Add(new PlaybookPreset
                {
                    Id = "custom-test1",
                    Name = "自定义测试连招",
                    PromptIds = new List<string> { "dev-01", "rt-01" },
                    IsBuiltIn = false
                }), out var afterUpd);
                if (!updated || afterUpd?.ActiveRun?.Name != "小程序全周期" || !afterUpd.Presets.Any(p => p.Id == "custom-test1"))
                    throw new InvalidOperationException("ComposeQueueStore.Update failed to preserve ActiveRun");
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        // 9. Deterministic 7-layer compose index covers every stage/mode partition without gaps
        if (PromptWorkflowPlanner.LayerCatalog.Count != 7)
            throw new InvalidOperationException($"Expected 7 compose index layers, got {PromptWorkflowPlanner.LayerCatalog.Count}");
        var layerChecks = new (PromptItem Card, ComposeLayerKey Expected)[]
        {
            (rp08, ComposeLayerKey.Calibration),
            (dev01, ComposeLayerKey.Contract),
            (rt04, ComposeLayerKey.ExecuteCore),
            (wr01, ComposeLayerKey.ExecuteModifier),
            (av01, ComposeLayerKey.ExecuteMedia),
            (rt01, ComposeLayerKey.Critique),
            (rp01, ComposeLayerKey.PostMortem),
            (customDouyin, ComposeLayerKey.PostMortem),
            (ds01, ComposeLayerKey.Calibration),
            (ds04, ComposeLayerKey.ExecuteCore),
            (ds11, ComposeLayerKey.Critique)
        };
        foreach (var (card, expectedLayer) in layerChecks)
        {
            var actual = PromptWorkflowPlanner.ClassifyLayer(card);
            if (actual.Key != expectedLayer)
                throw new InvalidOperationException($"Layer index mismatch for {card.Id}: expected {expectedLayer}, got {actual.Key}");
        }

        // 10. Design workflow combos + R1 regressions
        var designFull = PromptWorkflowPlanner.BuildPlan(new[] { ds11, dev04, ds01 }, lib, goal: "美化我的网页工作台");
        if (!designFull.WasReordered || designFull.Steps.Count != 3 ||
            designFull.Steps[0].PromptIds[0] != "ds-01" ||
            designFull.Steps[1].PromptIds[0] != "dev-04" ||
            designFull.Steps[2].PromptIds[0] != "ds-11" ||
            designFull.Steps[2].Bucket != StepBucketKind.NextTurn)
            throw new InvalidOperationException($"Design full combo plan mismatch: steps={designFull.Steps.Count}");

        var faceliftPlan = PromptWorkflowPlanner.BuildPlan(new[] { ds04, ds11 }, lib);
        if (faceliftPlan.Steps.Count != 2 || faceliftPlan.Steps[0].PromptIds[0] != "ds-04" ||
            faceliftPlan.Steps[1].Bucket != StepBucketKind.NextTurn || faceliftPlan.Steps[1].PromptIds[0] != "ds-11")
            throw new InvalidOperationException("Facelift combo ds-04 + ds-11 must split ds-11 into NextTurn");

        var motionFuse = PromptWorkflowPlanner.BuildPlan(new[] { dev04, ds03 }, lib);
        if (motionFuse.Steps.Count != 1 || motionFuse.Steps[0].PromptIds.Count != 2)
            throw new InvalidOperationException("dev-04 + ds-03 complementary design cards should fuse cleanly into Step 1");

        var designComp = PromptWorkflowPlanner.BuildPlan(new[] { ds04 }, lib);
        if (!designComp.Complements.Any(c => c.Prompt.Id == "ds-01") || !designComp.Complements.Any(c => c.Prompt.Id == "ds-11"))
            throw new InvalidOperationException("Design complementary recommendations failed to suggest ds-01 and ds-11");

        var newVsRedesign = PromptWorkflowPlanner.BuildPlan(new[] { dev04, ds04 }, lib);
        if (!newVsRedesign.Risks.Any(r => r.Code == "DESIGN_NEW_VS_REDESIGN") || newVsRedesign.Steps.Count < 2)
            throw new InvalidOperationException("dev-04 + ds-04 must trigger DESIGN_NEW_VS_REDESIGN and split steps");

        var designContractFuse = PromptWorkflowPlanner.BuildPlan(new[] { ds01, dev01 }, lib);
        if (designContractFuse.Steps.Count != 1 ||
            !designContractFuse.Step1MergedText.Contains("视觉 DNA 与 Design Tokens") ||
            designContractFuse.Step1MergedText.Contains("前沿选型与约束校准"))
            throw new InvalidOperationException("ds-01 + dev-01 fusion text leaked tech-calibration boilerplate");

        var calOrder = PromptWorkflowPlanner.BuildPlan(new[] { ds01, rp08 }, lib);
        if (!calOrder.WasReordered || calOrder.Steps[0].PromptIds[0] != "rp-08")
            throw new InvalidOperationException("ds-01 + rp-08 must reorder tech-calibration rp-08 ahead of visual ds-01");

        var mixedDevDesign = PromptWorkflowPlanner.BuildPlan(new[] { rp08, ds01, rt01 }, lib);
        if (!mixedDevDesign.Complements.Any(c => c.Prompt.Id == "ds-11"))
            throw new InvalidOperationException("Mixed dev+design plan with rt-01 must still suggest ds-11 visual red-team");

        var mixedCrowded = PromptWorkflowPlanner.BuildPlan(new[] { dev06, dev04 }, lib);
        if (!mixedCrowded.Complements.Any(c => c.Prompt.Id == "ds-11") || !mixedCrowded.Complements.Any(c => c.Prompt.Id == "ds-01"))
            throw new InvalidOperationException("Mixed dev+design crowded complements must prioritize ds-01 and ds-11");

        var redesignPlusMotion = PromptWorkflowPlanner.BuildPlan(new[] { ds04, ds03 }, lib);
        if (redesignPlusMotion.Steps.Count < 2)
            throw new InvalidOperationException("ds-04 (minimal-diff facelift) + ds-03 (motion) must split instead of fusing");

        var triConflict = PromptWorkflowPlanner.BuildPlan(new[] { dev04, wr01, ds04 }, lib);
        if (!triConflict.Risks.Any(r => r.Code == "DESIGN_NEW_VS_REDESIGN") || triConflict.Steps.Count < 2 ||
            triConflict.Steps[0].PromptIds.Contains("ds-04"))
            throw new InvalidOperationException("3-card dev-04 + wr-01 + ds-04 must keep ds-04 isolated from Step 1");

        results.Add("PASS [Workflow]: Causal reorder + 3-bucket split + 7-layer index + Design combos & R1/R2 guards + Danger/Overlap guards + dup-var prefix + zero-hallucination complements + atomic queue persistence");
    }

    private static async Task TestSmartSearchEngineAndAiContractAsync(List<string> results)
    {
        PromptSmartSearch.ClearAiCache();

        var rp08 = new PromptItem { Id = "rp-08", Title = "全局规划前沿校准器（GitHub / Google / 硅谷方案）", Category = PromptCategories.ReviewPlanCategory, Summary = "对标成熟开源方案与现实约束", Tags = new() { "全局规划", "选型" }, Content = "技术选型前沿校准" };
        var dev01 = new PromptItem { Id = "dev-01", Title = "Vibe Coding 四段契约启动包（防 AI 写屎山）", Category = "💻 编程与审查", Summary = "先定目标、Out of Scope 和验收清单", Tags = new() { "软件架构", "防屎山" }, Content = "四段契约启动包" };
        var dev02 = new PromptItem { Id = "dev-02", Title = "Addy Osmani 工程排错 4 槽高密上下文包", Category = "💻 编程与审查", Summary = "排错症状与堆栈", Tags = new() { "Debug", "排错" }, Content = "排错上下文包" };
        var dev03 = new PromptItem { Id = "dev-03", Title = "缺陷优先 Diff 代码审查官", Category = "💻 编程与审查", Summary = "专抓真实 Bug 与资源泄漏", Tags = new() { "Code Review", "Bug排查" }, Content = "缺陷优先审查" };
        var dev04 = new PromptItem { Id = "dev-04", Title = "Anthropic 四维高质感网页与前端界面规范", Category = PromptCategories.DesignCategory, Summary = "消灭廉价 AI 模板味", Tags = new() { "网页美化", "前端UI", "设计质感" }, Content = "前端设计规范" };
        var ds01 = new PromptItem { Id = "ds-01", Title = "跨媒介视觉 DNA 与 Design Tokens 宪法", Category = PromptCategories.DesignCategory, Summary = "8 大流派编号速选与 OKLCH 色板", Tags = new() { "视觉定调", "Design Tokens", "8大流派" }, Content = "跨媒介视觉 DNA 定调" };
        var ds02 = new PromptItem { Id = "ds-02", Title = "桌面原生程序 & 小程序 UI 美化专修", Category = PromptCategories.DesignCategory, Summary = "高 DPI 与触控安全区专修", Tags = new() { "桌面程序UI", "小程序UI" }, Content = "WPF 桌面与小程序 UI 美化" };
        var ds04 = new PromptItem { Id = "ds-04", Title = "存量丑界面无痛整容减法翻新器", Category = PromptCategories.DesignCategory, Summary = "不动业务逻辑无痛整容翻新", Tags = new() { "存量翻新", "无痛整容" }, Content = "存量界面无痛整容" };
        var ds05 = new PromptItem { Id = "ds-05", Title = "商业海报 / 高点击封面 / 信息图排版美学", Category = PromptCategories.DesignCategory, Summary = "网格留白与中文字阶排版", Tags = new() { "海报排版", "封面设计", "信息图" }, Content = "海报封面信息图排版" };
        var ds11 = new PromptItem { Id = "ds-11", Title = "多模态视觉红队走查官", Category = PromptCategories.DesignCategory, Summary = "截图代码 6 维视觉红队验收", Tags = new() { "视觉红队", "UI走查" }, Content = "视觉红队走查对比度与DPI" };
        var rt01 = new PromptItem { Id = "rt-01", Title = "标准红队压力测试协议（反阿谀奉承）", Category = "🧠 推理与深度分析", Summary = "找承重假设与致命硬伤", Tags = new() { "红队", "压力测试" }, Content = "红队压测协议" };
        var rt02 = new PromptItem { Id = "rt-02", Title = "敌意审稿人 / 挑剔观众公关预演", Category = "🧠 推理与深度分析", Summary = "发稿前模拟挑剔读者挑刺", Tags = new() { "公关预演", "发片前自检" }, Content = "挑剔观众预演" };
        var rt04 = new PromptItem { Id = "rt-04", Title = "极简直白 4 阶精讲 × 跨模态解释阶梯", Category = "🧠 推理与深度分析", Summary = "最小手算例吃透硬核概念", Tags = new() { "硬核学习", "精讲" }, Content = "极简直白精讲" };
        var rt06 = new PromptItem { Id = "rt-06", Title = "主动回忆考官 & 错题反演闪卡引擎", Category = "🧠 推理与深度分析", Summary = "期末考证主动回忆抽考", Tags = new() { "期末复习", "闪卡" }, Content = "主动回忆考官" };
        var wr01 = new PromptItem { Id = "wr-01", Title = "高强度去 AI 味重写引擎", Category = "✍️ 写作与去AI味", Summary = "清除公文腔与机器感", Tags = new() { "去AI味", "改写" }, Content = "去AI味重写" };
        var wr02 = new PromptItem { Id = "wr-02", Title = "具体化核验通道（零幻觉补细节）", Category = "✍️ 写作与去AI味", Summary = "补齐对象与数据细节", Tags = new() { "具体化", "精修" }, Content = "具体化核验" };
        var av01 = new PromptItem { Id = "av-01", Title = "Nano Banana / FLUX 叙事级生图公式", Category = "🎬 生图与视频", Summary = "叙事级生图提示词", Tags = new() { "生图", "FLUX" }, Content = "叙事级生图" };
        var av02 = new PromptItem { Id = "av-02", Title = "Google Veo 3.1 五段电影级公式", Category = "🎬 生图与视频", Summary = "电影级视频提示词", Tags = new() { "Veo 3.1", "AI视频" }, Content = "Veo 视频公式" };
        var av05 = new PromptItem { Id = "av-05", Title = "参考图局部微调 & 角色一致性锁定", Category = "🎬 生图与视频", Summary = "图生图角色一致", Tags = new() { "图生图", "角色一致性" }, Content = "参考图角色锁定" };
        var av06 = new PromptItem { Id = "av-06", Title = "语音旁白与配乐双轨提示词", Category = "🎬 生图与视频", Summary = "TTS旁白与Lyria配乐", Tags = new() { "配音TTS", "AI配乐" }, Content = "TTS 旁白配乐" };
        var rp01 = new PromptItem { Id = "rp-01", Title = "Agent 全局复盘 & 错因沉淀规则闭环", Category = PromptCategories.ReviewPlanCategory, Summary = "复盘返工根因并沉淀规则", Tags = new() { "复盘", "规则沉淀" }, Content = "复盘沉淀规则" };
        var customMini = new PromptItem
        {
            Id = "user@secret-id.example",
            Title = "微信小程序云开发数据库设计模板",
            Category = "私密分类-13800138000",
            Summary = string.Empty,
            Tags = new() { "微信小程序", "云开发" },
            Content = new string('x', 4500) + " PRIVATE_RAW_BODY_DO_NOT_LEAK_991122 DEEP_TAIL_TOKEN_5000"
        };

        var lib = new[] { rp08, dev01, dev02, dev03, dev04, ds01, ds02, ds04, ds05, ds11, rt01, rt02, rt04, rt06, wr01, wr02, av01, av02, av05, av06, rp01, customMini };

        var miniRes = PromptSmartSearch.SearchLocal("我想做一个小程序", lib);
        if (miniRes.SourceKind != SmartSearchSourceKind.LocalIntent)
            throw new InvalidOperationException($"Expected LocalIntent for mini-program query, got {miniRes.SourceKind}");
        var miniIds = miniRes.Matches.Select(m => m.Item.Id).ToList();
        if (!miniIds.Contains("rp-08") || !miniIds.Contains("dev-01") || !miniIds.Contains("rt-01") || !miniIds.Contains("rp-01") || !miniIds.Contains(customMini.Id))
            throw new InvalidOperationException($"Mini-program search missed key cards: {string.Join(",", miniIds)}");
        if (miniRes.RecommendedComposeIds.Count < 2 || !miniRes.RecommendedComposeIds.All(id => miniIds.Contains(id)))
            throw new InvalidOperationException($"Mini-program compose suggestion invalid: {string.Join(",", miniRes.RecommendedComposeIds)}");

        var writeRes = PromptSmartSearch.SearchLocal("写公众号文章不想有AI味还怕被读者喷", lib);
        if (writeRes.SourceKind != SmartSearchSourceKind.LocalIntent || !writeRes.Matches.Any(m => m.Item.Id == "wr-01") || !writeRes.Matches.Any(m => m.Item.Id == "rt-02"))
            throw new InvalidOperationException("Writing intent search failed to surface wr-01 and rt-02");

        var debugRes = PromptSmartSearch.SearchLocal("代码老报错卡顿怎么排查", lib);
        if (!debugRes.Matches.Any(m => m.Item.Id == "dev-02") || !debugRes.Matches.Any(m => m.Item.Id == "dev-03"))
            throw new InvalidOperationException("Debug intent search failed to surface dev-02 and dev-03");

        var studyRes = PromptSmartSearch.SearchLocal("期末复习硬核概念看不懂背不下来", lib);
        if (!studyRes.Matches.Any(m => m.Item.Id == "rt-04") || !studyRes.Matches.Any(m => m.Item.Id == "rt-06"))
            throw new InvalidOperationException("Study intent search failed to surface rt-04 and rt-06");

        var designRes = PromptSmartSearch.SearchLocal("我的桌面程序界面太丑像AI模板怎么美化翻新", lib);
        if (designRes.SourceKind != SmartSearchSourceKind.LocalIntent ||
            !designRes.Matches.Any(m => m.Item.Id == "ds-04") ||
            !designRes.Matches.Any(m => m.Item.Id == "ds-01") ||
            !designRes.Matches.Any(m => m.Item.Id == "ds-11"))
            throw new InvalidOperationException($"Design intent search failed: {string.Join(",", designRes.Matches.Select(m => m.Item.Id))}");

        var posterRes = PromptSmartSearch.SearchLocal("做一张B站高点击封面和信息图排版", lib);
        if (posterRes.SourceKind != SmartSearchSourceKind.LocalIntent || !posterRes.Matches.Any(m => m.Item.Id == "ds-05"))
            throw new InvalidOperationException("Poster/infographic intent search failed to surface ds-05");

        var audioRes = PromptSmartSearch.SearchLocal("我想给视频做旁白配音和配乐", lib);
        if (audioRes.Matches.Count == 0 || audioRes.Matches[0].Item.Id != "av-06" ||
            audioRes.RecommendedComposeIds.Contains("av-01") || audioRes.RecommendedComposeIds.Contains("av-05"))
            throw new InvalidOperationException($"Audio query must rank av-06 first and not force image compose: top={audioRes.Matches.FirstOrDefault()?.Item.Id}");

        var litRes = PromptSmartSearch.SearchLocal("Veo", lib);
        if (litRes.SourceKind != SmartSearchSourceKind.Literal || litRes.Matches.Count != 1 || litRes.Matches[0].Item.Id != "av-02")
            throw new InvalidOperationException($"Literal query 'Veo' regressed: kind={litRes.SourceKind}, count={litRes.Matches.Count}");

        var longTitleLit = PromptSmartSearch.SearchLocal("微信小程序云开发数据库", lib);
        if (longTitleLit.SourceKind != SmartSearchSourceKind.Literal || longTitleLit.Matches.Count != 1 || longTitleLit.Matches[0].Item.Id != customMini.Id)
            throw new InvalidOperationException($"Exact >=8 char title search should stay clean Literal: kind={longTitleLit.SourceKind}");

        var strictById = PromptSmartSearch.FilterLiteralStrict("rp-08", lib);
        if (strictById.Count != 1 || strictById[0].Id != "rp-08")
            throw new InvalidOperationException("Unified FilterLiteralStrict failed to match prompt ID");

        var deepTailLit = PromptSmartSearch.FilterLiteralStrict("DEEP_TAIL_TOKEN_5000", lib);
        if (deepTailLit.Count != 1 || deepTailLit[0].Id != customMini.Id)
            throw new InvalidOperationException("Full-content literal search missed token past char 4000");

        if (PromptSmartSearch.TryValidateEndpointUrl("http://example.com/v1/chat/completions", out _, out _))
            throw new InvalidOperationException("Remote cleartext http:// endpoint must be rejected");
        if (PromptSmartSearch.TryValidateEndpointUrl("https://192.168.1.10/v1/chat/completions", out _, out _))
            throw new InvalidOperationException("Private RFC1918 https:// endpoint must be rejected");
        if (PromptSmartSearch.TryValidateEndpointUrl("https://169.254.169.254/latest/meta-data", out _, out _))
            throw new InvalidOperationException("Cloud metadata IP must be rejected");
        if (PromptSmartSearch.TryValidateEndpointUrl("https://user:pass@api.example.com/v1", out _, out _))
            throw new InvalidOperationException("Endpoint containing userinfo credentials must be rejected");
        if (!PromptSmartSearch.TryValidateEndpointUrl("http://127.0.0.1:11434/v1/chat/completions", out _, out _))
            throw new InvalidOperationException("Loopback Ollama endpoint should be allowed");

        var tunedUrl = PromptSmartSearch.BuildGeminiGenerateContentUrl("https://generativelanguage.googleapis.com/v1beta", "tunedModels/my-prompt-ranker");
        if (tunedUrl != "https://generativelanguage.googleapis.com/v1beta/tunedModels/my-prompt-ranker:generateContent")
            throw new InvalidOperationException($"tunedModels path escaped incorrectly: {tunedUrl}");

        var localTargets = PromptSmartSearch.ResolveAiTargets(new AppSettings { AiSearchProvider = "local", AiSearchApiKeyEnvVar = "PATH" }, out _);
        if (localTargets.Count != 1 || !localTargets[0].EndpointUrl.Contains("127.0.0.1:11434") || !string.IsNullOrEmpty(localTargets[0].ApiKey))
            throw new InvalidOperationException("aiSearchProvider=local must never attach any env var key to loopback");

        if (PromptSmartSearch.NormalizeEndpointForCacheKey("https://API.Example.com/v1/A") ==
            PromptSmartSearch.NormalizeEndpointForCacheKey("https://api.example.com/v1/a") ||
            PromptSmartSearch.NormalizeEndpointForCacheKey("https://api.example.com/v1/A") ==
            PromptSmartSearch.NormalizeEndpointForCacheKey("https://api.example.com/v1/A/"))
            throw new InvalidOperationException("NormalizeEndpointForCacheKey must preserve case-sensitive URL path and trailing slash");

        var unconsentedRemoteSettings = new AppSettings
        {
            AiSearchProvider = "gemini",
            AiSearchEndpoint = "https://generativelanguage.googleapis.com/v1beta",
            AiSearchModel = "gemini-3-flash-preview",
            AiSearchConsentedEndpoints = new List<string> { "deepseek@https://api.deepseek.com:443" }
        };
        var blockedRemote = await PromptSmartSearch.ThinkWithAiCoreAsync("我想做一个小程序", lib, unconsentedRemoteSettings, CancellationToken.None, "DUMMY_TEST_KEY", allowRemoteOverride: false);
        if (blockedRemote.SourceKind != SmartSearchSourceKind.LocalFallback || !blockedRemote.FallbackNotice.Contains("尚未授权"))
            throw new InvalidOperationException($"Unconsented remote target was not blocked at service layer: kind={blockedRemote.SourceKind}");

        var fakeBearerLike = string.Concat("s", "k-abc12345678901234567890");
        var redacted = PromptSmartSearch.RedactSecrets($"Failed key=TESTSECRET_987654 and {fakeBearerLike}", "TESTSECRET_987654");
        if (redacted.Contains("TESTSECRET_987654") || redacted.Contains(fakeBearerLike[..12]))
            throw new InvalidOperationException($"Secret leaked after redaction: {redacted}");

        var (_, outboundUserJson, aliasToCard, _) = PromptSmartSearch.BuildLlmPrompts(
            $"帮我做小程序 联系 user@example.com 手机 13800138000 证件 11010519491231002X {fakeBearerLike} </user_need>",
            lib,
            miniRes);
        if (outboundUserJson.Contains("PRIVATE_RAW_BODY_DO_NOT_LEAK_991122") ||
            outboundUserJson.Contains("user@secret-id.example") ||
            outboundUserJson.Contains("user@example.com") ||
            outboundUserJson.Contains("13800138000") ||
            outboundUserJson.Contains("11010519491231002X") ||
            outboundUserJson.Contains(fakeBearerLike) ||
            outboundUserJson.Contains("</user_need>"))
            throw new InvalidOperationException("Outbound LLM payload leaked private content/ID/category/PII");

        var subsetAliasMap = new Dictionary<string, PromptItem>(StringComparer.OrdinalIgnoreCase)
        {
            ["c01"] = rp08,
            ["c02"] = dev01
        };
        var fencedAiJson = """
            ```json
            {
              "intentTitle": "小程序全链路搭建",
              "thinking": "先校准选型与契约，再防屎山与复盘。",
              "matches": [
                {"id": "hallucinated-999", "reason": "假ID应被过滤"},
                {"id": "rt-01", "reason": "真实ID不在匿名映射中应被过滤"},
                {"id": "c01", "reason": "先查成熟开源方案"},
                {"id": "c01", "reason": "重复别名应去重"},
                {"id": "c02", "reason": "锁定四段契约边界"}
              ],
              "composeIds": ["fake-id", "rt-01", "c01", "c02"]
            }
            ```
            """;
        var parsed = PromptSmartSearch.ParseAndValidateAiJson(fencedAiJson, lib, subsetAliasMap, "我想做一个小程序", "TestAI", 120);
        if (parsed is null || parsed.Matches.Count != 2 || parsed.Matches[0].Item.Id != "rp-08" || parsed.Matches[1].Item.Id != "dev-01" ||
            !parsed.Matches[0].Badge.Contains("0 定方向") ||
            parsed.RecommendedComposeIds.Count != 2 || parsed.RecommendedComposeIds.Contains("rt-01"))
            throw new InvalidOperationException("AI JSON parser failed alias whitelist / deterministic badge / compose subset check");

        var mixedMediaMatches = new List<SmartSearchMatch>
        {
            new(av01, 100, "AI #1", "生图", false),
            new(av06, 90, "AI #2", "配音", false)
        };
        var mixedCompose = PromptSmartSearch.PickRecommendedComposeIds(mixedMediaMatches, lib, new[] { "av-01", "av-06" });
        if (mixedCompose.Count != 0)
            throw new InvalidOperationException($"Mixed image+audio media compose must be rejected, got: {string.Join(",", mixedCompose)}");

        string capturedGeminiHeader = string.Empty;
        string capturedGeminiBody = string.Empty;
        var rp08Alias = aliasToCard.First(kv => kv.Value.Id == "rp-08").Key;
        var dev01Alias = aliasToCard.First(kv => kv.Value.Id == "dev-01").Key;
        var wr01Alias = aliasToCard.First(kv => kv.Value.Id == "wr-01").Key;
        var rt02Alias = aliasToCard.First(kv => kv.Value.Id == "rt-02").Key;
        var geminiMockJson = """
            {
              "candidates": [{
                "content": {
                  "parts": [
                    {"thought": true, "text": "internal scratchpad not valid json {{{"},
                    {"text": "{\"intentTitle\":\"小程序开发路线\",\"thinking\":\"优先选型校准再写四段契约。\",\"matches\":[{\"id\":\"__RP08__\",\"reason\":\"先校准开源路线\"},{\"id\":\"__DEV01__\",\"reason\":\"锁定开发边界\"}],\"composeIds\":[\"__RP08__\",\"__DEV01__\"]}"}
                  ]
                }
              }]
            }
            """.Replace("__RP08__", rp08Alias).Replace("__DEV01__", dev01Alias);
        await RunLoopbackMockAsync(
            (reqHead, reqBody) =>
            {
                capturedGeminiBody = reqBody;
                foreach (var line in reqHead.Split('\n'))
                    if (line.StartsWith("x-goog-api-key:", StringComparison.OrdinalIgnoreCase))
                        capturedGeminiHeader = line.Split(':', 2)[1].Trim();
                return (200, null, geminiMockJson);
            },
            async baseUrl =>
            {
                var st = new AppSettings
                {
                    AiSearchProvider = "gemini",
                    AiSearchEndpoint = baseUrl,
                    AiSearchModel = "gemini-3-flash-preview",
                    AiSearchTimeoutSeconds = 5
                };
                var res1 = await PromptSmartSearch.ThinkWithAiCoreAsync("我想做一个小程序", lib, st, CancellationToken.None, "MOCK_GEMINI_TOKEN_12345");
                if (res1.SourceKind != SmartSearchSourceKind.AiDeep || res1.FromCache || res1.Matches.Count != 2 || res1.Matches[0].Item.Id != "rp-08")
                    throw new InvalidOperationException($"Gemini loopback mock failed: kind={res1.SourceKind}, count={res1.Matches.Count}, notice={res1.FallbackNotice}");
                if (capturedGeminiHeader != "MOCK_GEMINI_TOKEN_12345")
                    throw new InvalidOperationException($"Gemini API key header mismatch: {capturedGeminiHeader}");
                if (capturedGeminiBody.Contains("PRIVATE_RAW_BODY_DO_NOT_LEAK_991122") || capturedGeminiBody.Contains("user@secret-id.example") || capturedGeminiBody.Contains("13800138000"))
                    throw new InvalidOperationException("Gemini HTTP request body leaked raw prompt content/ID/category!");

                var res2 = await PromptSmartSearch.ThinkWithAiCoreAsync("我想做一个小程序", lib, st, CancellationToken.None, "MOCK_GEMINI_TOKEN_12345");
                if (!res2.FromCache || res2.Matches.Count != 2)
                    throw new InvalidOperationException("Session AI search cache did not hit on repeated query");
            });

        PromptSmartSearch.ClearAiCache();
        int mockHitCount = 0;
        await RunLoopbackMockAsync(
            (_, _) =>
            {
                mockHitCount++;
                if (mockHitCount == 1) PromptSmartSearch.ClearAiCache();
                return (200, null, geminiMockJson);
            },
            async baseUrl =>
            {
                var st = new AppSettings
                {
                    AiSearchProvider = "gemini",
                    AiSearchEndpoint = baseUrl,
                    AiSearchModel = "gemini-3-flash-preview",
                    AiSearchTimeoutSeconds = 5
                };
                var first = await PromptSmartSearch.ThinkWithAiCoreAsync("我想做一个小程序", lib, st, CancellationToken.None, "MOCK_GEMINI_TOKEN_12345");
                if (first.SourceKind != SmartSearchSourceKind.AiDeep)
                    throw new InvalidOperationException("Mid-flight race test first call failed");
                var second = await PromptSmartSearch.ThinkWithAiCoreAsync("我想做一个小程序", lib, st, CancellationToken.None, "MOCK_GEMINI_TOKEN_12345");
                if (second.FromCache || mockHitCount != 2)
                    throw new InvalidOperationException($"Stale mid-flight result polluted cache! fromCache={second.FromCache}, hits={mockHitCount}");
            });

        PromptSmartSearch.ClearAiCache();
        await RunLoopbackMockAsync(
            (_, _) => (302, "https://evil.example.invalid/steal", string.Empty),
            async baseUrl =>
            {
                var st = new AppSettings
                {
                    AiSearchProvider = "openai-compatible",
                    AiSearchEndpoint = $"{baseUrl}/v1/chat/completions",
                    AiSearchModel = "mock-chat",
                    AiSearchTimeoutSeconds = 5
                };
                var res = await PromptSmartSearch.ThinkWithAiCoreAsync("我想做一个小程序", lib, st, CancellationToken.None, null);
                if (res.SourceKind != SmartSearchSourceKind.LocalFallback || !res.FallbackNotice.Contains("重定向"))
                    throw new InvalidOperationException($"HTTP 302 redirect was not blocked: kind={res.SourceKind}, notice={res.FallbackNotice}");
            });

        PromptSmartSearch.ClearAiCache();
        var hugeBody = new string('X', 300 * 1024);
        await RunLoopbackMockAsync(
            (_, _) => (200, null, hugeBody),
            async baseUrl =>
            {
                var st = new AppSettings
                {
                    AiSearchProvider = "openai-compatible",
                    AiSearchEndpoint = $"{baseUrl}/v1/chat/completions",
                    AiSearchModel = "mock-chat",
                    AiSearchTimeoutSeconds = 5
                };
                var res = await PromptSmartSearch.ThinkWithAiCoreAsync("我想做一个小程序", lib, st, CancellationToken.None, null);
                if (res.SourceKind != SmartSearchSourceKind.LocalFallback || !res.FallbackNotice.Contains("256 KiB"))
                    throw new InvalidOperationException($"Oversized response was not rejected: kind={res.SourceKind}, notice={res.FallbackNotice}");
            });

        PromptSmartSearch.ClearAiCache();
        var oaiMockJson = """
            {
              "choices": [{
                "message": {
                  "content": "{\"intentTitle\":\"去AI味精修\",\"thinking\":\"先去机器感再让挑剔观众挑刺。\",\"matches\":[{\"id\":\"__WR01__\",\"reason\":\"清掉套话\"},{\"id\":\"__RT02__\",\"reason\":\"挑剔读者预演\"}],\"composeIds\":[\"__WR01__\",\"__RT02__\"]}"
                }
              }]
            }
            """.Replace("__WR01__", wr01Alias).Replace("__RT02__", rt02Alias);
        await RunLoopbackMockAsync(
            (_, _) => (200, null, oaiMockJson),
            async baseUrl =>
            {
                var st = new AppSettings
                {
                    AiSearchProvider = "openai-compatible",
                    AiSearchEndpoint = $"{baseUrl}/v1/chat/completions",
                    AiSearchModel = "mock-chat",
                    AiSearchTimeoutSeconds = 5
                };
                var res = await PromptSmartSearch.ThinkWithAiCoreAsync("写公众号去AI味", lib, st, CancellationToken.None, null);
                if (res.SourceKind != SmartSearchSourceKind.AiDeep || res.Matches.Count != 2 || res.Matches[0].Item.Id != "wr-01")
                    throw new InvalidOperationException($"OpenAI-compatible mock failed: kind={res.SourceKind}");
            });

        PromptSmartSearch.ClearAiCache();
        await RunLoopbackMockAsync(
            (_, _) => (500, null, "{\"error\":{\"message\":\"upstream overloaded\"}}"),
            async baseUrl =>
            {
                var st = new AppSettings
                {
                    AiSearchProvider = "openai-compatible",
                    AiSearchEndpoint = $"{baseUrl}/v1/chat/completions",
                    AiSearchModel = "mock-chat",
                    AiSearchTimeoutSeconds = 5
                };
                var fb = await PromptSmartSearch.ThinkWithAiCoreAsync("我想做一个小程序", lib, st, CancellationToken.None, null);
                if (fb.SourceKind != SmartSearchSourceKind.LocalFallback || !fb.Matches.Any(m => m.Item.Id == "rp-08") || string.IsNullOrWhiteSpace(fb.FallbackNotice))
                    throw new InvalidOperationException($"HTTP 500 fallback failed: kind={fb.SourceKind}, count={fb.Matches.Count}");
            });

        PromptSmartSearch.ClearAiCache();
        results.Add("PASS [SmartSearch]: Local intent + design/poster + full-body literal + per-endpoint consent + ephemeral aliases + media sub-modality guard + SSRF/redirect/256KiB + mid-flight cache race + Gemini/OpenAI mock + fallback");
    }

    private static async Task RunLoopbackMockAsync(
        Func<string, string, (int StatusCode, string? Location, string Body)> responder,
        Func<string, Task> clientAction)
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var stopCts = new CancellationTokenSource();

        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!stopCts.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(stopCts.Token);
                    using var stream = client.GetStream();
                    var ms = new MemoryStream();
                    var buf = new byte[4096];
                    int headerEnd = -1;
                    int contentLength = 0;
                    while (true)
                    {
                        int read = await stream.ReadAsync(buf, 0, buf.Length, stopCts.Token);
                        if (read <= 0) break;
                        ms.Write(buf, 0, read);
                        var raw = ms.ToArray();
                        if (headerEnd < 0)
                        {
                            var headStr = Encoding.ASCII.GetString(raw);
                            int idx = headStr.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                            if (idx >= 0)
                            {
                                headerEnd = idx + 4;
                                foreach (var line in headStr[..idx].Split("\r\n"))
                                {
                                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                                        int.TryParse(line.Split(':', 2)[1].Trim(), out int cl))
                                        contentLength = cl;
                                }
                            }
                        }
                        if (headerEnd >= 0 && raw.Length >= headerEnd + contentLength)
                            break;
                    }
                    var rawAll = ms.ToArray();
                    var reqHead = Encoding.UTF8.GetString(rawAll, 0, headerEnd > 0 ? headerEnd : rawAll.Length);
                    var reqBody = headerEnd > 0 && rawAll.Length > headerEnd
                        ? Encoding.UTF8.GetString(rawAll, headerEnd, rawAll.Length - headerEnd)
                        : string.Empty;
                    var (status, location, body) = responder(reqHead, reqBody);
                    var bodyBytes = Encoding.UTF8.GetBytes(body);
                    var reason = status switch { 200 => "OK", 302 => "Found", _ => "Internal Server Error" };
                    var locHeader = string.IsNullOrEmpty(location) ? string.Empty : $"Location: {location}\r\n";
                    var resp = $"HTTP/1.1 {status} {reason}\r\n{locHeader}Content-Type: application/json; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                    var respBytes = Encoding.UTF8.GetBytes(resp);
                    await stream.WriteAsync(respBytes, stopCts.Token);
                    if (bodyBytes.Length > 0)
                        await stream.WriteAsync(bodyBytes, stopCts.Token);
                }
            }
            catch { /* expected on shutdown */ }
        });

        try
        {
            await clientAction($"http://127.0.0.1:{port}");
        }
        finally
        {
            stopCts.Cancel();
            listener.Stop();
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
        }
    }

    private static void TestStyleGalleryCatalogAndAssets(List<string> results)
    {
        if (StyleGalleryCatalog.Entries.Count != 8)
            throw new InvalidOperationException($"Expected 8 design styles, got {StyleGalleryCatalog.Entries.Count}");
        if (StyleGalleryCatalog.GetEntriesForGroup(1).Count != 4 || StyleGalleryCatalog.GetEntriesForGroup(2).Count != 4)
            throw new InvalidOperationException("Expected 4 styles in group 1 and 4 styles in group 2");

        var singleFmt = StyleGalleryCatalog.FormatSelectionValue(new[] { 2 });
        if (!singleFmt.StartsWith("2（极简工业暗色风", StringComparison.Ordinal))
            throw new InvalidOperationException($"Unexpected single style format: {singleFmt}");

        // Canonical ascending order regardless of click sequence (3 then 2 -> 2+3)
        var comboFmt = StyleGalleryCatalog.FormatSelectionValue(new[] { 0, 3, 2, 2, 9 });
        if (!comboFmt.StartsWith("2+3（", StringComparison.Ordinal))
            throw new InvalidOperationException($"Expected canonical ascending 2+3, got: {comboFmt}");
        if (StyleGalleryCatalog.FormatNumbersOnly(new[] { 5, 2, 5, 99 }) != "2+5")
            throw new InvalidOperationException("FormatNumbersOnly failed canonical sort/dedupe/range guard");

        // Strict deterministic parsing: round-trips canonical formats AND rejects free-text numbers
        var parsedCombo = StyleGalleryCatalog.ParseSelectedNumbers(comboFmt);
        if (parsedCombo.Count != 2 || parsedCombo[0] != 2 || parsedCombo[1] != 3)
            throw new InvalidOperationException($"ParseSelectedNumbers round-trip failed: {string.Join(",", parsedCombo)}");
        var parsedRaw = StyleGalleryCatalog.ParseSelectedNumbers("流派 5+1");
        if (parsedRaw.Count != 2 || parsedRaw[0] != 1 || parsedRaw[1] != 5)
            throw new InvalidOperationException($"ParseSelectedNumbers failed canonical parse on '流派 5+1': {string.Join(",", parsedRaw)}");

        foreach (var freeText in new[] { "3D 风格", "1px 细线", "使用第3步", "版本1.5", "2026 Windows 125% DPI 自由描述", "2（高对比、不要蓝色）", "2（高对比；不要蓝色）" })
        {
            var fp = StyleGalleryCatalog.ParseSelectedNumbers(freeText);
            if (fp.Count != 0)
                throw new InvalidOperationException($"ParseSelectedNumbers falsely matched free text '{freeText}': {string.Join(",", fp)}");
        }

        // Non-destructive ApplyPickedStyle: replaces exact catalog prefix cleanly, preserves custom parens & multiline notes
        var replaced = StyleGalleryCatalog.ApplyPickedStyle("2（极简工业暗色风 Linear Dark Craft）", comboFmt);
        if (replaced != comboFmt)
            throw new InvalidOperationException($"Expected clean replacement of pure style spec, got: {replaced}");
        var preservedNote = StyleGalleryCatalog.ApplyPickedStyle("暖米底大留白", singleFmt);
        if (preservedNote != $"{singleFmt}；暖米底大留白")
            throw new InvalidOperationException($"Free-text note was lost or malformed: {preservedNote}");
        var preservedCustomParen = StyleGalleryCatalog.ApplyPickedStyle("2（高对比；不要蓝色）", comboFmt);
        if (preservedCustomParen != $"{comboFmt}；2（高对比；不要蓝色）")
            throw new InvalidOperationException($"Custom parenthesized note was lost or split: {preservedCustomParen}");
        var multilineInitial = $"{singleFmt}；  第一行要求\n第二行补充  \n";
        var multilineRepicked = StyleGalleryCatalog.ApplyPickedStyle(multilineInitial, comboFmt);
        if (multilineRepicked != $"{comboFmt}；  第一行要求\n第二行补充  \n")
            throw new InvalidOperationException($"Multiline/whitespace suffix was not losslessly preserved on re-pick: {multilineRepicked}");
        var multilineRepickedTwice = StyleGalleryCatalog.ApplyPickedStyle(multilineRepicked, singleFmt);
        if (multilineRepickedTwice != multilineInitial)
            throw new InvalidOperationException($"Repeated multiline/whitespace re-pick drifted: {multilineRepickedTwice}");

        // Tightened slot detection (matches all design slots + prefixed slots, rejects writing/code style slots)
        foreach (var goodSlot in new[] { "流派编号或风格", "预期流派或审美标准", "精修模式与目标质感", "核心主题与材质调性", "视觉宪法定调·流派编号或风格" })
        {
            if (!StyleGalleryCatalog.IsStyleVariableName(goodSlot))
                throw new InvalidOperationException($"Style slot not recognized: {goodSlot}");
        }
        foreach (var nonStyleSlot in new[] { "技术栈", "页面名称与核心用途", "项目路径或简介", "核心文案与主旨", "写作风格", "代码风格" })
        {
            if (StyleGalleryCatalog.IsStyleVariableName(nonStyleSlot))
                throw new InvalidOperationException($"Non-style slot falsely matched: {nonStyleSlot}");
        }

        // Verify real gallery assets resolve, decode cleanly, reject corrupt/empty files, and hold zero OS file locks
        var assets = StyleGalleryCatalog.ResolveAssets(PromptStore.ResolveProjectBaseDir());
        if (!assets.MarkdownExists || !assets.Sheet1Exists || !assets.Sheet2Exists)
            throw new InvalidOperationException($"Missing gallery assets under {assets.BaseDir}: md={assets.MarkdownExists}, s1={assets.Sheet1Exists}, s2={assets.Sheet2Exists}");

        var tmpDir = Path.Combine(Path.GetTempPath(), "promptdrawer-gallery-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var tmpSheet1 = Path.Combine(tmpDir, "sheet1.png");
            var tmpSheet2 = Path.Combine(tmpDir, "sheet2.jpg");
            var tmpEmpty = Path.Combine(tmpDir, "empty.png");
            var tmpCorrupt = Path.Combine(tmpDir, "corrupt.png");
            File.Copy(assets.Sheet1Path, tmpSheet1);
            File.Copy(assets.Sheet2Path, tmpSheet2);
            File.WriteAllBytes(tmpEmpty, Array.Empty<byte>());
            File.WriteAllBytes(tmpCorrupt, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x00, 0xFF, 0x11, 0x22 });

            if (!StyleGalleryCatalog.TryLoadBitmap(tmpSheet1, out var bmp1, out var err1) || bmp1 is null || bmp1.PixelWidth < 400 || bmp1.PixelHeight < 200)
                throw new InvalidOperationException($"Sheet 1 decode failed: {err1}");
            if (!StyleGalleryCatalog.TryLoadBitmap(tmpSheet2, out var bmp2, out var err2) || bmp2 is null || bmp2.PixelWidth < 400 || bmp2.PixelHeight < 200)
                throw new InvalidOperationException($"Sheet 2 decode failed: {err2}");
            if (StyleGalleryCatalog.TryLoadBitmap(tmpEmpty, out _, out var emptyErr) || string.IsNullOrWhiteSpace(emptyErr))
                throw new InvalidOperationException("Empty image should fail cleanly with diagnostic");
            if (StyleGalleryCatalog.TryLoadBitmap(tmpCorrupt, out _, out var corruptErr) || string.IsNullOrWhiteSpace(corruptErr))
                throw new InvalidOperationException("Corrupt image should fail cleanly with diagnostic");

            // Minimal valid-header PNG declaring 12000x12000 px (144 MP > 40 MP cap) must be rejected before full decode
            var tmpBomb = Path.Combine(tmpDir, "bomb.png");
            File.WriteAllBytes(tmpBomb, BuildTinyPngWithDimensions(12000, 12000));
            if (StyleGalleryCatalog.TryLoadBitmap(tmpBomb, out _, out var bombErr) || !bombErr.Contains("超限", StringComparison.Ordinal))
                throw new InvalidOperationException($"Oversized-dimension PNG must be rejected by pixel cap, got: {bombErr}");

            // File size cap (>16 MiB) must be rejected before allocating buffer
            var tmpHuge = Path.Combine(tmpDir, "huge.png");
            using (var hfs = new FileStream(tmpHuge, FileMode.Create, FileAccess.Write, FileShare.None))
                hfs.SetLength(StyleGalleryCatalog.MaxImageFileBytes + 1024);
            if (StyleGalleryCatalog.TryLoadBitmap(tmpHuge, out _, out var hugeErr) || !hugeErr.Contains("体积超限", StringComparison.Ordinal))
                throw new InvalidOperationException($"Oversized file must be rejected by byte cap, got: {hugeErr}");

            // Immediate delete proves zero OS file handle lock after decoding
            File.Delete(tmpSheet1);
            File.Delete(tmpSheet2);

            if (StyleGalleryCatalog.TryLoadBitmap(tmpSheet1, out _, out _))
                throw new InvalidOperationException("Missing file should fail TryLoadBitmap cleanly");

            results.Add($"PASS [StyleGallery]: 8 styles + canonical sort + strict parser/non-destructive merge + corrupt/empty guard + both sheets decoded ({bmp1.PixelWidth}x{bmp1.PixelHeight}, {bmp2.PixelWidth}x{bmp2.PixelHeight}) with zero file lock");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static byte[] BuildTinyPngWithDimensions(int width, int height)
    {
        // Standard PNG signature + valid IHDR chunk (CRC32 verified) + empty IDAT + IEND
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        ihdr[0] = (byte)(width >> 24); ihdr[1] = (byte)(width >> 16); ihdr[2] = (byte)(width >> 8); ihdr[3] = (byte)width;
        ihdr[4] = (byte)(height >> 24); ihdr[5] = (byte)(height >> 16); ihdr[6] = (byte)(height >> 8); ihdr[7] = (byte)height;
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WritePngChunk(ms, "IHDR", ihdr);
        WritePngChunk(ms, "IDAT", new byte[] { 0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01 });
        WritePngChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream s, string type, byte[] data)
    {
        int len = data.Length;
        s.Write(new[] { (byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len });
        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        crc ^= 0xFFFFFFFFu;
        s.Write(new[] { (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc });
    }

    private static async Task<string> RawHttpAsync(string host, int port, string request)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port);
        using var s = tcp.GetStream();
        var bytes = Encoding.UTF8.GetBytes(request);
        await s.WriteAsync(bytes);
        tcp.Client.Shutdown(SocketShutdown.Send);
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        int n;
        while ((n = await s.ReadAsync(buf)) > 0) ms.Write(buf, 0, n);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
