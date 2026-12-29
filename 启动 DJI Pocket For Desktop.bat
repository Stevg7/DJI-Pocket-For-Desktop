@echo off
set "EXE=%~dp0src\OsmoMimo.WinUI\bin\x64\Release\net8.0-windows10.0.26100.0\win-x64\OsmoMimo.exe"
if not exist "%EXE%" (
    echo [ERROR] WinUI 3 executable not found: %EXE%
    echo Please build first: dotnet build OsmoMimo.sln -c Release -p:Platform=x64
    pause
    exit /b 1
)
start "" /d "%~dp0src\OsmoMimo.WinUI\bin\x64\Release\net8.0-windows10.0.26100.0\win-x64" "%EXE%"
