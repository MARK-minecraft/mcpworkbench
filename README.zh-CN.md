<p align="center"><img src="docs/assets/logo.png" alt="McpWorkbench logo" width="98" height="98"></p>

# McpWorkbench

简体中文 | [English](README.md)

本地 MCP（Model Context Protocol）配置与运行时工作台：把散落在 Claude Desktop、Cursor、VS Code、Windsurf 里的 MCP 服务配置集中管理，提供风险标注与机密掩码、进程树托管、内置测试台、快照回滚、批量校验、单向导出与审计；同时支持 **Agent 看板**（统一 Claude Code、Codex、Cursor、Gemini CLI、Windsurf、Cline、OpenCode、Aider 与托管桥调用的任务阶段）、**简体中文 / English 界面**、**内置服务模板**、**命令行快速添加**与**脱敏诊断报告**，以及 **Streamable HTTP** 远程传输、**MSI 安装包**、**代码签名钩子**与**应用内自动更新**。全部数据保存在本机，离线可用。

- 技术栈：.NET 8 + WPF（WPF-UI Fluent）+ CommunityToolkit.Mvvm；SQLite（WAL）+ Dapper + 手写迁移；Windows JobObject 进程托管；DPAPI（CurrentUser）加密机密。
- 默认数据目录：`%LOCALAPPDATA%\McpWorkbench\`（`workbench.db`、`logs\`、`backups\exports\`、`updates\`）；可用环境变量 `MCPWB_DATA_DIR` 或启动参数 `--data-dir <目录>` 覆盖（`mcpwb-bridge.exe` 同样支持 `--data-dir`）。
- 官网与文档已启用 GitHub Pages（<https://mark-minecraft.github.io/mcpworkbench/>）：**英文为默认首页**（`docs/index.html`、`docs/docs.html`），中文位于 `docs/zh/`。
- 不在范围内（未实现）：云同步、多用户、远程部署、完整沙箱。

## 下载与安装

从 [Releases](https://github.com/MARK-minecraft/mcpworkbench/releases/latest) 获取：

| 产物 | 说明 |
| --- | --- |
| `McpWorkbenchSetup.msi` | **推荐**。按用户安装到 `%LOCALAPPDATA%\Programs\McpWorkbench`，无需管理员权限，创建开始菜单快捷方式；固定 UpgradeCode + MajorUpgrade，支持静默安装与原位升级 |
| `McpWorkbench-<版本>-win-x64.zip` | 便携版 / 更新包：解压得到 `McpWorkbench.exe` 与 `mcpwb-bridge.exe`（必须同目录），也可作为自动更新包 |
| `McpWorkbench.exe`、`mcpwb-bridge.exe` | 自包含单文件（无需预装 .NET 运行时） |
| `updates.json` | 自动更新清单（版本、说明、下载地址、SHA-256、大小） |
| `SHA256SUMS.txt` | 所有产物的 SHA-256 校验和 |

```powershell
# 静默安装 / 卸载
msiexec /i McpWorkbenchSetup.msi /qn
msiexec /x McpWorkbenchSetup.msi /qn

# 校验下载
Get-FileHash .\McpWorkbenchSetup.msi -Algorithm SHA256   # 对照 SHA256SUMS.txt
Get-AuthenticodeSignature .\McpWorkbench.exe | Format-List Status, SignerCertificate
```

> **SmartScreen 说明**：未签名的构建首次运行会弹出“Windows 已保护你的电脑”。发布脚本内置 `signtool` 签名钩子（SHA-256 + RFC 3161 时间戳），正式分发请使用你自己的 OV / EV 代码签名证书；新证书仍需要一段时间的信誉积累。请只从本仓库 Releases 下载并核对哈希。

## 快速开始（源码构建）

```powershell
# 还原并构建
dotnet build McpWorkbench.sln

# 运行桌面应用（开发态）
dotnet run --project src\McpWorkbench.App

# 回归测试（72 个用例）
dotnet test tests\McpWorkbench.Tests\McpWorkbench.Tests.csproj

# 发布：两个自包含单文件 + MSI + zip + updates.json + SHA256SUMS.txt → publish\
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1 `
  -UpdateBaseUrl https://github.com/MARK-minecraft/mcpworkbench/releases/latest/download

# 带代码签名（PFX 口令也可放环境变量 MCPWB_PFX_PASSWORD）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1 `
  -UpdateBaseUrl https://github.com/MARK-minecraft/mcpworkbench/releases/latest/download `
  -CertPfx C:\certs\mcpworkbench.pfx -CertPassword $env:PFX_PASS
```

脚本参数：`-Configuration`（默认 `Release`）、`-Runtime`（默认 `win-x64`）、`-Version`（默认读 csproj `<Version>`）、`-Output`（默认 `publish`）、`-AboutUrl`、`-UpdateBaseUrl`、`-CertPfx` / `-CertPassword` / `-CertThumbprint` / `-TimestampUrl`、`-SkipInstaller`。构建 MSI 需要 WiX 4（缺失时脚本自动 `dotnet tool install --tool-path .tools wix --version 4.0.6`）。

## 界面

左侧导航共 8 页（另含 7 个对话框：确认、风险确认、服务编辑、导入向导、导出目标编辑、模板选择、命令行快速添加）：

| 页面 | 能力 |
| --- | --- |
| 概览 | 服务/风险/快照/导出统计（含 stdio / SSE / HTTP 分布）、高风险服务列表、最近审计、最近批量校验 |
| 服务器 | 搜索与筛选（风险/启用/状态灯）、新建（空白 / 8 个内置模板 / 粘贴一行命令）/编辑/删除、批量勾选删除与启用停用、批量校验、导入向导 |
| 测试台 | 对选中服务真实连接：stdio、SSE 或 Streamable HTTP 握手、列工具、选工具填 JSON 参数调用、帧流与 stderr 探针分离查看、断开/切换页面自动断开 |
| Agent 看板 | 统一展示托管桥、hooks 端口、日志适配器与进程兜底会话：阶段徽标（排队 / 运行中 / 等待确认 / 已完成 / 失败）、最近动作、用时、来源、工具统计、监听状态、筛选、切到应用窗口、终止进程兜底会话、清空看板 |
| 快照中心 | 创建全量快照、选择两个快照对比（机密掩码显示）、回滚到所选快照 |
| 导出中心 | 管理导出目标（主机类型、输出路径、启用、兼容/托管模式）、预览差异与警告、执行导出、查看导出审计 |
| 审计日志 | 主库审计与导出 JSONL 审计分流查看、按级别筛选、刷新 |
| 设置 | 界面语言（跟随系统 / 简体中文 / English，保存后重启生效）、测试台/批量校验超时、机密掩码样式（实时预览）、数据目录与各文件路径、Agent 集成（hooks 地址与监听状态）、导出脱敏诊断报告、**软件更新**（更新源、当前版本、检查/下载/安装） |

## 关键行为

### 主库与机密

- 表：`servers`、`server_env`、`server_risks`、`snapshots`、`export_targets`、`validation_runs`、`validation_items`、`tool_cache`、`audit_logs`、`app_settings`、`schema_migrations`。
- 环境变量值与机密请求头的值以 DPAPI（CurrentUser）密文存于 `value_encrypted`；快照保存全量规范化 JSON 时机密同样保持密文，回滚后重新导出与回滚前逐字节一致。
- 界面、预览、快照差异、日志、审计、探针 stderr 摘要均不出现机密明文，只显示末 4 位（`dots_tail`：`••••` + 末 4 位；`tail_only`：仅末 4 位）。`Redaction.Scrub` 负责日志、审计与网络错误正文脱敏。

### 风险模型

`RiskEngine.Assess` 标签与权重：本地命令 `LocalCommand`(1)、文件访问 `FileAccess`(2)、网络访问 `NetworkAccess`(1)、机密环境变量 `SecretEnv`(1)；配置了机密请求头额外 +1。远程传输（SSE 与 Streamable HTTP）均记 `NetworkAccess`。总分 ≤1 为低风险、=2 为中风险、≥3 为高风险。高风险服务在启用、调用工具、导出前需要显式确认并写审计。

### 传输

| 传输 | 行为 |
| --- | --- |
| `stdio` | 匿名管道 → `CreateProcessW`（挂起 + 无窗口）→ JobObject（`KILL_ON_JOB_CLOSE`）→ 恢复线程；`.cmd/.bat` 经 `cmd.exe /d /s /c`；参数按 Windows/MSVC 规则转义；JSON-RPC 2.0 行帧 |
| `sse`（旧版远程） | GET 事件流取 `endpoint`，POST 请求，消费 `message` 事件；兼容 2024-11-05 方案 |
| `streamable-http` | 向单一端点 POST JSON-RPC，`Accept: application/json, text/event-stream`；响应可为 JSON 或 SSE 事件流；保存 `Mcp-Session-Id` 并在后续请求回传，协商后附带 `MCP-Protocol-Version`；`202` 视为已受理；非 2xx 读取并脱敏错误正文，`404` 提示会话失效；关闭时尽力发送 `DELETE`；不自动跟随重定向，不主动开启 GET 推送流 |

`McpClient` 对三类传输统一执行 `initialize → notifications/initialized → tools/list`（支持 cursor 分页）→ `tools/call`；超时发送 `notifications/cancelled` 且会话可继续使用。测试台每次连接生成独立的协议帧日志与 stderr 日志（位于 `logs\testbench\`），界面分别展示；高风险服务调用工具前弹出风险确认。

### 导入

- 扫描本机已知宿主配置文件（只读），或直接粘贴 JSON 文本（支持 `//`、`/* */` 注释与尾逗号）。
- 识别 `mcpServers`（Claude Desktop / Cursor / Windsurf）与 `servers`（VS Code，带 `type`）；自动识别机密字段/请求头。
- **传输判定**：`type` 为 `stdio` 或有 `command` → stdio；`type` 为 `sse`，或仅 `url` 且路径（去尾斜杠）以 `/sse` 结尾 → SSE；`type` 为 `http` / `https` / `streamable-http` / `streamable_http` / `streamablehttp`，或仅 `url` 且不是 `/sse` 形态 → Streamable HTTP。远程条目缺 URL 报错，非 http/https URL 给出警告。
- 冲突项逐条处置：跳过 / 覆盖（沿用原 Id，保留创建时间）/ 改名（保留名字后缀区分，生成新 Id）；确认后在一个事务内落库。

### 批量校验

固定 4 路并发，逐服务完成初始化握手并记录 `ok / spawn_failed / handshake_failed / timeout` 四态（远程传输的连接错误归入 `handshake_failed`）；20 个真实 mock 服务在 60 秒内完成（测试用例覆盖）。结果落入 `validation_runs / validation_items` 并用于服务器列表状态灯。

### 快照与回滚

快照为全量规范化状态（服务、环境变量密文、风险标签、启停、策略名单），回滚前自动再打一份快照。回滚后所有表状态与快照一致，随后重新导出与回滚前逐字节相同。

### 单向导出

- 只读仓储 → 规范化服务（仅启用项）→ 主机适配器 → 确定性 JSON（键排序、固定缩进、末尾换行）→ 写临时文件并 `Flush(true)` → `File.Replace`/`File.Move` 原子替换；旧文件备份到 `backups\exports\<host>\`。
- 若现有文件与新内容逐字节相同则跳过（幂等）；保留目标文件中不归本工具管理的未知键；导出全程不写主库（主库哈希不变），审计只追加到 `logs\audit-export.jsonl`。
- 主机差异：Claude Desktop / Windsurf 的 `mcpServers` 条目不写 `type`，Cursor 写 `type`，VS Code 根键为 `servers` 且写 `type`；远程地址键默认 `url`，Windsurf 为 `serverUrl`。写 `type` 的宿主：SSE 写 `type: "sse"`，Streamable HTTP 写 `type: "http"`。
- 兼容模式写出真实命令、参数、环境变量与 cwd；托管模式 stdio 服务只写 `command=<应用目录>\mcpwb-bridge.exe` 与 `args=["--server","<id>"]`，真实命令与机密在运行时由桥接从主库读取。SSE / Streamable HTTP 远程服务没有本地子进程，托管模式下仍直连导出并给出警告。
- 高风险服务导出前必须确认，否则拒绝导出并写审计；停用的目标或损坏的现有 JSON 同样拒绝。

### 托管模式代理桥 `mcpwb-bridge.exe`

```
mcpwb-bridge --server <服务Id> [--data-dir <目录>]
```

- 从主库读取并解密服务配置，用 JobObject 启动真实 stdio 服务，在宿主与子进程间双向透传协议帧（stdout 只输出协议帧）。
- `tools/call` 按服务的工具 allow/deny 名单拦截，拒绝时返回 JSON-RPC 错误 `-32003`（原因 `deny_list` 或 `not_in_allow_list`）。
- 审计事件写入主库：`bridge.start / bridge.handshake / bridge.tool_call / bridge.tool_result / bridge.tool_denied / bridge.exit / bridge.error`。
- stderr 脱敏后追加到 `logs\bridge\<服务Id>.stderr.log`；桥接被强杀时 Job 关闭会连带终止真实服务进程树。

### Agent 看板与适配器

应用内运行本地守护，把所有来源归一为统一任务模型：**阶段**（排队 / 运行中 / 等待确认 / 已完成 / 失败）+ **最近动作** + **用时**。各应用对“进度”的定义不同，因此只展示这些归一字段。

- **托管桥事件**：`mcpwb-bridge` 把 `start / progress / tool_start / tool_end / tool_denied / complete` 追加到 `agents\bridge-events.jsonl`（标题为服务名，记录工具名，会话为桥接进程），守护实时 tail 该文件，因此每个经桥转发的 `tools/call` 都会出现在看板。
- **Hooks 接收端口（仅回环）**：`http://127.0.0.1:47821` —— `POST /hook/{agent}` 或 `POST /events?agent=<agent>`（也可 `POST /events` 并在 JSON 内带 `agent`），`GET /health` 探活。兼容 Claude Code hooks（`hook_event_name`：`UserPromptSubmit`、`PreToolUse`、`PostToolUse`、`PermissionRequest`、`Notification`、`Stop` 等）、Codex notify（`agent-turn-complete`、`thread-id`、`last-assistant-message`）、Cursor hooks（`beforeShellExecution`、`afterShellExecution`、`afterFileEdit`、`beforeMCPExecution`、`afterMCPExecution`、`beforeReadFile`、`beforeSubmitPrompt`、`stop`）与自定义 webhook（`agent` / `event` / `type` / `status`）。
- **日志适配器**：增量 JSONL tailer 读取 Claude Code（`~/.claude/projects`）、Codex（`~/.codex/sessions`）、Cursor（`%APPDATA%\Cursor\logs`、`~/.cursor/agents`）、Gemini CLI（`~/.gemini/tmp`）、Windsurf（`~/.codeium/windsurf`、`~/.windsurf`）、Cline（`%APPDATA%\Code\User\globalStorage\saoudrizwan.claude-dev\tasks`）、OpenCode（`~/.local/share/opencode`）与 Aider（`~/.aider`）；目录不存在或无法识别的行自动忽略。
- **进程兜底**：守护定时扫描 `claude`、`codex`、`Cursor`、`gemini`、`Windsurf`、`opencode` 进程；存活但未识别到日志事件的显示为“进程存活（未识别到日志事件）”（`proc-<pid>`），退出后收敛为已完成。真实 bridge / hook / log 事件始终优先于进程兜底。
- **容错与持久化**：损坏的 JSON 行与字段被跳过，无法识别的负载返回 HTTP 202 `{accepted:false}`，解析失败不修改已有会话状态。归一事件追加到 `agents\activity.jsonl`（启动时回放最后 256 KB，重启后看板仍在）；“清空看板”只清理会话与该文件。
- **提醒与控制边界**：进入等待确认或失败时，右下角弹出浮层提醒并在主窗口显示 Toast，点击浮层跳到 Agent 看板。暂停 / 批准没有通用接口：看板最多只能切到对应应用窗口，以及对进程兜底会话在确认后终止进程（桥接与日志会话没有可控进程）。

### 模板、命令行与诊断报告

- **服务模板**：内置 8 个模板（filesystem、fetch、time、memory、sequential-thinking、everything、git、remote-http）；选择后打开预填的编辑窗口，新服务默认停用并经风险引擎评估，由用户确认后再启用。
- **命令行快速添加**：粘贴一行启动命令（如 `npx -y @modelcontextprotocol/server-memory "C://Data Dir"`），按 Windows 引号与反斜杠转义规则解析为 stdio 服务草稿（实时预览，默认停用）。
- **脱敏诊断报告**：设置页“导出脱敏诊断报告”生成 `mcpwb-diagnostics/1` JSON：应用版本、环境、数据目录是否存在及大小、服务数量、风险分布、传输分布、快照与最近校验摘要、逐服务计数（参数、环境变量、机密环境变量、请求头、机密请求头、工具白名单/黑名单）与导出目标；不含命令、URL、环境变量值、请求头值或任何机密。

### 界面语言

- 界面语言可选跟随系统 / 简体中文 / English（`app_settings.language`）；切换后提示重启应用，重启后生效，服务配置、审计与数据不受影响。
- 源码文案保持简体中文；英文模式下由内嵌目录（`Localization/en-US.json`：精确匹配 + `{0}` 模板）在运行时翻译领域消息、对话框、绑定文本、标题、工具提示、标签与表格列头，未命中的文案原样显示。

### 自动更新

- 更新清单 `updates.json`（camelCase）：`version`、`notes`、`publishedAt`、`url`、`sha256`、`size`。发布脚本自动生成。
- 在「设置 → 软件更新」填写更新源完整 URL（存 `app_settings.update_feed_url`，仅允许 https，回环地址可用 http 便于测试），点击“检查更新”比较版本，点击“下载并安装更新”：
  1. 下载到 `%LOCALAPPDATA%\McpWorkbench\updates\`，流式计算 SHA-256，校验大小与哈希（单包上限 1 GB，清单上限 256 KB，超时 15 秒）；
  2. 解压到暂存目录 `stage-xxx\payload`，要求包含 `McpWorkbench.exe` 与 `mcpwb-bridge.exe`，随后删除 zip；
  3. 启动暂存目录里的 `McpWorkbench.exe --apply-update <payloadDir> <installDir> <pid>`，当前进程退出；
  4. 新进程等待旧进程退出（最多 30 秒），逐文件复制为 `.new` 后原子改名（带 25 次 × 300 ms 重试），并重启工作台；日志写入 `logs\update.log`。
- 应用启动首行解析 `--apply-update`：命中则以 `ShutdownMode.OnExplicitShutdown` 执行更新器后退出，不加载主界面。

### 代码签名

- `publish.ps1` 自动定位 `signtool.exe`（PATH 或 `Windows Kits\10\bin\*\x64\`），支持 PFX（`-CertPfx` + `-CertPassword` / `MCPWB_PFX_PASSWORD`）或证书存储指纹（`-CertThumbprint`），摘要 SHA-256，RFC 3161 时间戳。
- 顺序：签名 `McpWorkbench.exe` 与 `mcpwb-bridge.exe` → 构建 MSI → 签名 MSI。未提供证书时跳过并打印警告。

## 官网、文档与开源仓库

```
docs/                         静态官网（无构建依赖，GitHub Pages 源目录）
├─ index.html                 英文落地页（默认首页）：功能、传输、安全、下载、更新
├─ docs.html                  英文完整文档：安装、导入、传输、安全、导出、更新、构建
├─ zh/                        中文版落地页与文档（index.html / docs.html）
├─ styles.css                 全站样式
└─ .nojekyll                  跳过 Jekyll 处理
.github/
├─ workflows/ci.yml           push / PR：构建 + 测试 + 上传 trx
├─ workflows/release.yml      tag v* 或手动触发：测试 → publish.ps1（含签名 secrets）→ GitHub Release
└─ ISSUE_TEMPLATE/            bug_report.yml / feature_request.yml / config.yml
installer/Product.wxs         WiX 4 perUser MSI 定义
LICENSE (MIT) · CHANGELOG.md · CONTRIBUTING.md · SECURITY.md
```

- **启用官网**：仓库 Settings → Pages → Source 选 `main` 分支 `/site` 目录。
- **发布版本**：`git tag v1.0.1 && git push --tags`。工作流使用 `SIGNING_PFX_BASE64` 与 `SIGNING_PFX_PASSWORD` 两个 secrets 还原签名证书；未配置时跳过签名并给出警告。
- **仓库地址**：项目主页是 `https://github.com/MARK-minecraft/mcpworkbench`，文档站是 `https://mark-minecraft.github.io/mcpworkbench/`，站点、文档与模板中的链接均已指向这里。`release.yml` 自动读取当前仓库，`publish.ps1` 默认的 `-UpdateBaseUrl` / `-AboutUrl` 也指向该仓库的 Releases；若将来改名或转移仓库，全局替换这两处地址即可。

## 方案结构

```
McpWorkbench.sln
├─ src/
│  ├─ McpWorkbench.Core      领域模型、风险与掩码、导入规划、快照、导出（适配器/原子写/差异）、模板、诊断报告、本地化、Agent 适配器、更新清单与更新器
│  ├─ McpWorkbench.Data      SQLite 连接与迁移、Dapper 仓储、DPAPI 保护器、JSONL 导出审计
│  ├─ McpWorkbench.Runtime   JobObject/进程托管、stdio / SSE / Streamable HTTP 客户端、探针、批量校验
│  ├─ McpWorkbench.Bridge    托管模式代理桥（mcpwb-bridge.exe）
│  └─ McpWorkbench.App       WPF + Fluent 界面（7 页 + 5 对话框、--apply-update 更新入口）
├─ tests/
│  ├─ McpWorkbench.Tests     72 个 xUnit 测试（数据、导入、风险、运行时、导出、桥接 E2E、Streamable HTTP、更新器、模板、诊断、本地化、Agent 适配器）
│  ├─ MockMcpServer          可配置的真实 stdio / SSE mock MCP 服务
│  └─ TestHost               验证强杀宿主回收进程树的辅助程序
├─ installer/Product.wxs     WiX 4 perUser MSI
├─ scripts/publish.ps1       发布脚本（构建、签名、MSI、zip、updates.json、SHA256SUMS.txt）
├─ docs/                     官网与文档站点（英文默认 + zh/ 中文；GitHub Pages 源）
└─ .github/                  CI / Release 工作流与 Issue 模板
```

## 数据目录布局

```
%LOCALAPPDATA%\McpWorkbench\        （或 MCPWB_DATA_DIR / --data-dir 指定目录）
├─ workbench.db                     SQLite 主库（WAL，busy_timeout，外键级联）
├─ agents\                          Agent 看板活动记录与桥接事件暂存
│  ├─ bridge-events.jsonl           mcpwb-bridge 追加的工具调用事件
│  └─ activity.jsonl                归一后的 hook / log / bridge 事件（启动回放最后 256 KB）
├─ logs\
│  ├─ workbench.log                 应用与领域日志（已脱敏）
│  ├─ audit-export.jsonl            导出审计（独立 JSONL，不写主库）
│  ├─ update.log                    更新应用日志
│  ├─ testbench\                    测试台协议帧与 stderr 探针日志
│  └─ bridge\                       桥接日志、各服务 stderr（脱敏）
├─ backups\exports\<host>\          导出前的旧文件备份
└─ updates\                         暂存的更新包与解压后的 payload
```

## 验收要点对照

| 要点 | 实现与验证 |
| --- | --- |
| 完全离线可用 | 无后台联网；SQLite + 本地文件；自包含单文件发布；仅在你点击“检查更新”时才访问更新源 |
| 宿主被杀 3 秒内子进程树消失 | JobObject `KILL_ON_JOB_CLOSE` + `ManagedProcess_dispose_terminates_process_tree`、`Killing_host_process_terminates_managed_tree_via_job_close` |
| 测试台真实握手/列工具/调工具，协议流与 stderr 分离 | `Stdio_client_handshakes_lists_tools_and_calls_tools`、`Sse_client_uses_endpoint_post_and_message_events`、`Streamable_http_client_posts_json_tracks_session_and_terminates`、`Streamable_http_client_reads_sse_responses_and_progress_notifications`、`Probe_redacts_secret_values_from_stderr_excerpt` |
| Streamable HTTP 错误分类与脱敏 | `Streamable_http_errors_are_classified_and_scrubbed`、`Streamable_http_probe_succeeds_and_missing_session_is_classified`、`Risk_streamable_http_is_network_and_secret_header_raises_to_high` |
| 导出幂等且原子、主库哈希不变 | `Export_is_atomic_idempotent_preserves_unknown_keys_and_does_not_touch_db`、`Adapters_emit_host_specific_schema_and_wrappers` |
| 主库与日志无 secret 明文 | DPAPI 密文落库 + 全链路掩码/脱敏，`Server_roundtrip_encrypts_secrets_at_rest`、`Snapshot_diff_masks_secret_values`、`Redaction_scrubs_all_secret_occurrences` |
| 快照回滚后重新导出逐字节一致 | `Snapshot_rollback_then_export_matches_pre_rollback_bytes` |
| 20 服务批量校验 60 秒内完成 | `Batch_validation_of_twenty_real_mock_servers_finishes_under_sixty_seconds` |
| 自动更新校验与替换 | `Update_check_compares_versions_and_reports_errors`、`Update_download_verifies_hash_and_stages_payload`、`Update_installer_replaces_files_without_restart`；`McpWorkbench.exe --apply-update` 实测入口与 `logs\update.log` |
| 安装包 | WiX 4 `installer/Product.wxs` 产出 `McpWorkbenchSetup.msi`；本机实测 `/i /qn` 安装（两个 exe + 开始菜单快捷方式）与 `/x /qn` 卸载清理 |
| 代码签名 | `publish.ps1 -CertPfx` 自签测试证书实测两个 exe 签名成功；`signtool verify /pa` 验证通过（正式证书需自行提供） |
