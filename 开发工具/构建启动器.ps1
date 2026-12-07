param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path $PSScriptRoot -Parent
if (!$OutputDirectory) { $OutputDirectory = Join-Path $taskRoot '程序\工具' }
$taskVsWhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$taskVs = & $taskVsWhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$taskVs) { throw '需要 Visual Studio C++ x64 构建工具。' }
$taskCompiler = Get-ChildItem -LiteralPath (Join-Path $taskVs 'VC\Tools\MSVC') -Directory | Sort-Object Name -Descending | Select-Object -First 1
$taskSdkRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10'
$taskSdk = Get-ChildItem -LiteralPath (Join-Path $taskSdkRoot 'Lib') -Directory | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'um\x64\kernel32.lib') } | Sort-Object Name -Descending | Select-Object -First 1
if (!$taskCompiler -or !$taskSdk) { throw '缺少 C++ 编译器或 Windows SDK。' }
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$taskCompilerRoot = $taskCompiler.FullName
$taskInclude = Join-Path $taskSdkRoot "Include\$($taskSdk.Name)"
$taskObject = Join-Path $OutputDirectory 'AiAndroid.Launcher.obj'
& (Join-Path $taskCompilerRoot 'bin\Hostx64\x64\cl.exe') /nologo /std:c++17 /EHsc /O2 /MT /W4 /utf-8 `
    "/I$taskCompilerRoot\include" "/I$taskInclude\ucrt" "/I$taskInclude\shared" "/I$taskInclude\um" `
    (Join-Path $taskRoot '源码\AiAndroid.Launcher\main.cpp') "/Fo$taskObject" "/Fe$(Join-Path $OutputDirectory 'AiAndroid.Launcher.exe')" `
    /link "/LIBPATH:$taskCompilerRoot\lib\x64" "/LIBPATH:$($taskSdk.FullName)\ucrt\x64" "/LIBPATH:$($taskSdk.FullName)\um\x64"
if ($LASTEXITCODE -ne 0) { throw '原生启动器构建失败。' }
Remove-Item -LiteralPath $taskObject -Force
