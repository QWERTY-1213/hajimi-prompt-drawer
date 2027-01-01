# 哈吉米提示词抽屉（hajimi-prompt-drawer）

一个原生 Windows 桌面端的**贴边可折叠提示词抽屉**（`.NET 8 WPF`，零浏览器内核膨胀），围绕「日常刷到提示词 → 自动归类 / 拆卡入库 → 填参复制 / 一键粘贴 / 多卡连招编排」这条高频链路设计。

内置一套由 55 条 2025–2026 前沿一手方法论整理改写的精选提示词种子库（通过 `scripts/seed-prompts.mjs` 非破坏式生成，支持未改旧版基线安全迁移且严守用户自定义修改），涵盖推理红队、上下文与 Agent、编程审查、**🎨 美化设计（12 张跨媒介黄金矩阵 + [8 大流派实景图鉴](docs/design-style-gallery.md)）**、写作去 AI 味、生图视频、调研核验、提示词元工程与复盘规划 9 大类。

## 核心能力

- **双档思考搜索（本地意图 + AI 深思）**：
  - 搜索框直接说自然语言需求（如「我想做一个小程序」「写文章不想有 AI 味」），打字即触发离线本地意图引擎（毫秒级识别全周期卡片与自定义卡，显示逐卡阶段理由并支持 **「⚡ 一键带目标进连招台」**，短词/精确标题保持无打扰经典字面模式）；
  - 按回车或点 **`🧠 思考`** 按钮按需调用真实大模型（通过环境变量自动识别 `GEMINI_API_KEY` / `DEEPSEEK_API_KEY` / `OPENAI_API_KEY`，或设 `aiSearchProvider: "local"` 连本机 Ollama），首次联网前弹内联深色授权确认，仅外发脱敏后的查询词与卡片元数据（绝不发送正文与密钥），严锁发送目录白名单防幻觉，断网/超时/无 Key 自动无缝回退本地。
- **贴边折叠与全局热键**：一键折叠为屏幕边缘半透明胶囊（支持拖拽上下位置、单实例唤醒），默认 `Alt+P` 随时呼出，系统托盘常驻。
- **复制、填参、内置流派实景图鉴与焦点回贴**：
  - 支持识别正文中的 `{{变量}}` 槽位（自动忽略反引号代码里的示例占位符如 `` `{{变量名}}` ``），弹出极简填空框实时合成；遇到流派/风格槽位可直接点 **「🖼 看图选流派」**，弹出内置 8 大美学流派 2×2 实景对照图鉴窗口（支持放大原图、单选或 `2+3` 组合点选并一键回填，主抽屉底部与美化设计卡片亦可一键随时查阅）；
  - 「粘贴」写入剪贴板后自动切回上一个活动窗口发送 `Ctrl+V` 并收起抽屉。
- **多卡连招编排与冲突排雷台**：
  - 多选提示词或套用 6 套内置连招（含「小程序/新项目全周期」「界面高定全闭环」「旧界面无痛整容 + 视觉验收」等），自动按因果顺序纠偏、识别单轮 vs 多轮 / 新建 vs 存量翻新 / 跨模态 / 严格格式冲突，拆分为「本轮合体 / 下一轮接力 / 完工后再用」三桶；
  - 重复变量名自动加前缀隔离，启动连招后在顶部常驻持久化接力条（存 `data/compose-queue.json`，重启不丢）。
- **抖音 / B站提示词提取与自动拆卡**：
  - 内置零第三方依赖 Node.js 提取脚本 `scripts/extract-social.mjs`（仅放行官方白名单 HTTPS 域名并校验非内网 DNS），自动抓取 B站视频简介与高赞/置顶评论、解析抖音分享链接文案；
  - 离线加权分类器自动归类，检测到「1. / 2. / 3. …」编号合集时支持一键勾选拆分为多张独立卡片。
- **局域网扫码手机快传**：
  - 内置精准单网卡绑定的轻量 HTTP 接收端，每次启动（或切换监听网卡）自动轮换随机访问口令（仅当前会话有效），手机/平板连同一可信 Wi-Fi 扫码即可把刷到的提示词直送电脑入库并可选自动进剪贴板。
- **可选飞书远程传词（只读增量监听）**：
  - 出门不在同一 Wi-Fi 时，可在 `data/settings.json` 配置本地飞书桥接写入的 `feishuInboxPath` 并开启 `watchFeishuInbox`（兼容搭配 [feishu-agent-bridge](https://github.com/QWERTY-1213/feishu-agent-bridge) 或自建机器人写入的 JSONL 收件箱），只读按字节偏移监听 `#提示词` / `#存词` 消息，4 秒内同步入库。

## 目录结构

```text
.
├─ src/                          # .NET 8 WPF 主程序源码（零第三方 NuGet 依赖）
│  ├─ Models/PromptModels.cs     # 数据模型与默认配置
│  ├─ Services/                  # 原子存储、分类拆卡、双档思考搜索、连招编排、QR 编码、局域网服务、飞书监听、自检套件
│  └─ Views/                     # 主抽屉、编辑、填参、连招台、社媒导入、手机传词视图（Material 3 Dark）
├─ docs/
│  ├─ design-style-gallery.md    # 2026 美化设计 8 大核心流派编号速查与实景配图图鉴
│  └─ assets/                    # 两张 2×2 实景流派对照样板图
├─ scripts/
│  ├─ seed-prompts.mjs           # 55 条精选词非破坏式增量合入脚本（Node ESM，零依赖）
│  └─ extract-social.mjs         # B站 / 抖音链接提取脚本（Node ESM，零依赖 + SSRF 防护）
├─ data/
│  └─ settings.example.json      # 配置文件示例（真实运行态 data/*.json 与 .bak 均在 .gitignore 中）
├─ tests/
│  └─ test-prompt-drawer.mjs     # 全栈自动化回归测试（含 C# --self-test 全 8 项 + 合规脱敏门禁）
├─ build.ps1                     # 一键 Release 编译、词库初始化、测试与双版本打包脚本
├─ 启动提示词抽屉.vbs             # 无黑窗快捷启动器
├─ LICENSE                       # MIT License
├─ THIRD-PARTY-NOTICES.txt       # 第三方组件（standalone 内置 .NET 8 Runtime）许可声明
└─ .github/workflows/ci-release.yml
```

## 快速开始

### 方式一：直接下载 Release 预编译包（推荐）

前往 [Releases](https://github.com/QWERTY-1213/hajimi-prompt-drawer/releases) 下载对应压缩包（均已预置 55 条干净初始词库）：

- **免装环境绿色版**：`hajimi-prompt-drawer-<version>-win-x64-standalone.zip` — 自带 .NET 8 Windows 运行时，解压到**用户可写目录**后双击 `启动提示词抽屉.vbs` 即用。
- **轻量版**：`hajimi-prompt-drawer-<version>-win-x64-framework-dependent.zip` — 体积约 1.6 MB（程序与词库压缩后不足 400 KB，另含约 1.3 MB 的 2 张高清流派样板图），需系统已安装 [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)。

> 路径提示：程序以 `bin/PromptDrawer.exe` 所在位置向上定位 `data/` 与 `scripts/`（不依赖当前工作目录），并会在 `data/` 目录读写词库和 `.bak` 备份；请勿解压到 `C:\Program Files` 等只读受保护目录。

### 方式二：从源码一键编译

**前置条件**：
- Windows 10 / 11（x64）
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（或兼容编译 `net8.0-windows` 的 .NET 9 SDK）
- [Node.js >= 18](https://nodejs.org/)（用于初始化 55 条词库、抖音/B站链接提取与运行自动化测试）

```powershell
git clone https://github.com/QWERTY-1213/hajimi-prompt-drawer.git
cd hajimi-prompt-drawer

# 一键 Release 编译到 bin/ 并生成初始 55 条词库（未装 Node 时会报错提醒；仅编译可执行文件可加 -SkipSeed）
.\build.ps1

# 启动抽屉（无黑窗，右下角系统托盘常驻）
wscript.exe .\启动提示词抽屉.vbs
```

## 可选配置（`data/settings.json`）

首次运行后程序会自动在 `data/` 读写个人数据；如需手动预设，可复制 `data/settings.example.json` 为 `data/settings.json`：

- `nodeExePath`：默认 `"node"`（从系统 `PATH` 查找）；若 Node 未入 `PATH`，可改为本机 `node.exe` 的绝对路径。
- `watchFeishuInbox` / `feishuInboxPath`：默认关闭且路径为空；如需外出远程传词，将 `feishuInboxPath` 指向你的飞书机器人持续追加写入的 `inbox.jsonl`（每行需为含 `messageId` 和 `text` 字段的 UTF-8 JSON），再设为 `true` 重启即可。
- `lanPort`：局域网手机快传起始端口（默认 `18765`，端口冲突时自动顺延尝试）。
- `aiSearchProvider` / `aiSearchModel` / `aiSearchEndpoint` / `aiSearchApiKeyEnvVar` / `aiSearchTimeoutSeconds`：双档思考搜索配置（默认 `"auto"`，仅从系统环境变量读取 `GEMINI_API_KEY` / `DEEPSEEK_API_KEY` / `OPENAI_API_KEY`，**不在配置文件中持久化明文密钥**；设为 `"local"` 可免 Key 连接本机 Ollama `http://127.0.0.1:11434/v1/chat/completions`；设为 `"off"` 仅使用离线本地意图引擎）。

## 测试与验证

```powershell
# 运行完整回归测试（含 B站公开视频真实抓取 + C# 8 项自检 + 脱敏红线检查）
.\build.ps1 -Test

# 跳过在线社媒抓取测试（CI 默认模式；注：dotnet 还原仍需本地缓存或联网）
.\build.ps1 -Test -Offline

# 本地打包双版本 Release 压缩包与 SHA256SUMS.txt（默认先过测试门禁，打包后自动解压验收）
.\build.ps1 -Package -Version v1.1.0
```

C# 内置自检（`bin/PromptDrawer.exe --self-test`）覆盖 9 项确定性验证：
1. ISO/IEC 18004 QR 码 V1–V6 编码/解码与 Reed-Solomon 零伴随式校验；
2. `{{变量}}` 槽位提取与反引号元数据防泄露；
3. `PromptStore` 原子写入、`.bak` 备份、损坏 JSON 隔离与无损恢复；
4. `LanPushServer` 口令鉴权、HTTP 畸形头/截断包拦截与重启口令轮换；
5. `FeishuInboxWatcher` 字节偏移增量监听、历史跳过与坏行隔离；
6. 离线分类器、ASCII 词边界保护、编号合集拆卡与幂等重分类；
7. 7 层连招索引、因果重排、冲突排雷与持久化接力队列恢复；
8. 双档思考搜索：离线意图匹配/自定义卡命中/字面优先、出站隐私脱敏、私网 SSRF/302 重定向/256 KiB 响应体拦截、发送目录白名单、Gemini/OpenAI 回环模拟、缓存与 500 优雅回退；
9. 内置 8 大美化流派图鉴：目录完整性、编号/组合格式化与边界解析、流派槽位识别、实景样板图内存流零锁解码与缺失降级。

## 安全边界与已知限制

- **仅限 Windows 桌面与可写目录**：底层依赖 WPF 与 Win32 焦点/剪贴板/热键 API，不支持 macOS / Linux；运行期需在程序根目录的 `data/` 下原子写入 JSON 与 `.bak` 备份，请放在用户有写权限的目录（若磁盘只读或文件被占锁，会触发保护性告警而不破坏原库）。
- **局域网快传仅用于可信 Wi-Fi**：手机传词通道走本地局域网 HTTP + 启动/切网卡轮换会话口令（会话期间可连续提交多条），适合家庭/个人可信网络传提示词，请勿在公共 Wi-Fi 使用或传输账号密码/密钥。
- **AI 深思与代理边界**：仅在用户主动按回车/点「🧠 思考」并经首次弹窗确认后外发脱敏查询词与卡片元数据（绝不发正文与密钥）；若系统启用了 HTTP 代理且配置了非官方自定义 `aiSearchEndpoint`，域名解析会经由系统代理完成，请仅在可信代理环境下使用自定义端点。
- **社媒提取受上游风控影响**：B站/抖音页面结构与风控策略可能随时变动；`extract-social.mjs` 仅访问公开页面/接口、不保存任何 Cookie，如遇平台限流可直接在手机或浏览器复制文案后点「粘剪贴板」入库。
- **内置词库版权与归属声明**：`scripts/seed-prompts.mjs` 中的 55 条中文模板均为本仓库作者结合 2025–2026 公开工程方法论与实践思路独立撰写的原创中文模板，与源码一并以 MIT License 发布；每条附带的 `source` / `sourceUrl` 仅用于标注灵感来源与延伸阅读，不构成第三方原文转载或官方背书。如有任何归属或措辞异议，请提 Issue 处理。

## License

本仓库源码与内置 55 条原创中文模板采用 [MIT License](./LICENSE)。免环境绿色版压缩包中随附的 Microsoft .NET 8 运行时同样遵循 MIT License，详见 [THIRD-PARTY-NOTICES.txt](./THIRD-PARTY-NOTICES.txt)。
