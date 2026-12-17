@echo off
setlocal
title SnapClip installer
set "SRC=%~dp0App\SnapClip.exe"
set "DEST=%LOCALAPPDATA%\Programs\SnapClip"

if not exist "%SRC%" (
  echo Could not find App\SnapClip.exe next to this file.
  echo Please unzip the whole SnapClip folder first, then run this again.
  pause
  exit /b 1
)

echo Installing SnapClip...
taskkill /F /IM SnapClip.exe >nul 2>&1
timeout /t 1 /nobreak >nul
if not exist "%DEST%" mkdir "%DEST%"
copy /Y "%SRC%" "%DEST%\SnapClip.exe" >nul
if errorlevel 1 (
  echo Could not copy SnapClip.exe. Is it still running? Close it from the tray and try again.
  pause
  exit /b 1
)
copy /Y "%~dp0README.txt" "%DEST%\README.txt" >nul 2>&1

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$d = $env:DEST; Get-ChildItem -LiteralPath $d | Unblock-File;" ^
  "$s = New-Object -ComObject WScript.Shell;" ^
  "foreach ($p in @([Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('Programs'))) {" ^
  "  $l = $s.CreateShortcut((Join-Path $p 'SnapClip.lnk'));" ^
  "  $l.TargetPath = (Join-Path $d 'SnapClip.exe'); $l.WorkingDirectory = $d;" ^
  "  $l.Description = 'Recent screenshots + clipboard history (Ctrl+Shift+S)'; $l.Save() }"

reg add "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v SnapClip /t REG_SZ /d "\"%DEST%\SnapClip.exe\"" /f >nul

start "" "%DEST%\SnapClip.exe"
echo.
echo Done! SnapClip is running in the tray and has an icon on your Desktop.
echo Press Ctrl+Shift+S to open it.
echo.
pause
