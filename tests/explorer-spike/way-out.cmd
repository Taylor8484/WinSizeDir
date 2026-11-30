@echo off
rem SPDX-License-Identifier: GPL-3.0-or-later
rem
rem Explorer spike: emergency way out. Needs only cmd.exe and reg.exe, so it works
rem when Explorer is dead or hung and PowerShell is unavailable.
rem
rem From Task Manager (Ctrl+Shift+Esc): Run new task, tick "Create this task with
rem administrative privileges", and type:
rem     "C:\Program Files\FolderSizeSpike\way-out.cmd"
rem (vm.ps1 register copies this file there.)
rem
rem Not elevated, it can only make the adapter inert for the current user (delete
rem the opt-in file) and restart Explorer. Elevated, it also removes every spike
rem registration. It never touches registry keys the spike did not create.

setlocal
set ELEVATED=0
net session >nul 2>&1
if not errorlevel 1 set ELEVATED=1
set PH={93F6DBC0-B098-42C3-9978-0CEA4C9A3542}
set OV={928501EA-2248-4F08-B683-694A930A33FF}
set CM={79AA509B-548A-4A34-8726-8ADB18D31DF4}
set APPROVED=HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved

echo [1] Making the adapter inert for %USERNAME%: deleting the opt-in file.
del /q "%LOCALAPPDATA%\FolderSizeSpike\opt-in.txt" 2>nul

if "%ELEVATED%"=="0" (
    echo [2] Not elevated: registrations left in place. Re-run elevated to remove them.
    goto restart
)

echo [2] Removing spike registrations.
reg delete "HKLM\SOFTWARE\Classes\CLSID\%PH%" /f >nul 2>&1
reg delete "HKLM\SOFTWARE\Classes\CLSID\%OV%" /f >nul 2>&1
reg delete "HKLM\SOFTWARE\Classes\CLSID\%CM%" /f >nul 2>&1
reg delete "%APPROVED%" /v %PH% /f >nul 2>&1
reg delete "%APPROVED%" /v %OV% /f >nul 2>&1
reg delete "%APPROVED%" /v %CM% /f >nul 2>&1
reg delete "HKLM\SOFTWARE\Classes\Directory\shellex\ContextMenuHandlers\FolderSizeSpike" /f >nul 2>&1
reg delete "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers\FolderSizeSpike" /f >nul 2>&1
rem The Directory property-handler slot is removed only if it holds the spike's CLSID.
reg query "HKLM\SOFTWARE\Classes\Directory\ShellEx\PropertyHandler" /ve 2>nul | find /i "%PH%" >nul
if not errorlevel 1 reg delete "HKLM\SOFTWARE\Classes\Directory\ShellEx\PropertyHandler" /f >nul 2>&1

:restart
echo [3] Restarting Explorer for %USERNAME%.
taskkill /f /fi "USERNAME eq %USERNAME%" /im explorer.exe >nul 2>&1
rem Observed on 10.0.26100.9444: Windows does not restart the shell after taskkill /f,
rem so the non-elevated branch starts it and the elevated branch asks for a manual start.
rem ping as a delay: "timeout" refuses to run when input is redirected.
ping -n 6 127.0.0.1 >nul
tasklist /fi "USERNAME eq %USERNAME%" /fi "IMAGENAME eq explorer.exe" | find /i "explorer.exe" >nul
if not errorlevel 1 goto check
if "%ELEVATED%"=="1" (
    rem Never start Explorer from an elevated prompt: it would run elevated.
    echo     Explorer did not come back. In Task Manager: Run new task, type explorer.exe,
    echo     and leave "Create this task with administrative privileges" UNTICKED.
    goto check
)
start "" "%WINDIR%\explorer.exe"

:check

echo [4] Processes still holding foldersize-spike.dll (should be none after a restart):
tasklist /m foldersize-spike.dll
echo Done. If anything is still wrong, revert the virtual machine to its checkpoint.
endlocal
