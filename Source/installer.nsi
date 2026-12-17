Unicode true
!include "MUI2.nsh"
!include "FileFunc.nsh"

!define APP      "SnapClip"
!define VERSION  "1.0.0"
!define UNKEY    "Software\Microsoft\Windows\CurrentVersion\Uninstall\SnapClip"
!define RUNKEY   "Software\Microsoft\Windows\CurrentVersion\Run"

Name "${APP}"
OutFile "SnapClip-Setup.exe"
InstallDir "$LOCALAPPDATA\Programs\SnapClip"
InstallDirRegKey HKCU "Software\SnapClip" "InstallDir"
RequestExecutionLevel user          ; no admin prompt needed
SetCompressor /SOLID lzma
BrandingText "${APP} ${VERSION}"

VIProductVersion "1.0.0.0"
VIAddVersionKey "ProductName" "${APP}"
VIAddVersionKey "FileDescription" "${APP} Setup"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "CompanyName" "${APP}"
VIAddVersionKey "LegalCopyright" "${APP}"

!define MUI_ICON   "snapclip.ico"
!define MUI_UNICON "snapclip.ico"
!define MUI_ABORTWARNING
!define MUI_COMPONENTSPAGE_NODESC

!define MUI_WELCOMEPAGE_TITLE "Install SnapClip"
!define MUI_WELCOMEPAGE_TEXT "SnapClip keeps your recent screenshots and everything you copy or cut in one sticky note.$\r$\n$\r$\nPress Ctrl+Shift+S anytime to open it.$\r$\n$\r$\nIt runs quietly in the tray, uses very little memory, never shows pop-ups, and saves every copy straight to disk so a crash can't lose it."
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES

!define MUI_FINISHPAGE_TITLE "SnapClip is ready"
!define MUI_FINISHPAGE_TEXT "Press Ctrl+Shift+S to open it, or click the yellow note icon in the tray (bottom-right, near the clock)."
!define MUI_FINISHPAGE_RUN "$INSTDIR\SnapClip.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Start SnapClip now"
!define MUI_FINISHPAGE_SHOWREADME "$INSTDIR\README.txt"
!define MUI_FINISHPAGE_SHOWREADME_TEXT "Show the quick guide"
!define MUI_FINISHPAGE_SHOWREADME_NOTCHECKED
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Function .onInit
  ; SnapClip needs .NET Framework 4.5+ (built into Windows 8, 10 and 11).
  ReadRegDWORD $0 HKLM "SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full" "Release"
  IntCmp $0 378389 netok 0 netok
    MessageBox MB_YESNO|MB_ICONEXCLAMATION "SnapClip needs Microsoft .NET Framework 4.5 or newer, which wasn't found on this PC.$\r$\n$\r$\nInstall anyway?" IDYES netok
    Abort
  netok:
FunctionEnd

Section "SnapClip" SecMain
  SectionIn RO
  ; close a running copy so it can be updated
  nsExec::Exec 'taskkill /F /IM SnapClip.exe'
  Pop $0
  Sleep 400

  SetOutPath "$INSTDIR"
  File "SnapClip.exe"
  File "README.txt"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  CreateShortCut "$SMPROGRAMS\SnapClip.lnk" "$INSTDIR\SnapClip.exe" "" "$INSTDIR\SnapClip.exe" 0 SW_SHOWNORMAL "" "Recent screenshots + clipboard history (Ctrl+Shift+S)"

  WriteRegStr HKCU "Software\SnapClip" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "${UNKEY}" "DisplayName" "${APP}"
  WriteRegStr HKCU "${UNKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNKEY}" "Publisher" "${APP}"
  WriteRegStr HKCU "${UNKEY}" "DisplayIcon" "$INSTDIR\SnapClip.exe"
  WriteRegStr HKCU "${UNKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${UNKEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${UNKEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNKEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKCU "${UNKEY}" "EstimatedSize" $0
SectionEnd

Section "Start with Windows (recommended)" SecStartup
  WriteRegStr HKCU "${RUNKEY}" "SnapClip" '"$INSTDIR\SnapClip.exe"'
SectionEnd

Section "Desktop shortcut" SecDesktop
  CreateShortCut "$DESKTOP\SnapClip.lnk" "$INSTDIR\SnapClip.exe"
SectionEnd

Section "Uninstall"
  nsExec::Exec 'taskkill /F /IM SnapClip.exe'
  Pop $0
  Sleep 400

  Delete "$INSTDIR\SnapClip.exe"
  Delete "$INSTDIR\README.txt"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  Delete "$SMPROGRAMS\SnapClip.lnk"
  Delete "$DESKTOP\SnapClip.lnk"

  DeleteRegValue HKCU "${RUNKEY}" "SnapClip"
  DeleteRegKey HKCU "${UNKEY}"
  DeleteRegKey HKCU "Software\SnapClip"

  MessageBox MB_YESNO|MB_ICONQUESTION "Also delete your saved clipboard history and settings?" /SD IDNO IDNO keep
    RMDir /r "$APPDATA\SnapClip"
  keep:
SectionEnd
