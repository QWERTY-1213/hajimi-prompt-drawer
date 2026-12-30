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
        var lib = new[] { dev01, rp08, rt01, rt02, rt03, rp01, wr01, dev06, av01, mp03, rt04, customDouyin };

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
                if (init.Presets.Count < 4)
                    throw new InvalidOperationException($"Expected >=4 built-in presets, got {init.Presets.Count}");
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
            (customDouyin, ComposeLayerKey.PostMortem)
        };
        foreach (var (card, expectedLayer) in layerChecks)
        {
            var actual = PromptWorkflowPlanner.ClassifyLayer(card);
            if (actual.Key != expectedLayer)
                throw new InvalidOperationException($"Layer index mismatch for {card.Id}: expected {expectedLayer}, got {actual.Key}");
        }

        results.Add("PASS [Workflow]: Causal reorder + 3-bucket split + 7-layer index + Danger/Overlap guards + dup-var prefix + zero-hallucination complements + atomic queue persistence");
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
