@echo off
setlocal enabledelayedexpansion
set "PORT=8792"
set "PORT_FILE=%LOCALAPPDATA%\AudioDeck\runtime-port.txt"
if exist "%PORT_FILE%" (
    set /p SAVED_PORT=<"%PORT_FILE%"
    if defined SAVED_PORT set "PORT=!SAVED_PORT!"
)
powershell -NoProfile -Command "try { Invoke-RestMethod -Method Post -Uri 'http://127.0.0.1:%PORT%/api/shutdown' -TimeoutSec 2 | Out-Null; Write-Host '[AUDIO-DECK] Exited cleanly.' } catch { Write-Host '[AUDIO-DECK] Not running.' }"
exit /b 0
