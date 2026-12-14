@echo off
setlocal EnableExtensions
rem ===========================================================================
rem  Builds BetterTrumpet (with the automatic ducking module) and puts a
rem  ready-to-run copy in dist\BetterTrumpet-Ducking.
rem
rem  Usage:
rem    build-ducking.bat                     build, copy, start the new build
rem    build-ducking.bat --no-run            build and copy only
rem    build-ducking.bat --autostart         also start the new build at sign-in
rem                                          instead of the installed one
rem    build-ducking.bat --restore-autostart put sign-in autostart back to how it was
rem
rem  Settings are NOT copied or reset: the build reads the same settings as the
rem  installed BetterTrumpet (HKCU\Software\EarTrumpet). A backup is exported to
rem  dist\backup before anything runs; double-click a .reg file there to restore.
rem ===========================================================================

cd /d "%~dp0"
set "OUT=%~dp0dist\BetterTrumpet-Ducking"
set "BACKUP=%~dp0dist\backup"
set "RUNKEY=HKCU\Software\Microsoft\Windows\CurrentVersion\Run"
set "RUN=1"
set "AUTOSTART=0"

for %%A in (%*) do (
    if /i "%%~A"=="--no-run" set "RUN=0"
    if /i "%%~A"=="--autostart" set "AUTOSTART=1"
    if /i "%%~A"=="--restore-autostart" goto :restore_autostart
)

echo [1/6] Checking tools...
where dotnet >nul 2>&1
if errorlevel 1 (
    echo ERROR: .NET SDK not found. Install the .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0
    exit /b 1
)
where npm.cmd >nul 2>&1
if errorlevel 1 (
    echo ERROR: Node.js not found. Install Node.js LTS: https://nodejs.org
    exit /b 1
)
where git >nul 2>&1
if errorlevel 1 (
    echo ERROR: Git not found. Install Git for Windows: https://git-scm.com/download/win
    exit /b 1
)
if not exist ".git" (
    echo ERROR: run this from a git clone ^(git clone ...^), not from a ZIP download.
    echo        The version number is computed from git history.
    exit /b 1
)

echo [2/6] Backing up BetterTrumpet settings to dist\backup...
if not exist "%BACKUP%" mkdir "%BACKUP%"
rem The very first backup is kept forever; "last" is refreshed on every build.
if not exist "%BACKUP%\settings-original.reg" reg export "HKCU\Software\EarTrumpet" "%BACKUP%\settings-original.reg" /y >nul 2>&1
reg export "HKCU\Software\EarTrumpet" "%BACKUP%\settings-last.reg" /y >nul 2>&1
if not exist "%BACKUP%\autostart-original.txt" call :save_autostart

echo [3/6] Closing running BetterTrumpet...
rem Ask politely first so the ducking module can give volumes back, then force.
taskkill /IM BetterTrumpet.exe >nul 2>&1
powershell.exe -NoProfile -Command "Start-Sleep -Seconds 2" >nul 2>&1
taskkill /IM BetterTrumpet.exe /F >nul 2>&1
powershell.exe -NoProfile -Command "Start-Sleep -Milliseconds 600" >nul 2>&1

echo [4/6] Building Release^|x86 (the first build downloads packages and takes a few minutes)...
dotnet build EarTrumpet\EarTrumpet.csproj -c Release -p:Platform=x86 -v:minimal
if errorlevel 1 (
    echo.
    echo BUILD FAILED. Scroll up for the first "error" line.
    exit /b 1
)

echo [5/6] Copying the build to dist\BetterTrumpet-Ducking...
if exist "%OUT%" rmdir /s /q "%OUT%"
robocopy "Build\Release" "%OUT%" /E /XF *.pdb /NFL /NDL /NJH /NJS /NP >nul
if errorlevel 8 (
    echo COPY FAILED.
    exit /b 1
)
copy /y "bt.cmd" "%OUT%\bt.cmd" >nul

rem Paths may contain parentheses, so they are kept out of ( ) blocks below.
if not "%AUTOSTART%"=="1" goto :after_autostart
reg add "%RUNKEY%" /v BetterTrumpet /t REG_SZ /d "\"%OUT%\BetterTrumpet.exe\"" /f >nul
echo       Sign-in autostart now points to the new build.
:after_autostart

echo [6/6] Done: "%OUT%\BetterTrumpet.exe"
if not "%RUN%"=="1" exit /b 0
start "" "%OUT%\BetterTrumpet.exe" >nul 2>&1
echo       Started. Check it with:  "%OUT%\bt.cmd" ducking status
exit /b 0

rem ---------------------------------------------------------------------------
:save_autostart
rem Remembers how the installed BetterTrumpet starts at sign-in (or that it does not).
set "ORIG="
for /f "tokens=2,*" %%a in ('reg query "%RUNKEY%" /v BetterTrumpet 2^>nul ^| find /i "BetterTrumpet"') do set "ORIG=%%b"
if not defined ORIG set "ORIG=none"
> "%BACKUP%\autostart-original.txt" echo(%ORIG%
exit /b 0

:restore_autostart
if not exist "%BACKUP%\autostart-original.txt" (
    echo Nothing to restore: no autostart backup in dist\backup.
    exit /b 1
)
set /p ORIG=<"%BACKUP%\autostart-original.txt"
if /i "%ORIG%"=="none" (
    reg delete "%RUNKEY%" /v BetterTrumpet /f >nul 2>&1
    echo Autostart removed, as it was before.
    exit /b 0
)
set "ORIG=%ORIG:"=%"
reg add "%RUNKEY%" /v BetterTrumpet /t REG_SZ /d "\"%ORIG%\"" /f >nul
echo Autostart restored to: %ORIG%
exit /b 0
