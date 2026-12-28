@echo off
cd /d "%~dp0"
start "" "%~dp0CodexQuotaLocal.exe" --follow-all --radar --balance
