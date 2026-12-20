# McpWorkbench

English | [简体中文](README.zh-CN.md)

A local MCP (Model Context Protocol) configuration and runtime workbench: bring scattered MCP server configs from Claude Desktop, Cursor, VS Code and Windsurf into one place, with risk tagging and secret masking, process-tree hosting, a built-in test bench, snapshot rollback, batch validation, one-way export and audit. Also supports **Streamable HTTP** remote transport, an **MSI installer**, **code-signing hooks** and **in-app auto-update**. All data stays on your machine; the app works offline.

- Stack: .NET 8 + WPF (WPF-UI Fluent) + CommunityToolkit.Mvvm; SQLite (WAL) + Dapper + hand-written migrations; Windows Job Objects for process hosting; DPAPI (CurrentUser) for secrets.
- Default data directory: `%LOCALAPPDATA%\McpWorkbench\` (`workbench.db`, `logs\`, `backups\exports\`, `updates\`); override with the `MCPWB_DATA_DIR` environment variable or the `--data-dir <dir>` argument (`mcpwb-bridge.exe` accepts `--data-dir` too).
- The static website and docs are live on GitHub Pages at <https://mark-minecraft.github.io/mcpworkbench/>: **English is the default** at the root (`docs/index.html`, `docs/docs.html`), and Chinese lives under `docs/zh/`.
- Out of scope (not implemented): cloud sync, multi-user, remote deployment, full sandbox.

> The desktop UI and most documents are in Simplified Chinese. This README and the English website (`docs/`, the default pages) cover the same feature set in English.

## Download & install

Grab artifacts from [Releases](https://github.com/MARK-minecraft/mcpworkbench/releases/latest):

| Artifact | Purpose |
| --- | --- |
| `McpWorkbenchSetup.msi` | **Recommended.** Per-user install to `%LOCALAPPDATA%\Programs\McpWorkbench`, no admin rights; creates a Start menu shortcut; fixed UpgradeCode + MajorUpgrade for silent install and in-place upgrades |
| `McpWorkbench-<version>-win-x64.zip` | Portable build / update package: unzip to get `McpWorkbench.exe` and `mcpwb-bridge.exe` (keep them in the same folder) |
| `McpWorkbench.exe`, `mcpwb-bridge.exe` | Self-contained single files (no .NET runtime required) |
| `updates.json` | Auto-update manifest (version, notes, download URL, SHA-256, size) |
| `SHA256SUMS.txt` | SHA-256 checksums for all artifacts |

```powershell
# silent install / uninstall
msiexec /i McpWorkbenchSetup.msi /qn
msiexec /x McpWorkbenchSetup.msi /qn

# verify a download
Get-FileHash .\McpWorkbenchSetup.msi -Algorithm SHA256   # compare with SHA256SUMS.txt
Get-AuthenticodeSignature .\McpWorkbench.exe | Format-List Status, SignerCertificate
```

> **SmartScreen**: unsigned builds trigger “Windows protected your PC” on first run. The publish script ships signing hooks (`signtool`, SHA-256 + RFC 3161 timestamp); use your own OV / EV code-signing certificate for public distribution — and note that a new certificate still needs time to build reputation. Download only from this repository’s Releases and verify the hashes.

## Quick start (from source)

```powershell
# restore and build
dotnet build McpWorkbench.sln

# run the desktop app (dev)
dotnet run --project src\McpWorkbench.App

# regression tests (59 cases)
dotnet test tests\McpWorkbench.Tests\McpWorkbench.Tests.csproj

# publish: two self-contained exes + MSI + zip + updates.json + SHA256SUMS.txt → publish\
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1 `
  -UpdateBaseUrl https://github.com/MARK-minecraft/mcpworkbench/releases/latest/download

# with code signing (PFX password can also come from MCPWB_PFX_PASSWORD)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1 `
  -UpdateBaseUrl https://github.com/MARK-minecraft/mcpworkbench/releases/latest/download `
  -CertPfx C:\certs\mcpworkbench.pfx -CertPassword $env:PFX_PASS
```

Script parameters: `-Configuration` (default `Release`), `-Runtime` (default `win-x64`), `-Version` (default: csproj `<Version>`), `-Output` (default `publish`), `-AboutUrl`, `-UpdateBaseUrl`, `-CertPfx` / `-CertPassword` / `-CertThumbprint` / `-TimestampUrl`, `-SkipInstaller`. Building the MSI requires WiX 4 (the script runs `dotnet tool install --tool-path .tools wix --version 4.0.6` when `.tools\wix.exe` is missing).

## UI

Left navigation has 7 pages (plus 5 dialogs: confirm, risk confirmation, server editor, import wizard, export target editor):

| Page | Capabilities |
| --- | --- |
| Overview | Server / risk / snapshot / export stats (incl. stdio / SSE / HTTP breakdown), high-risk servers, recent audit, recent batch validation |
| Servers | Search and filters (risk / enabled / status light), create / edit / delete, batch select delete and enable/disable, batch validation, import wizard |
| Test bench | Real connections to the selected server over stdio, SSE or Streamable HTTP: handshake, list tools, call a tool with JSON arguments; protocol frames and stderr probe in separate panes; auto-disconnects on navigate away |
| Snapshots | Create full snapshots, compare two snapshots (secrets masked), roll back to the selected snapshot |
| Export | Manage export targets (host type, output path, enabled, compatibility / managed mode), preview diff and warnings, run export, view export audit |
| Audit log | Split views for vault audit and export JSONL audit, filter by level, refresh |
| Settings | Test bench / batch validation timeouts, secret mask style (live preview), data directory and file paths, **Software update** (feed URL, current version, check / download / install) |

## Key behaviors

### Vault & secrets

- Tables: `servers`, `server_env`, `server_risks`, `snapshots`, `export_targets`, `validation_runs`, `validation_items`, `tool_cache`, `audit_logs`, `app_settings`, `schema_migrations`.
- Env var values and secret header values are stored DPAPI (CurrentUser) encrypted in `value_encrypted`; snapshots keep secrets encrypted inside normalized JSON, and re-export after rollback is byte-for-byte identical.
- UI, previews, snapshot diffs, logs, audit and stderr probe excerpts never expose plaintext secrets, only the last 4 characters (`dots_tail`: `••••` + last 4; `tail_only`: last 4 only). `Redaction.Scrub` redacts logs, audit and network error bodies.

### Risk model

`RiskEngine.Assess` tags and weights: local command `LocalCommand`(1), file access `FileAccess`(2), network access `NetworkAccess`(1), secret env vars `SecretEnv`(1); secret request headers add +1. Remote transports (SSE and Streamable HTTP) always count as `NetworkAccess`. Total ≤1 low, =2 medium, ≥3 high. High-risk servers require explicit confirmation and write audit entries before enabling, calling tools or exporting.

### Transports

| Transport | Behavior |
| --- | --- |
| `stdio` | Anonymous pipes → `CreateProcessW` (suspended + no window) → Job Object (`KILL_ON_JOB_CLOSE`) → resume thread; `.cmd/.bat` via `cmd.exe /d /s /c`; Windows/MSVC argument escaping; JSON-RPC 2.0 line frames |
| `sse` (legacy remote) | GET event stream for `endpoint`, POST messages, consume `message` events; compatible with the 2024-11-05 scheme |
| `streamable-http` | POST JSON-RPC to a single endpoint with `Accept: application/json, text/event-stream`; responses may be JSON or an SSE stream; stores and replays `Mcp-Session-Id`, sends `MCP-Protocol-Version` once negotiated; `202` means accepted; non-2xx bodies are read (truncated) and scrubbed, `404` reports an expired session; best-effort `DELETE` on close; no automatic redirects; does not open the GET push stream proactively |

`McpClient` runs the same flow across all three transports: `initialize → notifications/initialized → tools/list` (cursor pagination) → `tools/call`; timeouts send `notifications/cancelled` and the session stays usable. The test bench writes protocol frames and stderr to separate logs under `logs\testbench\` and shows them in separate panes; calling tools on high-risk servers prompts for confirmation.

### Import

- Scan known local host config files (read-only) or paste JSON text (supports `//`, `/* */` comments and trailing commas).
- Recognizes `mcpServers` (Claude Desktop / Cursor / Windsurf) and `servers` (VS Code, with `type`); detects secret fields / headers automatically.
- **Transport inference**: `type` is `stdio` or `command` present → stdio; `type` is `sse`, or only `url` with a path (minus trailing slash) ending in `/sse` → SSE; `type` is `http` / `https` / `streamable-http` / `streamable_http` / `streamablehttp`, or only `url` not shaped like `/sse` → Streamable HTTP. Missing URL on remote entries is an error; non-http/https URLs produce a warning.
- Conflicts are resolved per item: skip / overwrite (keep the original Id and creation time) / rename (keep a distinguishing suffix, new Id); committed in a single transaction.

### Batch validation

Fixed concurrency of 4; each server goes through the initialize handshake and is recorded as `ok / spawn_failed / handshake_failed / timeout` (connection failures on remote transports count as `handshake_failed`); 20 real mock servers finish within 60 seconds (covered by tests). Results go to `validation_runs / validation_items` and drive the status lights in the server list.

### Snapshots & rollback

A snapshot is the full normalized state (servers, encrypted env vars, risk tags, enabled flags, policy lists). A rollback takes another snapshot first. After rollback every table matches the snapshot and re-export is byte-for-byte identical to before the rollback.

### One-way export

- Read-only repository → normalized servers (enabled only) → host adapter → deterministic JSON (sorted keys, fixed indentation, trailing newline) → temp file + `Flush(true)` → `File.Replace`/`File.Move` atomic replace; the old file is backed up to `backups\exports\<host>\`.
- Identical content is skipped (idempotent); unknown keys not managed by this tool are preserved; export never writes the vault (vault hash unchanged) and audit is appended only to `logs\audit-export.jsonl`.
- Host differences: Claude Desktop / Windsurf `mcpServers` entries omit `type`, Cursor writes `type`, VS Code uses the `servers` root key and writes `type`; the remote URL key is `url` by default and `serverUrl` for Windsurf. Hosts that write `type`: SSE → `type: "sse"`, Streamable HTTP → `type: "http"`.
- Compatibility mode writes real command, arguments, env vars and cwd; managed mode writes only `command=<app folder>\mcpwb-bridge.exe` and `args=["--server","<id>"]` for stdio servers, and the bridge loads real command and secrets from the vault at runtime. SSE / Streamable HTTP servers have no local child process, so managed mode exports the direct URL with a warning.
- High-risk servers must be confirmed before export, otherwise export is refused and audited; disabled targets or malformed existing JSON are refused too.

### Managed-mode proxy bridge `mcpwb-bridge.exe`

```
mcpwb-bridge --server <serverId> [--data-dir <dir>]
```

- Loads and decrypts the server config from the vault, starts the real stdio server inside a Job Object, and relays protocol frames both ways (stdout carries protocol frames only).
- `tools/call` is checked against the server’s tool allow/deny lists; rejections return JSON-RPC error `-32003` (reason `deny_list` or `not_in_allow_list`).
- Audit events written to the vault: `bridge.start / bridge.handshake / bridge.tool_call / bridge.tool_result / bridge.tool_denied / bridge.exit / bridge.error`.
- Redacted stderr is appended to `logs\bridge\<serverId>.stderr.log`; if the bridge is force-killed, closing the Job terminates the real server’s process tree.

### Auto-update

- Manifest `updates.json` (camelCase): `version`, `notes`, `publishedAt`, `url`, `sha256`, `size`. Generated by the publish script.
- In Settings → Software update, enter the full feed URL (saved as `app_settings.update_feed_url`; https only, http allowed for loopback in tests). “Check for updates” compares versions; “Download and install update”:
  1. downloads to `%LOCALAPPDATA%\McpWorkbench\updates\`, computes SHA-256 while streaming, verifies size and hash (1 GB package limit, 256 KB manifest limit, 15-second timeout);
  2. extracts into a staging folder `stage-xxx\payload`, requires `McpWorkbench.exe` and `mcpwb-bridge.exe`, then deletes the zip;
  3. starts the staged `McpWorkbench.exe --apply-update <payloadDir> <installDir> <pid>` and exits;
  4. the new process waits for the old one to exit (up to 30 seconds), copies each file to `.new` and atomically renames with retries (25 × 300 ms), then restarts the workbench; logs go to `logs\update.log`.
- The first line of app startup parses `--apply-update`; if present, it runs the updater under `ShutdownMode.OnExplicitShutdown` and exits without loading the main UI.

### Code signing

- `publish.ps1` locates `signtool.exe` (PATH or `Windows Kits\10\bin\*\x64\`), supports PFX (`-CertPfx` + `-CertPassword` / `MCPWB_PFX_PASSWORD`) or a certificate-store thumbprint (`-CertThumbprint`), SHA-256 digest, RFC 3161 timestamp.
- Order: sign `McpWorkbench.exe` and `mcpwb-bridge.exe` → build MSI → sign MSI. Without a certificate it skips with a warning.

## Website, docs & open-source repo

```
docs/                         static site (no build step; GitHub Pages source)
├─ index.html                 English landing page (default): features, transports, security, download, updates
├─ docs.html                  English docs: install, import, transports, security, export, update, build
├─ zh/                        Chinese versions of the landing page and docs (index.html / docs.html)
├─ styles.css                 shared stylesheet
└─ .nojekyll                  skip Jekyll processing
.github/
├─ workflows/ci.yml           push / PR: build + test + upload trx
├─ workflows/release.yml      tag v* or manual: test → publish.ps1 (with signing secrets) → GitHub Release
└─ ISSUE_TEMPLATE/            bug_report.yml / feature_request.yml / config.yml
installer/Product.wxs         WiX 4 per-user MSI definition
LICENSE (MIT) · CHANGELOG.md · CONTRIBUTING.md · SECURITY.md
```

- **Enable the site**: repository Settings → Pages → Source: branch `main`, folder `/site`.
- **Cut a release**: `git tag v1.0.1 && git push --tags`. The workflow restores the signing certificate from secrets `SIGNING_PFX_BASE64` and `SIGNING_PFX_PASSWORD`; without them it skips signing and warns.
- **Repository URLs**: the project lives at `https://github.com/MARK-minecraft/mcpworkbench` and the docs site at `https://mark-minecraft.github.io/mcpworkbench/`; links across `docs/` (both languages), this README and the issue templates all point there. `release.yml` reads the current repository dynamically, and the default `-UpdateBaseUrl` / `-AboutUrl` in `publish.ps1` point at this repository’s Releases. If you rename or transfer the repository later, replace those two URLs globally.

## Repository layout

```
McpWorkbench.sln
├─ src/
│  ├─ McpWorkbench.Core      domain models, risk & masking, import planning, snapshots, export, update manifest & applier
│  ├─ McpWorkbench.Data      SQLite connection & migrations, Dapper repositories, DPAPI protector, JSONL export audit
│  ├─ McpWorkbench.Runtime   Job Objects / process hosting, stdio / SSE / Streamable HTTP clients, probe, batch validation
│  ├─ McpWorkbench.Bridge    managed-mode proxy bridge (mcpwb-bridge.exe)
│  └─ McpWorkbench.App       WPF + Fluent UI (7 pages + 5 dialogs, --apply-update entry)
├─ tests/
│  ├─ McpWorkbench.Tests     59 xUnit tests (data, import, risk, runtime, export, bridge E2E, Streamable HTTP, updater)
│  ├─ MockMcpServer          configurable real stdio / SSE mock MCP server
│  └─ TestHost               helper that verifies process-tree reclamation on forced kill
├─ installer/Product.wxs     WiX 4 per-user MSI
├─ scripts/publish.ps1       publish script (build, sign, MSI, zip, updates.json, SHA256SUMS.txt)
├─ docs/                     static website & docs (English at root + zh/ Chinese; GitHub Pages source)
└─ .github/                  CI / release workflows and issue templates
```

## Data directory layout

```
%LOCALAPPDATA%\McpWorkbench\        (or the folder given by MCPWB_DATA_DIR / --data-dir)
├─ workbench.db                     SQLite vault (WAL, busy_timeout, foreign-key cascades)
├─ logs\
│  ├─ workbench.log                 app and domain logs (redacted)
│  ├─ audit-export.jsonl            export audit (separate JSONL, never writes the vault)
│  ├─ update.log                    update applier log
│  ├─ testbench\                    test bench protocol frames and stderr probe logs
│  └─ bridge\                       bridge logs and per-server redacted stderr
├─ backups\exports\<host>\          backups of previous exported files
└─ updates\                         staged update packages and extracted payloads
```

## Acceptance criteria mapping

| Criterion | Implementation and verification |
| --- | --- |
| Works fully offline | No background network access; SQLite + local files; self-contained single-file publish; contacts the update feed only when you click “Check for updates” |
| Child process tree gone within 3 s after host kill | Job Object `KILL_ON_JOB_CLOSE` + `ManagedProcess_dispose_terminates_process_tree`, `Killing_host_process_terminates_managed_tree_via_job_close` |
| Test bench really handshakes / lists / calls tools; protocol stream and stderr separated | `Stdio_client_handshakes_lists_tools_and_calls_tools`, `Sse_client_uses_endpoint_post_and_message_events`, `Streamable_http_client_posts_json_tracks_session_and_terminates`, `Streamable_http_client_reads_sse_responses_and_progress_notifications`, `Probe_redacts_secret_values_from_stderr_excerpt` |
| Streamable HTTP error classification and scrubbing | `Streamable_http_errors_are_classified_and_scrubbed`, `Streamable_http_probe_succeeds_and_missing_session_is_classified`, `Risk_streamable_http_is_network_and_secret_header_raises_to_high` |
| Export is atomic, idempotent and leaves the vault hash unchanged | `Export_is_atomic_idempotent_preserves_unknown_keys_and_does_not_touch_db`, `Adapters_emit_host_specific_schema_and_wrappers` |
| No plaintext secrets in vault or logs | DPAPI encryption at rest + masking / scrubbing end to end: `Server_roundtrip_encrypts_secrets_at_rest`, `Snapshot_diff_masks_secret_values`, `Redaction_scrubs_all_secret_occurrences` |
| Re-export after snapshot rollback is byte-for-byte identical | `Snapshot_rollback_then_export_matches_pre_rollback_bytes` |
| Batch validation of 20 servers finishes under 60 s | `Batch_validation_of_twenty_real_mock_servers_finishes_under_sixty_seconds` |
| Auto-update verification and replacement | `Update_check_compares_versions_and_reports_errors`, `Update_download_verifies_hash_and_stages_payload`, `Update_installer_replaces_files_without_restart`; `McpWorkbench.exe --apply-update` entry and `logs\update.log` verified locally |
| Installer | WiX 4 `installer/Product.wxs` produces `McpWorkbenchSetup.msi`; verified `/i /qn` install (both exes + Start menu shortcut) and `/x /qn` uninstall cleanup on this machine |
| Code signing | `publish.ps1 -CertPfx` signed both exes with a self-signed test certificate; `signtool verify /pa` passed (a real certificate must be supplied by the publisher) |
