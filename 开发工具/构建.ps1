param([switch]$SkipRuntime)
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path $PSScriptRoot -Parent
if (!$SkipRuntime) {
if (!(Test-Path -LiteralPath (Join-Path $taskRoot '运行时\emulator\emulator.exe'))) { throw '缺少 Android 运行时。请先按 README.md 运行 开发工具/配置运行时.ps1。' }
$taskNative = Join-Path $env:LOCALAPPDATA 'AiAndroid\workspace'
if (!(Test-Path -LiteralPath $taskNative)) {
    New-Item -ItemType Directory -Path (Split-Path $taskNative) -Force | Out-Null
    New-Item -ItemType Junction -Path $taskNative -Target $taskRoot | Out-Null
}
if ((Get-Item -LiteralPath $taskNative).Target -ne $taskRoot) { throw '本机 Android 路径映射已指向其他项目，拒绝覆盖。' }
$taskNative | Set-Content -LiteralPath (Join-Path $taskRoot '运行时\native-path.txt') -Encoding utf8NoBOM
$taskTransfer = Join-Path $env:LOCALAPPDATA 'AiAndroid\transfer'
$taskTransferTarget = Join-Path $taskRoot '数据\transfer'
New-Item -ItemType Directory -Path $taskTransferTarget -Force | Out-Null
if (!(Test-Path -LiteralPath $taskTransfer)) { New-Item -ItemType Junction -Path $taskTransfer -Target $taskTransferTarget | Out-Null }
if ((Get-Item -LiteralPath $taskTransfer).Target -ne $taskTransferTarget) { throw '文件传输映射已指向其他项目，拒绝覆盖。' }
}
$taskToolVersion = '0.1.10'
foreach ($taskProject in @('AiAndroid.Desktop','AiAndroid.Tools')) {
    $taskOutput = if ($taskProject -eq 'AiAndroid.Desktop') {
        Join-Path $taskRoot '程序'
    } else {
        Join-Path $taskRoot "程序\工具\$taskToolVersion"
    }
    New-Item -ItemType Directory -Path $taskOutput -Force | Out-Null
    & dotnet publish (Join-Path $taskRoot "源码\$taskProject\$taskProject.csproj") -c Release -r win-x64 --self-contained true -o $taskOutput -p:PublishReadyToRun=true
    if ($LASTEXITCODE -ne 0) { throw "构建失败：$taskProject" }
}
& (Join-Path $PSScriptRoot '构建启动器.ps1') -OutputDirectory (Join-Path $taskRoot "程序\工具\$taskToolVersion")
