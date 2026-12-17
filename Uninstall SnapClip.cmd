@echo off
setlocal
title Uninstall SnapClip
set "DEST=%LOCALAPPDATA%\Programs\SnapClip"

if exist "%DEST%\Uninstall.exe" (
  start "" "%DEST%\Uninstall.exe"
  exit /b 0
)

echo Removing SnapClip...
taskkill /F /IM SnapClip.exe >nul 2>&1
timeout /t 1 /nobreak >nul
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v SnapClip /f >nul 2>&1
powershell -NoProfile -Command "Remove-Item -LiteralPath (Join-Path ([Environment]::GetFolderPath('Desktop')) 'SnapClip.lnk'), (Join-Path ([Environment]::GetFolderPath('Programs')) 'SnapClip.lnk') -ErrorAction SilentlyContinue"
if exist "%DEST%" rmdir /s /q "%DEST%"

choice /C YN /M "Also delete your saved clipboard history and settings"
if errorlevel 2 goto done
rmdir /s /q "%APPDATA%\SnapClip"
:done
echo SnapClip has been removed.
pause
