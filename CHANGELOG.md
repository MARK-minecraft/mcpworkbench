# 更新日志

## v1.1.1（2026-12-20）

### 修复
- **英文界面切换后仍显示中文**：重写运行时 WPF 翻译器（`UiTextTranslator`），由“Loaded 事件钩子”改为 200ms 定时扫描已打开窗口可视树与 Popup 弹出层（`TextBlock`、`Run`、`ContentControl`/`Presenter` 字符串内容、`HeaderedContentControl`、WPF-UI `TitleBar` 标题、工具提示、`DataGrid` 列头），仍用 `SetCurrentValue` 保留数据绑定；绑定文本更新、虚拟列表行与新打开的对话框都能自动翻译。
- 英文目录修订：`高风险服务` → `High-risk services`、`风险分布` → `Risk distribution`、` 个 · ` 不再误译为 `indivual ·`，品牌副标题缩短为 `Local · Managed · Audited`。
- Agent 看板不再复活陈旧会话：启动回放只保留最近 12 小时内的事件，日志适配器首次发现旧文件直接跳过（已跟踪文件继续增量 tail），避免数月前的 Claude Code 日志显示为“运行中 · 4000+ 小时”。

## v1.1.0（2026-12-20）

### 品牌与界面
- 全新品牌图标：应用图标、窗口品牌区、官网 favicon / logo / 社交卡片与 README 统一替换。
- 界面语言：跟随系统 / 简体中文 / English（设置页切换，提示重启后生效）；内嵌英文目录（精确 + `{0}` 模板）与运行时 WPF 文本翻译器，覆盖领域消息、对话框、绑定文本、标题、工具提示、标签与表格列头。

### Agent 看板（新模块）
- 本地守护进程统一采集：托管桥事件（`agents/bridge-events.jsonl`）、回环 hooks 接收端口 `127.0.0.1:47821`（`POST /hook/{agent}`、`POST /events`、`GET /health`，兼容 Claude Code hooks、Codex notify、Cursor hooks 与自定义 webhook）、JSONL 日志 tailer（Claude Code、Codex、Cursor、Gemini CLI、Windsurf、Cline、OpenCode、Aider）与进程存活兜底。
- 统一任务模型：排队 / 运行中 / 等待确认 / 已完成 / 失败，展示阶段 + 最近动作 + 用时；事件持久化到 `agents/activity.jsonl`。
- Agent 看板页面：状态与来源徽标、工具调用统计、按阶段 / Agent 筛选、切到应用窗口、终止兜底进程、清空看板；等待确认 / 失败时右下角浮层提醒 + 窗口内 Toast。
- 托管桥 `mcpwb-bridge.exe`：启动、握手、`tools/call` 开始/结束/拒绝与退出均上报看板事件。

### 模板、命令行与诊断
- 内置 8 个服务模板（filesystem、fetch、time、memory、sequential-thinking、everything、git、remote-http），新建默认停用。
- 命令行快速添加：按 Windows 引号 / 反斜杠规则解析一行启动命令为 stdio 服务草稿，实时预览。
- 脱敏诊断报告导出（`mcpwb-diagnostics/1`）：版本、环境、数量、风险分布、校验摘要与导出目标，不含命令、URL、环境变量值或任何机密。

### 测试
- 新增 13 个测试（模板、命令行解析、诊断报告、语言设置与英文目录、Agent 状态机、hooks 映射、日志解析、hooks 端口、守护采集与清空），共 72 个测试全部通过；修复异步测试阻塞写法，构建 0 警告。

## v1.0.0（2026-12-20）

首个公开版本。

### 配置管理
- SQLite（WAL）+ DPAPI 机密加密主库，服务器 / 环境变量 / 请求头 / 风险标签 / 工具策略 / 导出目标 / 校验记录 / 审计日志。
- 导入向导：扫描 Claude Desktop、Cursor、VS Code、Windsurf 本机配置，或粘贴 JSON（支持注释与尾逗号）；冲突逐条跳过 / 覆盖 / 改名。
- 风险引擎：本地命令、文件访问、网络访问、机密条目与机密请求头加权定级；启用、导出、调用工具前强制确认并写审计。

### 传输与运行时
- stdio：JobObject 进程树托管、命令行转义、`.cmd/.bat` 兼容。
- SSE（2024-11-05 旧版远程传输）：GET 事件流 + POST + `message` 事件。
- **Streamable HTTP（2025-03-26 / 2025-06-18）**：单端点 POST，JSON 或 SSE 响应，`Mcp-Session-Id` 会话与 `MCP-Protocol-Version` 协商，关闭时 DELETE 终止会话；导入自动识别 `type: "http"` 并按 URL 形态推断远程传输。
- 测试台：真实握手、列工具、调用工具、协议帧时间线、stderr 探针分离展示；批量校验 4 路并发。
- 托管桥 `mcpwb-bridge.exe`：导出配置只暴露桥接命令与 server id，真实命令与机密留在主库；工具黑白名单拦截（-32003）、审计、stderr 脱敏、JobObject 级联回收。

### 快照、导出与审计
- 全量快照、掩码差异、回滚（回滚后重新导出与回滚前逐字节一致）。
- 单向导出：确定性 JSON、原子替换、幂等跳过、未知键保留、旧文件备份、导出不写主库；兼容模式与托管模式；四类宿主 schema 差异适配；高风险确认。
- 主库审计与独立 JSONL 导出审计分流。

### 分发与更新
- 自包含单文件发布（win-x64），无需安装 .NET 运行时。
- 按用户安装 MSI（WiX 4）：`%LOCALAPPDATA%\Programs\McpWorkbench`，开始菜单快捷方式，支持静默安装 / 卸载 / 升级。
- 发布脚本内置代码签名钩子（PFX 或证书指纹 + RFC 3161 时间戳）。
- 应用内自动更新：更新清单 `updates.json`（https）、SHA-256 校验、更新包解压、`--apply-update` 替换并重启；设置页手动检查与安装。
- 开源仓库脚手架：GitHub Actions CI / Release、Issue 模板、CONTRIBUTING、SECURITY、静态官网与文档站点。

### 测试
- 59 个 xUnit 测试，覆盖数据、导入、风险、运行时（stdio / SSE / Streamable HTTP）、JobObject 强杀回收、批量校验限时、导出幂等原子、桥接端到端与更新校验。
