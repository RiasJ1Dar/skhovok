; Інсталятор Сховку — Inno Setup 6 або 7 (https://jrsoftware.org/isinfo.php, безкоштовний).
; Збирати не вручну, а скриптом installer\build.ps1: він публікує exe і передає версію з csproj.
;
; Що НЕ робить деінсталяція — свідомо:
;   * не чіпає сховище (G:\Мій диск\Skhovok або інша тека): це і є бекапи;
;   * локальні налаштування і збережений ключ (%LOCALAPPDATA%\Skhovok) видаляє лише за явною згодою.

#ifndef AppVersion
  #error Збирайте через installer\build.ps1 (він передає /DAppVersion=...)
#endif

#define AppName "Сховок"
#define AppExe "Skhovok.exe"
#define TaskName "Skhovok Daily Backup"
#define ReceiveTaskName "Skhovok Receive"

[Setup]
AppId={{6F1B2D4E-9C3A-4E7B-8A51-2D0C7E9F4B13}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Tertipliatsky
VersionInfoVersion={#AppVersion}
VersionInfoDescription=Сховок — зашифровані резервні копії
DefaultDirName={autopf}\Skhovok
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Типово — для всіх, у Program Files (exe захищений від запису звичайними програмами). Самооновлення там іде
; з дозволом адміністратора (UAC) — див. UpdateFlow. «Лише для мене» — вибір у діалозі, оновлюється без UAC.
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
; Не успадковувати режим попереднього встановлення: 0.5.x і 0.6.0-пре ставились «лише для мене» в AppData —
; тепер типово Program Files, а стара установка прибирається (PrepareToInstall нижче).
UsePreviousPrivileges=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
SetupIconFile=..\src\Skhovok.App\skhovok.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName} {#AppVersion}
OutputDir=..\dist
OutputBaseFilename=Skhovok-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; Якщо Сховок відкритий — запропонувати закрити його перед оновленням чи видаленням.
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "uk"; MessagesFile: "compiler:Languages\Ukrainian.isl"

[Tasks]
Name: "desktopicon"; Description: "Ярлик на робочому столі"; GroupDescription: "Додатково:"
Name: "contextmenu"; Description: "Пункт «Перевірити хеш (Сховок)» у контекстному меню файлів"; GroupDescription: "Додатково:"

[Files]
Source: "..\publish\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion
; GPL і MIT вимагають класти тексти ліцензій поруч із програмою.
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; DestName: "THIRD-PARTY-NOTICES.txt"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{#AppName} — перевірка хешу"; Filename: "{app}\{#AppExe}"; Parameters: "hash"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; HKA = HKLM при встановленні для всіх, HKCU — лише для себе.
Root: HKA; Subkey: "Software\Classes\*\shell\SkhovokHash"; ValueType: string; ValueName: ""; ValueData: "Перевірити хеш (Сховок)"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKA; Subkey: "Software\Classes\*\shell\SkhovokHash"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#AppExe}"",0"; Tasks: contextmenu
Root: HKA; Subkey: "Software\Classes\*\shell\SkhovokHash\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" hash --gui ""%1"""; Tasks: contextmenu

[Run]
; Від імені користувача (не адміністратора): задача розкладу — на новий шлях програми. Стару міг прибрати
; деінсталятор попередньої установки «лише для мене»; що розклад був увімкнений, програма знає з налаштувань.
Filename: "{app}\{#AppExe}"; Parameters: "schedule --repair"; StatusMsg: "Відновлюю розклад бекапів…"; Flags: runhidden runasoriginaluser waituntilterminated
Filename: "{app}\{#AppExe}"; Description: "Запустити Сховок"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallDelete]
; Залишки самооновлення: попередні файли, які ще не встигли прибрати.
Type: files; Name: "{app}\*.old"

[UninstallRun]
; Задачі планувальника вказують на exe, якого після видалення не буде — прибрати їх.
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""{#TaskName}"" /F"; Flags: runhidden; RunOnceId: "DelSchedTask"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""{#ReceiveTaskName}"" /F"; Flags: runhidden; RunOnceId: "DelReceiveTask"

[Code]
const
  UninstKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{6F1B2D4E-9C3A-4E7B-8A51-2D0C7E9F4B13}_is1';

{ Встановлення для всіх, а є стара установка «лише для мене» (AppData\Local\Programs) — тихо прибрати її, інакше
  в системі лишились би дві програми і дві задачі розкладу. Налаштування, ключ і журнали в %LOCALAPPDATA%\Skhovok
  тихий деінсталятор не чіпає; задачу розкладу [Run] вище відновить на новий шлях. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Uninst, Loc: String;
  Code: Integer;
begin
  Result := '';
  if not IsAdminInstallMode then Exit;
  if not RegQueryStringValue(HKCU, UninstKey, 'UninstallString', Uninst) then Exit;
  RegQueryStringValue(HKCU, UninstKey, 'InstallLocation', Loc);
  Log('Знайдено установку «лише для мене»: ' + Loc + ' — прибираю: ' + Uninst);
  if not Exec(RemoveQuotes(Uninst), '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
    Result := 'Не вдалося прибрати попередню установку Сховка «лише для мене» (' + Loc + ', код ' + IntToStr(Code) + '). ' +
              'Видаліть її в «Параметри → Програми» і запустіть інсталятор знову. Бекапи й налаштування від цього не постраждають.';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Dir: String;
begin
  if CurUninstallStep <> usPostUninstall then Exit;
  Dir := ExpandConstant('{localappdata}\Skhovok');
  if not DirExists(Dir) then Exit;
  if UninstallSilent then Exit;
  if MsgBox('Видалити також локальні налаштування, журнали і збережений на цьому ПК ключ?' + #13#10 + #13#10 +
            Dir + #13#10 + #13#10 +
            'Самі бекапи (сховище на Google Drive) НЕ видаляються в будь-якому разі.' + #13#10 +
            'Без збереженого ключа сховище відкривається паролем або ключем відновлення.',
            mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
    DelTree(Dir, True, True, True);
end;
