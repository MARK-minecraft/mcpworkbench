param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$Output = 'publish',
    [string]$Version = '',
    [string]$AboutUrl = 'https://github.com/MARK-minecraft/mcpworkbench',
    [string]$UpdateBaseUrl = '',
    [string]$CertPfx = '',
    [string]$CertPassword = '',
    [string]$CertThumbprint = '',
    [string]$TimestampUrl = 'http://timestamp.digicert.com',
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if ([System.IO.Path]::IsPathRooted($Output)) { $out = [System.IO.Path]::GetFullPath($Output) }
else { $out = [System.IO.Path]::GetFullPath((Join-Path $root $Output)) }

if (-not $Version) {
    $projText = Get-Content (Join-Path $root 'src\McpWorkbench.App\McpWorkbench.App.csproj') -Raw -Encoding UTF8
    $m = [regex]::Match($projText, '<Version>([^<]+)</Version>')
    if ($m.Success) { $Version = $m.Groups[1].Value.Trim() } else { $Version = '1.0.0' }
}
if (-not $CertPassword) { $CertPassword = $env:MCPWB_PFX_PASSWORD }

function Find-SignTool {
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $kits = 'C:\Program Files (x86)\Windows Kits\10\bin'
    if (Test-Path $kits) {
        $candidate = Get-ChildItem $kits -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\' } |
            Sort-Object FullName -Descending | Select-Object -First 1
        if ($candidate) { return $candidate.FullName }
    }
    return $null
}

$signingEnabled = ($CertPfx -and (Test-Path $CertPfx)) -or $CertThumbprint
$signTool = $null
if ($signingEnabled) {
    $signTool = Find-SignTool
    if (-not $signTool) { throw '已提供签名证书，但未找到 signtool.exe（请安装 Windows SDK）。' }
}

function Invoke-Sign([string]$Path) {
    if (-not $signingEnabled) { return }
    if ($CertThumbprint) {
        & $signTool sign /fd sha256 /sha1 $CertThumbprint /tr $TimestampUrl /td sha256 $Path
    } else {
        & $signTool sign /fd sha256 /f $CertPfx /p $CertPassword /tr $TimestampUrl /td sha256 $Path
    }
    if ($LASTEXITCODE -ne 0) { throw "签名失败：$Path（退出码 $LASTEXITCODE）" }
    Write-Host "  已签名 $([System.IO.Path]::GetFileName($Path))"
}

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Path $out | Out-Null
$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ("mcpwb-publish-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))

Write-Host "== 发布 McpWorkbench v$Version（自包含单文件，$Runtime）=="
dotnet publish (Join-Path $root 'src\McpWorkbench.App\McpWorkbench.App.csproj') `
    -c $Configuration -r $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none `
    -p:Version=$Version -o $out
if ($LASTEXITCODE -ne 0) { throw "应用发布失败（退出码 $LASTEXITCODE）" }

Write-Host "== 发布 mcpwb-bridge（自包含单文件，$Runtime）=="
$bridgeTmp = Join-Path $tmp 'bridge'
dotnet publish (Join-Path $root 'src\McpWorkbench.Bridge\mcpwb-bridge.csproj') `
    -c $Configuration -r $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none `
    -p:Version=$Version -o $bridgeTmp
if ($LASTEXITCODE -ne 0) { throw "桥接发布失败（退出码 $LASTEXITCODE）" }

# 发布目录里可能残留非 RID 构建的桥接副产物，先清理再放入单文件桥接程序
Get-ChildItem $out -Filter 'mcpwb-bridge.*' -ErrorAction SilentlyContinue | Remove-Item -Force
Copy-Item (Join-Path $bridgeTmp 'mcpwb-bridge.exe') (Join-Path $out 'mcpwb-bridge.exe') -Force

$app = Join-Path $out 'McpWorkbench.exe'
$bridge = Join-Path $out 'mcpwb-bridge.exe'
if (-not (Test-Path $app) -or -not (Test-Path $bridge)) { throw '发布产物不完整：缺少 McpWorkbench.exe 或 mcpwb-bridge.exe' }

# 代码签名（先签可执行文件，再打 MSI 并签 MSI）
Write-Host '== 代码签名 =='
if ($signingEnabled) {
    Invoke-Sign $app
    Invoke-Sign $bridge
} else {
    Write-Host '  未提供签名证书（-CertPfx 或 -CertThumbprint），跳过签名；未签名的可执行文件首次运行会触发 SmartScreen 提示。'
}

if (-not $SkipInstaller) {
    Write-Host '== 构建安装包（WiX 4，按用户安装 MSI）=='
    $wix = Join-Path $root '.tools\wix.exe'
    if (-not (Test-Path $wix)) {
        Write-Host '  未找到 .tools\wix.exe，尝试安装 WiX 4.0.6 本地工具…'
        dotnet tool install --tool-path (Join-Path $root '.tools') wix --version 4.0.6 | Out-Null
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path $wix)) { throw '安装 WiX 4 失败' }
    }
    $msi = Join-Path $out 'McpWorkbenchSetup.msi'
    & $wix build (Join-Path $root 'installer\Product.wxs') -arch x64 `
        -d "Version=$Version" -d "PublishDir=$out" -d "AboutUrl=$AboutUrl" -o $msi
    if ($LASTEXITCODE -ne 0) { throw "MSI 构建失败（退出码 $LASTEXITCODE）" }
    Get-ChildItem $out -Filter '*.wixpdb' -ErrorAction SilentlyContinue | Remove-Item -Force
    Invoke-Sign $msi
}

# 更新包（zip：McpWorkbench.exe + mcpwb-bridge.exe）与更新清单 updates.json
Write-Host '== 生成更新包与清单 =='
$zipName = "McpWorkbench-$Version-win-x64.zip"
$zipPath = Join-Path $out $zipName
$stage = Join-Path $tmp 'package'
New-Item -ItemType Directory -Path $stage | Out-Null
Copy-Item $app, $bridge -Destination $stage -Force
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue

$zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$zipSize = (Get-Item -LiteralPath $zipPath).Length
$baseUrl = $UpdateBaseUrl.TrimEnd('/')
if (-not $baseUrl) { $baseUrl = 'https://github.com/MARK-minecraft/mcpworkbench/releases/latest/download' }
$manifest = [ordered]@{
    version     = $Version
    notes       = "McpWorkbench v$Version"
    publishedAt = (Get-Date).ToString('yyyy-MM-ddTHH:mm:sszzz')
    url         = "$baseUrl/$zipName"
    sha256      = $zipHash
    size        = $zipSize
}
$manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $out 'updates.json') -Encoding UTF8

# 校验和清单
$sums = New-Object System.Collections.Generic.List[string]
Get-ChildItem $out -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' } | Sort-Object Name | ForEach-Object {
    $h = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $sums.Add("$h  $($_.Name)")
}
$sums | Set-Content -LiteralPath (Join-Path $out 'SHA256SUMS.txt') -Encoding ASCII
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "== 发布完成（v$Version）=="
Get-ChildItem $out | Select-Object Name, @{ n = 'SizeMB'; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize
Write-Host '更新清单 updates.json：'
Get-Content (Join-Path $out 'updates.json') -Raw
if (-not $UpdateBaseUrl) {
    Write-Host '提示：未传入 -UpdateBaseUrl，updates.json 中的下载地址为占位符，发布到真实下载地址时请重新生成。'
}
if (-not $signingEnabled) {
    Write-Host '提示：当前产物未签名。正式分发请使用 OV/EV 代码签名证书重新运行本脚本（-CertPfx / -CertThumbprint），并妥善保管证书。'
}
