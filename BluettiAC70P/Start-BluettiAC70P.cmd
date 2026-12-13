@echo off
cd /d "%~dp0publish"
start "" /b "BluettiAC70P.exe" --port 18950
timeout /t 2 /nobreak >nul
start "" "http://127.0.0.1:18950/"
