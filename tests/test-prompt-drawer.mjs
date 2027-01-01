// test-prompt-drawer.mjs — 自动化回归、提示词合规、脱敏门禁、二进制新鲜度与 C# 自检联动测试
import assert from "node:assert/strict";
import { readFileSync, existsSync, statSync, readdirSync } from "node:fs";
import { execFileSync } from "node:child_process";
import { resolve, dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { extractSocialInput, isPrivateOrLoopbackIp } from "../scripts/extract-social.mjs";
import { CURATED_PROMPTS, LEGACY_CURATED_BASELINES, computePromptBaselineHash, loadExistingPromptsStrict, mergeCuratedWithExisting } from "../scripts/seed-prompts.mjs";

const __dirname = dirname(fileURLToPath(import.meta.url));
const root = resolve(__dirname, "..");
const isOffline = process.argv.includes("--offline") || process.env.CI === "true";

function newestSourceMtimeMs(dir) {
  let latest = 0;
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const full = join(dir, entry.name);
    if (entry.isDirectory()) {
      if (entry.name === "bin" || entry.name === "obj") continue;
      latest = Math.max(latest, newestSourceMtimeMs(full));
    } else if (entry.name.endsWith(".cs") || entry.name.endsWith(".xaml") || entry.name.endsWith(".csproj")) {
      latest = Math.max(latest, statSync(full).mtimeMs);
    }
  }
  return latest;
}

function walkTrackedSourceFiles(dir, out = []) {
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    if (
      entry.name === ".git" ||
      entry.name === "bin" ||
      entry.name === "obj" ||
      entry.name === "release" ||
      entry.name === "release.prev" ||
      entry.name.startsWith(".release-staging-") ||
      entry.name === "node_modules"
    ) {
      continue;
    }
    const full = join(dir, entry.name);
    if (entry.isDirectory()) {
      if (entry.name === "data") {
        const ex = join(full, "settings.example.json");
        if (existsSync(ex)) out.push(ex);
        continue;
      }
      walkTrackedSourceFiles(full, out);
    } else {
      if (/\.(png|jpg|jpeg|webp|ico|gif)$/i.test(entry.name)) continue;
      out.push(full);
    }
  }
  return out;
}

let passed = 0;
let skipped = 0;
async function test(name, fn) {
  try {
    const res = await fn();
    if (res === "SKIP") {
      console.log(`SKIP: ${name}`);
      skipped++;
    } else {
      console.log(`PASS: ${name}`);
      passed++;
    }
  } catch (err) {
    console.error(`FAIL: ${name}\n  -> ${err.stack || err.message}`);
    process.exitCode = 1;
  }
}

await test("1. prompts.json 存在且完整包含 55 条内置前沿提示词（含 12 条美化设计 + 8 条复盘规划，无泛化占位外链）", () => {
  const p = resolve(root, "data", "prompts.json");
  assert.ok(existsSync(p), "data/prompts.json missing (run `node scripts/seed-prompts.mjs` first)");
  const raw = readFileSync(p, "utf8");
  assert.ok(!raw.startsWith("\uFEFF"), "Must not contain UTF-8 BOM");
  const payload = JSON.parse(raw);
  assert.equal(payload.schemaVersion, 1);
  assert.equal(CURATED_PROMPTS.length, 55);
  assert.ok(payload.prompts.length >= CURATED_PROMPTS.length, `Expected >=${CURATED_PROMPTS.length} prompts, got ${payload.prompts.length}`);

  const byId = new Map();
  for (const item of payload.prompts) {
    assert.ok(item.id && !byId.has(item.id), `duplicate/empty id ${item.id}`);
    byId.set(item.id, item);
  }

  let reviewPlanCount = 0;
  for (const curated of CURATED_PROMPTS) {
    const stored = byId.get(curated.id);
    assert.ok(stored, `Missing curated prompt ${curated.id}`);
    assert.ok(stored.title.length >= 6, `short title ${curated.id}`);
    assert.ok(stored.content.length >= 100, `short content ${curated.id}`);
    assert.ok(stored.source && stored.techniqueNote, `missing source/techniqueNote ${curated.id}`);
    assert.ok(Array.isArray(stored.tags) && stored.tags.length >= 2, `tags missing ${curated.id}`);
    if (stored.category === "🧭 复盘与规划") {
      reviewPlanCount++;
      assert.notEqual(stored.sourceUrl, "https://github.com/trending", `Generic homepage URL in ${stored.id}`);
      assert.notEqual(stored.sourceUrl, "https://x.com/emollick", `Generic profile URL in ${stored.id}`);
    }
  }
  assert.equal(reviewPlanCount, 8, `Expected 8 curated prompts in 🧭 复盘与规划, got ${reviewPlanCount}`);

  const designIds = ["ds-01", "dev-04", "ds-02", "ds-03", "ds-04", "ds-05", "ds-06", "ds-07", "ds-08", "ds-09", "ds-10", "ds-11"];
  assert.equal(CURATED_PROMPTS.filter((x) => x.category === "🎨 美化设计").length, 12, "Expected 12 curated prompts in 🎨 美化设计");
  for (const id of designIds) {
    const seedItem = CURATED_PROMPTS.find((x) => x.id === id);
    const storedItem = byId.get(id);
    assert.ok(seedItem && storedItem, `Missing design prompt ${id}`);
    assert.equal(storedItem.category, "🎨 美化设计", `${id} must be in 🎨 美化设计`);
    assert.equal(storedItem.content, seedItem.content, `${id} drifted between seed-prompts.mjs and data/prompts.json`);
    const slotNames = [...storedItem.content.matchAll(/(?<!`)\{\{\s*([^{}]+?)\s*\}\}(?!`)/g)].map((m) => m[1].trim());
    assert.ok(slotNames.length >= 2, `${id} should have >=2 variable slots`);
    for (const s of slotNames) {
      assert.ok(!s.includes("\n") && s.length <= 16, `${id} slot too long or multiline (${s.length}): ${s}`);
    }
  }
  assert.ok(existsSync(resolve(root, "docs", "design-style-gallery.md")), "docs/design-style-gallery.md missing");
  assert.ok(existsSync(resolve(root, "docs", "assets", "style-sheet-1-interface.png")), "style-sheet-1-interface.png missing");
  assert.ok(existsSync(resolve(root, "docs", "assets", "style-sheet-2-multimedia.jpg")), "style-sheet-2-multimedia.jpg missing");

  // Verify rp-04 / rp-07 / rp-08 key domain guardrails, seed<->json exact parity, and concise slots
  const rp04 = byId.get("rp-04");
  assert.ok(rp04.content.includes("1–2 个") && rp04.content.includes("3 行浓缩硬结论") && rp04.content.includes("禁止夸奖"));

  for (const id of ["rp-07", "rp-08"]) {
    const seedItem = CURATED_PROMPTS.find((x) => x.id === id);
    const storedItem = byId.get(id);
    assert.ok(seedItem && storedItem, `Missing ${id}`);
    assert.equal(storedItem.category, "🧭 复盘与规划", `${id} must be in 🧭 复盘与规划`);
    assert.equal(storedItem.content, seedItem.content, `${id} drifted between seed-prompts.mjs and data/prompts.json`);
    const slotNames = [...storedItem.content.matchAll(/(?<!`)\{\{\s*([^{}]+?)\s*\}\}(?!`)/g)].map((m) => m[1].trim());
    assert.ok(slotNames.length >= 2, `${id} should have >=2 variable slots`);
    for (const s of slotNames) {
      assert.ok(!s.includes("\n") && s.length <= 16, `${id} slot too long or multiline (${s.length}): ${s}`);
    }
  }

  const rp07 = byId.get("rp-07");
  assert.ok(
    rp07.content.includes("防作弊铁笼") &&
    rp07.content.includes("严禁修改压测脚本口径") &&
    rp07.content.includes("零测试项目先锁基线") &&
    rp07.content.includes("禁止靠删容错凑减重") &&
    rp07.content.includes("严禁误删") &&
    rp07.content.includes("第 1 轮（立刻停在此处等我拍板）") &&
    rp07.content.includes("改前 vs 改后"),
    "rp-07 missing required anti-cheating guardrails"
  );

  const rp08 = byId.get("rp-08");
  assert.ok(
    rp08.content.includes("阶段零：现实约束门控") &&
    rp08.content.includes("GitHub") &&
    rp08.content.includes("Google") &&
    rp08.content.includes("现成预编译 Rust CLI") &&
    rp08.content.includes("许可证与 Windows 供应链必查") &&
    rp08.content.includes("Go（通过阈值）vs Stop（证伪立刻回退条件）") &&
    rp08.content.includes("严禁编造不存在的 GitHub 仓库名"),
    "rp-08 missing required architecture calibration guardrails"
  );
});

await test("2. 占位符平衡、非破坏合并保用户修改/去重与纯合成用户样本保留", () => {
  const payload = JSON.parse(readFileSync(resolve(root, "data", "prompts.json"), "utf8"));
  const varRegex = /(?<!`)\{\{\s*([^{}]+?)\s*\}\}(?!`)/g;
  let varPromptCount = 0;
  for (const item of payload.prompts) {
    const opens = (item.content.match(/\{\{/g) || []).length;
    const closes = (item.content.match(/\}\}/g) || []).length;
    assert.equal(opens, closes, `Unbalanced {{ }} in ${item.id}`);
    const vars = [...item.content.matchAll(varRegex)].map((m) => m[1].trim());
    assert.ok(!vars.includes("变量名") && !vars.includes("变量"), `Backticked meta variable leaked in ${item.id}`);
    if (vars.length > 0) varPromptCount++;
  }
  assert.ok(varPromptCount >= 47, `Expected >=47 parameterized prompts, got ${varPromptCount}`);

  // Verify 9-field legacy dev-04 baseline auto-migration vs field-level user edit preservation & fail-closed schema guard
  const legacyDev04Item = {
    id: "dev-04",
    title: "Anthropic 四维高质感前端设计规范（封杀廉价 AI 模板味）",
    category: "💻 编程与审查",
    summary: "直接套用 Anthropic 2026 工程博客公开的 4 维前端评判标准，消灭千篇一律白底紫渐变与卡片堆砌。",
    source: "Anthropic Engineering · Harness Design (2026-03)",
    sourceUrl: "https://anthropic.com/engineering/harness-design-long-running-apps",
    techniqueNote: "核心原理：源自 Anthropic 2026-03-24《Harness design for long-running application development》中公开的 4 维 UI 评审量规（Design Quality / Originality / Craft / Functionality）。",
    modelHint: "Claude / Gemini / GPT-5",
    tags: ["前端UI", "设计质感", "反AI模板", "Anthropic官方"],
    pinned: false,
    useCount: 3,
    createdAt: "2026-12-30 11:20",
    content: `请为【{{产品/页面名称与核心用途}}】设计并实现前端界面（技术栈：{{如：HTML+CSS+JS / React / WPF}}）。

你必须严格通过以下 Anthropic 2026 四维设计评审，任何一项不达标都视为失败：
1. **Design Quality（整体氛围统一）**：色彩、字体、间距、留白与交互反馈形成统一的视觉情绪与品牌辨识度，而不是零散组件的拼凑。
2. **Originality（明确创意决策，封杀 AI 廉价味）**：严禁使用未经修改的默认组件库样式，**严禁白底+紫色渐变+千篇一律三栏图标卡片+发光霓虹圈**等典型 AI 生成套路。必须给出清晰的主色/底色/强调色 hex 方案与版式层次。
3. **Craft（工程工艺）**：排版字阶清晰、对比度达标（正文易读）、留白呼吸感一致、移动端/小窗口不溢出错位、按钮悬停与点击态反馈克制利落。
4. **Functionality（功能直觉）**：用户无需说明书，3 秒内就能看懂主操作入口并零门槛完成核心任务。

开工前先用 5 行交代你的视觉方向（主底色、主强调色、字体层级、核心布局动线），随后直接输出完整可运行代码。`
  };
  assert.ok(
    LEGACY_CURATED_BASELINES["dev-04"].has(computePromptBaselineHash(legacyDev04Item)),
    "Exact 9-field legacy dev-04 baseline hash mismatch"
  );
  const migMerged = mergeCuratedWithExisting([legacyDev04Item], CURATED_PROMPTS);
  const dev04Migrated = migMerged.find((x) => x.id === "dev-04");
  assert.equal(dev04Migrated.category, "🎨 美化设计", "Unmodified legacy dev-04 must auto-migrate");
  assert.equal(dev04Migrated.useCount, 3, "Migrated dev-04 must preserve useCount");
  assert.equal(dev04Migrated.pinned, false, "Migrated dev-04 must NEVER flip user pinned=false to true");
  for (const [label, mutated] of [
    ["tags-only", { ...legacyDev04Item, tags: [...legacyDev04Item.tags, "自加标签"] }],
    ["title-only", { ...legacyDev04Item, title: "我改过的前端标题" }],
    ["whitespace-only", { ...legacyDev04Item, content: legacyDev04Item.content + " " }],
  ]) {
    const res = mergeCuratedWithExisting([mutated], CURATED_PROMPTS).find((x) => x.id === "dev-04");
    assert.equal(res.category, "💻 编程与审查", `Hand-edited (${label}) dev-04 must NEVER be overwritten`);
  }
  assert.throws(
    () => loadExistingPromptsStrict(resolve(root, "data", "settings.example.json")),
    /Invalid prompts\.json schema/,
    "loadExistingPromptsStrict must reject JSON without prompts array"
  );

  // Default non-destructive merge: preserves user items, deduplicates user IDs, ignores null, AND preserves user edits on curated IDs
  const mockExisting = [
    null,
    { id: "custom-99", title: "用户自建复盘卡", category: "🧭 复盘与规划", content: "复盘近期返工与历史包袱", tags: ["自建"], useCount: NaN },
    { id: "custom-99", title: "重复ID应丢弃", category: "📥 抖音/B站与自建", content: "重复项", tags: [] },
    { ...CURATED_PROMPTS[0], title: "用户改过的红队标题", useCount: 7, pinned: false },
  ];
  const mergedDefault = mergeCuratedWithExisting(mockExisting, CURATED_PROMPTS);
  assert.equal(mergedDefault.length, CURATED_PROMPTS.length + 1);
  assert.equal(mergedDefault[0].id, "custom-99");
  assert.equal(mergedDefault[0].category, "🧭 复盘与规划");
  assert.equal(mergedDefault[0].useCount, 0);
  const rt01Default = mergedDefault.find((x) => x.id === CURATED_PROMPTS[0].id);
  assert.equal(rt01Default.title, "用户改过的红队标题", "Default merge must preserve user edits on curated item");
  assert.equal(rt01Default.useCount, 7);
  assert.equal(rt01Default.pinned, false);

  // Explicit upgradeCurated refreshes text while preserving pinned & useCount
  const mergedUpgrade = mergeCuratedWithExisting(mockExisting, CURATED_PROMPTS, { upgradeCurated: true });
  const rt01Upgraded = mergedUpgrade.find((x) => x.id === CURATED_PROMPTS[0].id);
  assert.equal(rt01Upgraded.title, CURATED_PROMPTS[0].title);
  assert.equal(rt01Upgraded.useCount, 7);
  assert.equal(rt01Upgraded.pinned, false);
});

await test("3. extract-social 拒绝空输入、内网/非白名单域名、IPv6全内网段与超长输入", async () => {
  assert.equal((await extractSocialInput("")).ok, false);
  assert.equal((await extractSocialInput("http://127.0.0.1:8080/admin")).ok, false);
  assert.equal((await extractSocialInput("https://b23.tv:8443/abc")).ok, false);
  assert.equal((await extractSocialInput("x".repeat(40000))).ok, false);

  // Strict IPv4 & IPv6 SSRF private/loopback/link-local/mapped coverage
  for (const blocked of [
    "127.0.0.1", "10.0.0.1", "172.16.0.1", "192.168.1.1", "169.254.169.254", "100.64.0.1", "224.0.0.1",
    "::", "::1", "fc00::1", "fd12::1", "fe80::1", "fe90::1", "febf::ffff", "ff02::1",
    "::ffff:127.0.0.1", "::ffff:7f00:0001", "::ffff:a00:1", "::ffff:c0a8:101", "not-an-ip"
  ]) {
    assert.equal(isPrivateOrLoopbackIp(blocked), true, `Expected blocked private/invalid IP: ${blocked}`);
  }
  for (const allowed of ["1.1.1.1", "8.8.8.8", "2606:4700:4700::1111"]) {
    assert.equal(isPrivateOrLoopbackIp(allowed), false, `Expected public IP allowed: ${allowed}`);
  }
});

await test("4. extract-social 真实联网抓取 B站公开视频（BV1GJ411x7h7）", async () => {
  if (isOffline) return "SKIP";
  const res = await extractSocialInput("https://www.bilibili.com/video/BV1GJ411x7h7");
  assert.equal(res.ok, true, `Bilibili live extract failed: ${res.error}`);
  assert.equal(res.platform, "B站");
  assert.ok(res.title && res.title.length > 0, "Title should be populated");
  assert.ok(Array.isArray(res.candidates) && res.candidates.length >= 1, "Should have >=1 candidate");
});

await test("5. bin/PromptDrawer.exe 新鲜度校验 + --self-test 全 9 项 C# 自检", () => {
  const exe = resolve(root, "bin", "PromptDrawer.exe");
  const dll = resolve(root, "bin", "PromptDrawer.dll");
  assert.ok(existsSync(exe) && existsSync(dll), "bin/PromptDrawer.exe or .dll missing");
  const latestSrc = newestSourceMtimeMs(resolve(root, "src"));
  const dllMtime = statSync(dll).mtimeMs;
  assert.ok(dllMtime >= latestSrc - 2000, `bin/PromptDrawer.dll is stale relative to src/ (${dllMtime} < ${latestSrc})`);

  const out = execFileSync(exe, ["--self-test"], { encoding: "utf8", timeout: 25000 });
  assert.ok(out.includes("ALL 9 C# SELF-TESTS PASSED"), `Unexpected self-test output:\n${out}`);
});

await test("6. 开源发布合规与脱敏红线扫描（MIT LICENSE / 零本机硬编码路径 / 零隐私残留）", () => {
  const licensePath = resolve(root, "LICENSE");
  assert.ok(existsSync(licensePath), "LICENSE file missing");
  const licenseText = readFileSync(licensePath, "utf8");
  assert.ok(licenseText.includes("MIT License") && licenseText.includes("QWERTY-1213"), "LICENSE must be MIT for QWERTY-1213");

  const gitignorePath = resolve(root, ".gitignore");
  assert.ok(existsSync(gitignorePath), ".gitignore file missing");
  const gitignoreText = readFileSync(gitignorePath, "utf8");
  assert.ok(gitignoreText.includes("data/*") && gitignoreText.includes("!data/settings.example.json"), ".gitignore must deny data/* and allow only data/settings.example.json");

  const exampleSettingsPath = resolve(root, "data", "settings.example.json");
  assert.ok(existsSync(exampleSettingsPath), "data/settings.example.json missing");
  const exampleSettings = JSON.parse(readFileSync(exampleSettingsPath, "utf8"));
  assert.equal(exampleSettings.watchFeishuInbox, false);
  assert.equal(exampleSettings.feishuInboxPath, "");
  assert.equal(exampleSettings.nodeExePath, "node");
  assert.deepEqual(exampleSettings.aiSearchConsentedEndpoints, []);
  assert.equal("aiSearchApiKey" in exampleSettings, false, "settings.example.json must never define plaintext aiSearchApiKey");

  const modelsText = readFileSync(resolve(root, "src", "Models", "PromptModels.cs"), "utf8");
  assert.ok(modelsText.includes("public bool WatchFeishuInbox { get; set; } = false;"), "WatchFeishuInbox default must be false");
  assert.ok(modelsText.includes("public string FeishuInboxPath { get; set; } = string.Empty;"), "FeishuInboxPath default must be empty");
  assert.ok(modelsText.includes('public string NodeExePath { get; set; } = "node";'), "NodeExePath default must be 'node'");
  assert.ok(!modelsText.includes("AiSearchApiKey "), "AppSettings must never persist plaintext AiSearchApiKey");

  // Construct forbidden patterns dynamically so this test file itself stays clean
  const forbidden = [
    new RegExp(["E", ":\\\\agent"].join(""), "i"),
    new RegExp(["E", ":\\\\ai-tools"].join(""), "i"),
    new RegExp(["C", ":\\\\Users\\\\"].join(""), "i"),
    new RegExp(["白", "毛", "酱"].join("")),
    new RegExp(["1073", "466425"].join("")),
    new RegExp(["Mate", "40"].join("\\s*"), "i"),
    new RegExp(["f039", "1e55bd"].join(""), "i"),
    new RegExp(["数字生命", "卡兹克"].join("")),
    new RegExp(["feishu-dual-", "bridge"].join(""), "i"),
    new RegExp(["sk", "-[A-Za-z0-9]{20,}"].join("")),
    new RegExp(["AIza", "[0-9A-Za-z_-]{20,}"].join("")),
    new RegExp(["gh[pousr]_", "[A-Za-z0-9_]{16,}"].join("")),
    new RegExp(["AKIA", "[0-9A-Z]{16}"].join("")),
    new RegExp(["-----BEGIN ", "[A-Z ]+ KEY-----"].join("")),
    new RegExp(["open\\.feishu\\.cn", "/open-apis/bot"].join("")),
    new RegExp(["cli_", "[a-f0-9]{16}"].join("")),
    new RegExp(["/Users/", "[A-Za-z0-9_.-]+/"].join("")),
    new RegExp(["/home/", "[A-Za-z0-9_.-]+/"].join("")),
  ];

  const mainCsText = readFileSync(resolve(root, "src", "Views", "MainWindow.xaml.cs"), "utf8");
  assert.ok(!mainCsText.includes("内置 4 套"), "MainWindow.xaml.cs must not hardcode stale '内置 4 套' preset count");

  const shaSumsPath = resolve(root, "release", "SHA256SUMS.txt");
  if (existsSync(shaSumsPath)) {
    const sumsRaw = readFileSync(shaSumsPath, "utf8");
    assert.ok(!sumsRaw.startsWith("\uFEFF"), "release/SHA256SUMS.txt must not have UTF-8 BOM");
    assert.ok(!sumsRaw.includes("\r"), "release/SHA256SUMS.txt must use LF line endings for cross-platform sha256sum -c");
  }

  const files = walkTrackedSourceFiles(root);
  assert.ok(files.length >= 25, `Expected >=25 tracked source files, found ${files.length}`);
  for (const file of files) {
    const text = readFileSync(file, "utf8");
    for (const re of forbidden) {
      assert.ok(!re.test(text), `Sensitive/local pattern ${re} leaked in ${file}`);
    }
  }
});

console.log(`\nSummary: ${passed} test suites passed${skipped ? `, ${skipped} skipped (offline/CI)` : ""}.`);
