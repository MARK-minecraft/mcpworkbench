# 参与贡献

感谢愿意改进 McpWorkbench。请先阅读以下约定。

## 开发环境

- Windows 10 1809+ / Windows 11 x64
- .NET SDK 8.0
- 无需安装额外数据库或服务；测试会启动本地回环 HTTP 服务与 mock MCP 进程。

```powershell
dotnet build McpWorkbench.sln
dotnet test tests\McpWorkbench.Tests\McpWorkbench.Tests.csproj
dotnet run --project src\McpWorkbench.App
```

## 代码约定

- 目标框架：核心库 `net8.0`，WPF 应用 `net8.0-windows`；启用可空引用类型。
- 领域逻辑放在 `McpWorkbench.Core`，数据访问放在 `McpWorkbench.Data`，进程与协议在 `McpWorkbench.Runtime`；界面层只做编排与展示。
- 机密值不得进入日志、审计、异常消息与 UI 未掩码区域；新增日志前先经过 `Redaction.Scrub`。
- 主库写入只走仓储；导出服务只能依赖只读仓储接口（`IReadOnlyServerRepository` / `IReadOnlyExportTargetRepository`），导出审计写独立 JSONL。
- 进程启动统一走 `ManagedProcess`（JobObject `KILL_ON_JOB_CLOSE`），不要直接 `Process.Start` 托管 MCP 服务（更新器重启自身除外）。
- 每个行为变更都要有对应测试；修复缺陷请先补失败测试。

## 提交与 PR

- 提交信息使用祈使句，写明模块与目的（例如 `runtime: handle session expiry for Streamable HTTP`）。
- PR 请描述：改动内容、验证方式（贴出 `dotnet test` 结果）、是否影响审计事件 / 数据库迁移 / 导出格式。
- 涉及新传输、新宿主或导出 schema 的改动，请同步更新 `README.md`、`CHANGELOG.md` 与 `site/docs.html`。
- 新增数据库迁移必须幂等、向前兼容，并补充迁移测试。

## 发布流程（维护者）

```powershell
# 更新 csproj 中的 Version 与 CHANGELOG，然后：
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 `
  -Version 1.0.1 `
  -UpdateBaseUrl https://github.com/MARK-minecraft/mcpworkbench/releases/latest/download `
  -AboutUrl https://github.com/MARK-minecraft/mcpworkbench `
  -CertPfx C:\secure\mcpworkbench.pfx
```

- 产物位于 `publish\`：`McpWorkbenchSetup.msi`、`McpWorkbench.exe`、`mcpwb-bridge.exe`、`McpWorkbench-<ver>-win-x64.zip`、`updates.json`、`SHA256SUMS.txt`。
- 证书口令可通过环境变量 `MCPWB_PFX_PASSWORD` 传入，避免出现在命令行历史中。
- 未提供证书时脚本会跳过签名并明确警告；正式发布必须签名。
