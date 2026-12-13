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
; Типово — лише для себе (без прав адміністратора): тоді програма оновлюється сама (OTA, UpdateFlow).
; Для всіх (Program Files) — вибір у діалозі; такі встановлення оновлюються інсталятором.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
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
Filename: "{app}\{#AppExe}"; Description: "Запустити Сховок"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Залишки самооновлення: попередні файли, які ще не встигли прибрати.
Type: files; Name: "{app}\*.old"

[UninstallRun]
; Задача планувальника вказує на exe, якого після видалення не буде — прибрати її.
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""{#TaskName}"" /F"; Flags: runhidden; RunOnceId: "DelSchedTask"

[Code]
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
