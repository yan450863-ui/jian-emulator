[CmdletBinding()]
param([Parameter(Mandatory)][string]$SdkRoot)

$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path $PSScriptRoot -Parent
$taskSdk = (Resolve-Path -LiteralPath $SdkRoot).Path
$taskRuntime = Join-Path $taskRoot '运行时'
$taskImage = 'system-images\android-35\google_apis\x86_64'

foreach ($taskRequired in @('emulator\emulator.exe', 'emulator\source.properties',
    'platform-tools\adb.exe', "$taskImage\system.img", "$taskImage\source.properties")) {
    if (!(Test-Path -LiteralPath (Join-Path $taskSdk $taskRequired) -PathType Leaf)) {
        throw "SDK 缺少 $taskRequired。请先使用 Android Studio 或 sdkmanager 安装所需组件，详见 README.md。"
    }
}
if (Test-Path -LiteralPath $taskRuntime) {
    throw '运行时目录已存在。为保护版本和快照，配置脚本不会覆盖；已有安装无需再次配置。'
}

New-Item -ItemType Directory -Path $taskRuntime | Out-Null
foreach ($taskComponent in @('emulator', 'platform-tools', $taskImage, 'licenses')) {
    $taskSource = Join-Path $taskSdk $taskComponent
    if (!(Test-Path -LiteralPath $taskSource)) { continue }
    $taskDestination = Join-Path $taskRuntime $taskComponent
    New-Item -ItemType Directory -Path (Split-Path $taskDestination -Parent) -Force | Out-Null
    Copy-Item -LiteralPath $taskSource -Destination $taskDestination -Recurse
}

$taskVersions = [ordered]@{ recordedDate = (Get-Date -Format 'yyyy-MM-dd'); androidApi = 35; abi = 'x86_64'; components = @() }
foreach ($taskProperties in @('emulator\source.properties', 'platform-tools\source.properties', "$taskImage\source.properties")) {
    $taskFile = Join-Path $taskRuntime $taskProperties
    if (Test-Path -LiteralPath $taskFile) {
        $taskVersions.components += @{ path = $taskProperties; properties = @(Get-Content -LiteralPath $taskFile); sha256 = (Get-FileHash -LiteralPath $taskFile -Algorithm SHA256).Hash }
    }
}
$taskVersions | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $taskRuntime '版本锁定.json') -Encoding utf8NoBOM
Write-Host '运行时已复制并独立固定。下一步运行：pwsh -File .\开发工具\构建.ps1'
