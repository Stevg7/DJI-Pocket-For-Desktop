@echo off
chcp 65001 >nul
set "EXE=%~dp0src\OsmoMimo.WinUI\bin\x64\Release\net8.0-windows10.0.26100.0\win-x64\OsmoMimo.exe"
if not exist "%EXE%" (
    echo [错误] 未找到已编译的 WinUI 3 程序：%EXE%
    echo 请先使用 .NET 8 SDK 编译：dotnet build OsmoMimo.sln -c Release -p:Platform=x64
    pause
    exit /b 1
)
start "" /d "%~dp0src\OsmoMimo.WinUI\bin\x64\Release\net8.0-windows10.0.26100.0\win-x64" "%EXE%"
