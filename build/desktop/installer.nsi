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
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE CheckFolder
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE English
!insertmacro MUI_LANGUAGE Russian
!insertmacro MUI_LANGUAGE German
!insertmacro MUI_LANGUAGE Spanish
!insertmacro MUI_LANGUAGE Polish
!insertmacro MUI_LANGUAGE PortugueseBR
!insertmacro MUI_LANGUAGE Turkish

LangString Running ${LANG_ENGLISH} "Pocket Music is running. Quit it (also from the tray) and try again."
LangString Running ${LANG_RUSSIAN} "Pocket Music запущен. Закройте его (в том числе в трее) и повторите."
LangString Running ${LANG_GERMAN} "Pocket Music läuft noch. Beende die App (auch im Infobereich) und versuche es erneut."
LangString Running ${LANG_SPANISH} "Pocket Music está abierto. Ciérralo (también en la bandeja) e inténtalo de nuevo."
LangString Running ${LANG_POLISH} "Pocket Music jest uruchomiony. Zamknij go (także w zasobniku) i spróbuj ponownie."
LangString Running ${LANG_PORTUGUESEBR} "O Pocket Music está aberto. Feche-o (também na bandeja) e tente novamente."
LangString Running ${LANG_TURKISH} "Pocket Music çalışıyor. Uygulamadan çıkın (sistem tepsisinden de) ve yeniden deneyin."

LangString Foreign ${LANG_ENGLISH} "This folder holds other files. Choose an empty one or a new one."
LangString Foreign ${LANG_RUSSIAN} "В этой папке есть другие файлы. Выберите пустую или новую."
LangString Foreign ${LANG_GERMAN} "In diesem Ordner liegen andere Dateien. Wähle einen leeren oder neuen Ordner."
LangString Foreign ${LANG_SPANISH} "Esta carpeta contiene otros archivos. Elige una vacía o una nueva."
LangString Foreign ${LANG_POLISH} "W tym folderze są inne pliki. Wybierz pusty lub nowy folder."
LangString Foreign ${LANG_PORTUGUESEBR} "Esta pasta tem outros arquivos. Escolha uma vazia ou uma nova."
LangString Foreign ${LANG_TURKISH} "Bu klasörde başka dosyalar var. Boş ya da yeni bir klasör seçin."
LangString Space ${LANG_ENGLISH} "There is not enough free space on the disk."
LangString Space ${LANG_RUSSIAN} "На диске не хватает места."
LangString Space ${LANG_GERMAN} "Auf dem Datenträger ist nicht genug Platz."
LangString Space ${LANG_SPANISH} "No hay suficiente espacio libre en el disco."
LangString Space ${LANG_POLISH} "Na dysku brakuje miejsca."
LangString Space ${LANG_PORTUGUESEBR} "Não há espaço livre suficiente no disco."
LangString Space ${LANG_TURKISH} "Diskte yeterli boş alan yok."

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

; The installer overwrites and the uninstaller deletes by name: a folder with files of somebody else is not taken. $2 is 1 when it may be.
Function LookAtFolder
    StrCpy $2 1
    StrCmp $INSTDIR "$LOCALAPPDATA\Programs\Pocket Music" done
    IfFileExists "${APP}" done
    ClearErrors
    FindFirst $3 $4 "$INSTDIR\*.*"
    IfErrors done
    next:
    StrCmp $4 "" close
    StrCmp $4 "." more
    StrCmp $4 ".." more
    StrCpy $2 0
    Goto close
    more:
    ClearErrors
    FindNext $3 $4
    IfErrors close
    Goto next
    close:
    FindClose $3
    done:
FunctionEnd

Function CheckFolder
    Call LookAtFolder
    StrCmp $2 1 +3
    MessageBox MB_OK|MB_ICONEXCLAMATION "$(Foreign)"
    Abort
FunctionEnd

Function .onInit
    StrCpy $Update 0
    ${GetParameters} $0
    ClearErrors
    ${GetOptions} $0 "/UPDATE" $1
    IfErrors +2
    StrCpy $Update 1
FunctionEnd

Section
    Call LookAtFolder
    StrCmp $2 1 +3
    SetErrorLevel 4
    Quit
    Call WaitForApp

    ; A half replaced app does not start: without room for all of it nothing is touched, and the app comes back as it was.
    ${GetRoot} "$INSTDIR" $3
    ${DriveSpace} "$3\" "/D=F /S=M" $4
    IntOp $5 ${SIZE} / 1024
    IntCmp $4 $5 0 0 room
    IfSilent +2
    MessageBox MB_OK|MB_ICONEXCLAMATION "$(Space)"
    StrCmp $Update 1 0 +2
    Exec '"${APP}"'
    SetErrorLevel 5
    Quit
    room:
    ; The one file of .NET with its version in the name: the new one does not replace the old one.
    Delete "$INSTDIR\mscordaccore_amd64_amd64_*.dll"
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
    Delete "$INSTDIR\mscordaccore_amd64_amd64_*.dll"
    Delete "$INSTDIR\Uninstall.exe"
    RMDir "$INSTDIR"
    Delete "$SMPROGRAMS\Pocket Music.lnk"
    DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "PocketMusic"
    DeleteRegKey HKCU "${KEY}"
SectionEnd
