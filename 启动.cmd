@echo off
chcp 65001 >nul
cd /d "%~dp0"
if not exist "%~dp0程序\AiAndroid.exe" (
  echo 尚未构建程序，请先运行 开发工具\构建.ps1。
  pause
  exit /b 1
)
set "AI_ANDROID_ROOT=%~dp0"
start "" "%~dp0程序\AiAndroid.exe"
