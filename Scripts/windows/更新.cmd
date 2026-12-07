@echo off
rem Update this folder to the latest release (GitHub windows-latest). Keeps exams\ and logs\.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0update.ps1" %* & exit /b
