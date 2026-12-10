Unicode true
ManifestDPIAware true
RequestExecutionLevel user
Name "T3 Code Startup Companion"
BrandingText "Independent T3 Code companion"
!ifndef OUTPUT_FILE
!define OUTPUT_FILE "T3CodeStartupCompanion-Windows-x64-Setup.exe"
!endif
OutFile "${OUTPUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\T3CodeStartupCompanion"
ShowInstDetails show
ShowUninstDetails show
SetCompressor /SOLID zlib
!include "MUI2.nsh"
!include "x64.nsh"
!include "WinVer.nsh"
!include "FileFunc.nsh"
!define KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\T3CodeStartupCompanion"
!define MUI_ICON "Companion.ico"
!define MUI_UNICON "Companion.ico"
!insertmacro MUI_PAGE_WELCOME
Page components
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\T3BootCompanion.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Open T3 Code Startup Companion"
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"
VIProductVersion "1.6.4.0"
VIAddVersionKey "ProductName" "T3 Code Startup Companion"
VIAddVersionKey "FileDescription" "T3 Code Startup Companion x64 Installer"
VIAddVersionKey "FileVersion" "1.6.4.0"
VIAddVersionKey "LegalCopyright" "Independent companion; runtime notices included"

!macro RequireClosed
  System::Call 'kernel32::OpenMutexW(i 0x100000, i 0, w "Local\T3BootCompanion") p.r0'
  StrCmp $0 0 closed
  System::Call 'kernel32::CloseHandle(p r0)'
  MessageBox MB_OK|MB_ICONEXCLAMATION "Please exit T3 Code Startup Companion from the system tray, then run this installer or uninstaller again."
  Abort
  closed:
!macroend

Function .onInit
  ${IfNot} ${AtLeastWin10}
    MessageBox MB_OK|MB_ICONEXCLAMATION "Windows 10 or later is required."
    Abort
  ${EndIf}
  ${IfNot} ${IsNativeAMD64}
    MessageBox MB_OK|MB_ICONEXCLAMATION "This package is for x64 Windows on Intel or AMD."
    Abort
  ${EndIf}
  ${GetParameters} $1
  ClearErrors
  ${GetOptions} $1 "/WAITFORCOMPANION" $2
  IfErrors standard_install
    StrCpy $3 0
    wait_for_companion:
    System::Call 'kernel32::OpenMutexW(i 0x100000, i 0, w "Local\T3BootCompanion") p.r0'
    StrCmp $0 0 standard_install
    System::Call 'kernel32::CloseHandle(p r0)'
    Sleep 250
    IntOp $3 $3 + 1
    IntCmp $3 80 standard_install wait_for_companion standard_install
  standard_install:
  !insertmacro RequireClosed
FunctionEnd

Section "T3 Code Startup Companion"
  SectionIn RO
  !insertmacro RequireClosed
  SetRegView 64
  SetShellVarContext current
  SetOutPath "$INSTDIR"
  SetDetailsPrint none
  SetOverwrite on
  File /r "payload\*.*"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateDirectory "$SMPROGRAMS\T3 Code Startup Companion"
  CreateShortCut "$SMPROGRAMS\T3 Code Startup Companion\T3 Code Startup Companion.lnk" "$INSTDIR\T3BootCompanion.exe"
  WriteRegStr HKCU "${KEY}" "DisplayName" "T3 Code Startup Companion"
  WriteRegStr HKCU "${KEY}" "DisplayVersion" "1.6.4"
  WriteRegStr HKCU "${KEY}" "DisplayIcon" "$INSTDIR\T3BootCompanion.exe"
  WriteRegStr HKCU "${KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${KEY}" "NoRepair" 1
SectionEnd

Section "Create desktop shortcut"
  SetShellVarContext current
  CreateShortCut "$DESKTOP\T3 Code Startup Companion.lnk" "$INSTDIR\T3BootCompanion.exe"
SectionEnd

Function un.onInit
  !insertmacro RequireClosed
FunctionEnd

Section "Uninstall"
  !insertmacro RequireClosed
  SetRegView 64
  SetShellVarContext current
  Delete "$DESKTOP\T3 Code Startup Companion.lnk"
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "T3CodeStartupCompanion"
  Delete "$SMPROGRAMS\T3 Code Startup Companion\T3 Code Startup Companion.lnk"
  RMDir "$SMPROGRAMS\T3 Code Startup Companion"
  !include "uninstall-files.nsh"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  DeleteRegKey HKCU "${KEY}"
SectionEnd
