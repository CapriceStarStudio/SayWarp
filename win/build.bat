@echo off
chcp 65001 >nul
setlocal

set "SCRIPT_DIR=%~dp0"
set "NET_DIR=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%NET_DIR%\csc.exe" set "NET_DIR=%WINDIR%\Microsoft.NET\Framework\v4.0.30319"

if not exist "%NET_DIR%\csc.exe" (
    echo [错误] 未找到系统内置 .NET Framework 4.x 编译器 csc.exe。
    if not defined CI pause
    exit /b 1
)

echo 正在使用系统自带 .NET Framework 编译器构建单文件 SayWarp.exe ...
"%NET_DIR%\csc.exe" ^
    /nologo ^
    /target:winexe ^
    /optimize+ ^
    /utf8output ^
    /win32icon:"%SCRIPT_DIR%Resources\AppIcon.ico" ^
    /win32manifest:"%SCRIPT_DIR%app.manifest" ^
    /r:System.Windows.Forms.dll ^
    /r:System.Drawing.dll ^
    /r:System.Security.dll ^
    /r:System.Web.Extensions.dll ^
    /r:"%NET_DIR%\WPF\UIAutomationClient.dll" ^
    /r:"%NET_DIR%\WPF\UIAutomationTypes.dll" ^
    /r:"%NET_DIR%\WPF\WindowsBase.dll" ^
    /out:"%SCRIPT_DIR%SayWarp.exe" ^
    "%SCRIPT_DIR%Program.cs"

if errorlevel 1 (
    echo [失败] SayWarp.exe 编译出错。
    if not defined CI pause
    exit /b 1
)

echo [成功] 已生成单文件程序: %SCRIPT_DIR%SayWarp.exe
echo        直接双击 SayWarp.exe 即可无黑窗运行；如需调试控制台日志，可运行: SayWarp.exe --console
if not defined CI pause
endlocal
