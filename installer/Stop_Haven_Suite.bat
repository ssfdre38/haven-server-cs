@echo off
title Stop Haven AI Suite
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\haven-stack.ps1" -Stop
pause
