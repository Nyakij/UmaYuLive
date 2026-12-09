@echo off
setlocal EnableExtensions
cd /d "%~dp0"
title UmaYuLive - Add-on & Patch Installer

:menu
cls
echo ===============================================================================
echo                  UmaYuLive - Add-on ^& Patch Kit for UmaViewer
echo ===============================================================================
echo.
echo   Pinned upstream UmaViewer commit: 07f82e9f (2026-07-18)
echo.
echo   [1] Auto-download UmaViewer @ 07f82e9f + Apply Add-on ^& Patches
echo   [2] Auto-download + Patch + Build UmaYuLive.exe (Unity 2022.3.62f3, clean)
echo   [3] Apply Add-on ^& Patches to an existing local UmaViewer folder
echo   [4] Dry-run checksum check on an existing local UmaViewer folder
echo   [5] Check build tools (Unity Editor, IL2CPP module, Visual Studio C++)
echo   [6] Exit
echo.
set "CHOICE="
set /p "CHOICE=Select option [1-6] (default: 1): "
if "%CHOICE%"=="" set "CHOICE=1"

if "%CHOICE%"=="1" goto opt_fetch_patch
if "%CHOICE%"=="2" goto opt_fetch_build
if "%CHOICE%"=="3" goto opt_existing_patch
if "%CHOICE%"=="4" goto opt_dryrun
if "%CHOICE%"=="5" goto opt_check_env
if "%CHOICE%"=="6" goto opt_exit

echo.
echo [ERROR] Invalid choice: %CHOICE%
pause
goto menu

:opt_fetch_patch
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup-umayu-live.ps1" -PreserveLibrary
echo.
pause
goto menu

:opt_fetch_build
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup-umayu-live.ps1" -PreserveLibrary -Build -CleanBuild
echo.
pause
goto menu

:opt_existing_patch
echo.
set "SRC_DIR="
set /p "SRC_DIR=Enter path to local UmaViewer (commit 07f82e9f) folder: "
if "%SRC_DIR%"=="" (
    echo [ERROR] Path cannot be empty.
    pause
    goto menu
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup-umayu-live.ps1" -SourceDir "%SRC_DIR%"
echo.
pause
goto menu

:opt_dryrun
echo.
set "SRC_DIR="
set /p "SRC_DIR=Enter path to local UmaViewer folder to verify: "
if "%SRC_DIR%"=="" (
    echo [ERROR] Path cannot be empty.
    pause
    goto menu
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup-umayu-live.ps1" -SourceDir "%SRC_DIR%" -DryRun
echo.
pause
goto menu

:opt_check_env
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup-umayu-live.ps1" -CheckEnvironment
echo.
pause
goto menu

:opt_exit
exit /b 0
