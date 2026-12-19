@echo off
rem Builds SkreetOs into App\. If SkreetOs is running, click "Restart to apply changes" in it afterwards.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" %*
if errorlevel 1 pause
