# 更新日志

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
