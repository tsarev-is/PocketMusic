; The installer of the desktop client for one user, without the rights of an administrator.
; The app updates itself with it: /S /UPDATE waits for the end of the running app, replaces it and starts it again.
Unicode true
SetCompressor /SOLID lzma

!include MUI2.nsh
!include FileFunc.nsh

!define APP "$INSTDIR\PocketMusic.Desktop.exe"
!define KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\PocketMusic"

Name "Pocket Music"
OutFile PocketMusic-Setup.exe
RequestExecutionLevel user
InstallDir "$LOCALAPPDATA\Programs\Pocket Music"
InstallDirRegKey HKCU "${KEY}" InstallLocation
VIProductVersion "${VERSION}.0"
VIAddVersionKey ProductName "Pocket Music"
VIAddVersionKey FileDescription "Pocket Music Setup"
VIAddVersionKey FileVersion "${VERSION}"
VIAddVersionKey ProductVersion "${VERSION}"
VIAddVersionKey LegalCopyright "MIT License"

!define MUI_ICON icon.ico
!define MUI_UNICON icon.ico
!define MUI_FINISHPAGE_RUN "${APP}"
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE English
!insertmacro MUI_LANGUAGE Russian

LangString Running ${LANG_ENGLISH} "Pocket Music is running. Quit it (also from the tray) and try again."
LangString Running ${LANG_RUSSIAN} "Pocket Music запущен. Закройте его (в том числе в трее) и повторите."

Var Update

; A program that runs cannot be opened for writing.
!macro WAIT_FOR_APP un
Function ${un}WaitForApp
    StrCpy $1 0
    look:
    IfFileExists "${APP}" 0 free
    ClearErrors
    FileOpen $0 "${APP}" a
    IfErrors busy
    FileClose $0
    Goto free
    busy:
    IfSilent 0 ask
    IntOp $1 $1 + 1
    IntCmp $1 60 stop
    Sleep 500
    Goto look
    ask:
    MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "$(Running)" IDRETRY look
    stop:
    SetErrorLevel 3
    Quit
    free:
FunctionEnd
!macroend
!insertmacro WAIT_FOR_APP ""
!insertmacro WAIT_FOR_APP "un."

Function .onInit
    StrCpy $Update 0
    ${GetParameters} $0
    ClearErrors
    ${GetOptions} $0 "/UPDATE" $1
    IfErrors +2
    StrCpy $Update 1
FunctionEnd

Section
    Call WaitForApp
    SetOutPath "$INSTDIR"
    File /r "app\*.*"
    WriteUninstaller "$INSTDIR\Uninstall.exe"
    CreateShortcut "$SMPROGRAMS\Pocket Music.lnk" "${APP}"
    WriteRegStr HKCU "${KEY}" DisplayName "Pocket Music"
    WriteRegStr HKCU "${KEY}" DisplayVersion "${VERSION}"
    WriteRegStr HKCU "${KEY}" DisplayIcon "${APP}"
    WriteRegStr HKCU "${KEY}" Publisher "Pocket Music"
    WriteRegStr HKCU "${KEY}" InstallLocation "$INSTDIR"
    WriteRegStr HKCU "${KEY}" UninstallString '"$INSTDIR\Uninstall.exe"'
    WriteRegStr HKCU "${KEY}" QuietUninstallString '"$INSTDIR\Uninstall.exe" /S'
    WriteRegDWORD HKCU "${KEY}" EstimatedSize ${SIZE}
    WriteRegDWORD HKCU "${KEY}" NoModify 1
    WriteRegDWORD HKCU "${KEY}" NoRepair 1
    StrCmp $Update 1 0 +2
    Exec '"${APP}"'
SectionEnd

; The library, the settings and the music stay.
Section Uninstall
    Call un.WaitForApp
    !include uninstall.nsh
    Delete "$INSTDIR\Uninstall.exe"
    RMDir "$INSTDIR"
    Delete "$SMPROGRAMS\Pocket Music.lnk"
    DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "PocketMusic"
    DeleteRegKey HKCU "${KEY}"
SectionEnd
