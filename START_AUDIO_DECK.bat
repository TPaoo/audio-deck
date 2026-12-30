@echo off
setlocal

cd /d "%~dp0"
set "EXE=%~dp0bin\AudioDeck.exe"
set "CSPROJ=%~dp0server\AudioDeck.csproj"

:: Build once if binary is missing
if not exist "%EXE%" (
    dotnet build "%CSPROJ%" -c Release
    if errorlevel 1 (
        echo [AUDIO-DECK] Build failed. Ensure .NET 10 SDK is installed.
        pause
        exit /b 1
    )
)

:: Launch WinExe directly into System Tray (single-instance: if already running, pops open flyout)
start "" "%EXE%"
exit /b 0
