# 安全说明

## 报告漏洞

请通过 GitHub 仓库的「Security → Report a vulnerability」私密报告，不要直接开公开 Issue。请在报告中说明受影响版本、复现步骤与影响范围；我们会尽快确认并修复，在修复发布前不公开细节。

## 设计中的安全边界

| 资产 | 保护方式 |
| --- | --- |
| 环境变量与机密请求头 | Windows DPAPI（CurrentUser）加密后写入 SQLite；快照保留密文；UI / 日志 / 审计 / 差异视图只显示掩码（末 4 位） |
| 主库与日志 | 日志、审计、桥接 stderr、探针输出统一经过 `Redaction.Scrub`，已知机密明文不落盘 |
| 子进程 | 所有受管 stdio 进程放入启用 `KILL_ON_JOB_CLOSE` 的 JobObject，宿主或桥接被强杀时整棵进程树回收 |
| 导出 | 单向只读（只依赖只读仓储），原子替换，高风险服务导出前强制确认；导出不写主库 |
| 托管桥接 | 宿主配置不含真实命令与机密；`tools/call` 受 allow / deny 名单约束，拒绝返回 -32003 并写审计 |
| 自动更新 | 仅允许 https（回环地址测试除外）；更新包校验大小与 SHA-256 后才解压；替换前等待旧进程退出；临时目录与安装目录不能相同 |

## 已知限制（请按实际风险使用）

- **本工具不是沙箱**：stdio 服务以当前用户权限运行，能访问当前用户可访问的一切。风险评级只是提示与确认闸门，不限制服务能力。请只运行可信的 MCP 服务。
- **本机数据未加密整库**：仅机密字段加密；服务名称、命令、URL、备注与审计元数据以明文存于 `%LOCALAPPDATA%\McpWorkbench\workbench.db`。使用同一 Windows 账户的其他程序可读取该文件（机密字段受 DPAPI 保护）。
- **远程传输**：SSE / Streamable HTTP 会连接你配置的远端地址；测试台与批量校验会主动发起网络请求，请求头中的机密会随请求发送给该端点。
- **更新源信任**：更新清单与更新包依赖 TLS 与 SHA-256 完整性校验，未实现独立的清单签名校验（清单本身应通过 HTTPS 托管）。在完成代码签名之前，请仅从官方发布页获取安装包并核对 `SHA256SUMS.txt`。
- **未签名构建**：源码自行编译或未签名发布的产物首次运行会触发 SmartScreen「Windows 已保护你的电脑」提示。正式发布请使用受信任的 OV/EV 代码签名证书并对 `McpWorkbench.exe`、`mcpwb-bridge.exe`、`McpWorkbenchSetup.msi` 全部签名并加时间戳。
- **依赖组件**：.NET 8、WPF-UI、CommunityToolkit.Mvvm、Dapper、Microsoft.Data.Sqlite 的安全问题以各自上游公告为准。

## 发布前检查清单

1. `dotnet test` 全部通过。
2. 以 `-CertPfx` / `-CertThumbprint` 运行发布脚本完成签名。
3. 外部验证签名：`Get-AuthenticodeSignature .\publish\McpWorkbench.exe` 与 `msi` 均为 `Valid`。
4. 在干净虚拟机安装 MSI，首次启动无异常，卸载后无残留文件与快捷方式。
5. 使用上一版本验证自动更新（`updates.json` 指向新版本发布地址）。
