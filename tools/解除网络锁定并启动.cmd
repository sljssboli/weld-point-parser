@echo off
chcp 65001 >nul
setlocal
set "APP="
for %%F in ("%~dp0YaskawaWeldCountChecker-v*-win-x64.exe") do set "APP=%%~fF"
if not defined APP if exist "%~dp0YaskawaWeldCountChecker.exe" set "APP=%~dp0YaskawaWeldCountChecker.exe"
if not defined APP (
  echo 未找到 YaskawaWeldCountChecker 程序文件。
  pause
  exit /b 1
)
echo 正在解除网络下载标记（只影响本目录的 YaskawaWeldCountChecker）...
powershell -NoProfile -ExecutionPolicy Bypass -Command "Unblock-File -LiteralPath $env:APP -ErrorAction SilentlyContinue"
echo 正在启动：%APP%
start "" "%APP%"
endlocal
