@echo off
rem Starts SkreetOs. A build waiting in App\.update is applied first, but only while SkreetOs is closed.
tasklist /FI "IMAGENAME eq SkreetOs.exe" 2>nul | find /I "SkreetOs.exe" >nul
if errorlevel 1 if exist "%~dp0App\.update\ready" (
    robocopy "%~dp0App\.update" "%~dp0App" /E /XF ready /R:10 /W:1 /NP /NFL /NDL /NJH /NJS >nul
    if not errorlevel 8 rmdir /s /q "%~dp0App\.update"
)
start "" "%~dp0App\SkreetOs.exe"
