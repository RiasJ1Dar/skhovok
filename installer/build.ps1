# Збірка інсталятора: publish → перевірки → ISCC → перевірка ESET.
# Запуск: pwsh -File installer\build.ps1   (з будь-якої теки)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$csproj = Join-Path $root 'src\Skhovok.App\Skhovok.App.csproj'
$version = ([xml](Get-Content $csproj -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "Не знайдено <Version> у $csproj" }

# ISCC: змінна ISCC (повний шлях), потім PATH, потім стандартні теки Inno Setup 6/7.
$iscc = @(
    $env:ISCC,
    (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source,
    "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe", "$env:ProgramFiles\Inno Setup 7\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { throw 'Немає Inno Setup (ISCC.exe). Вкажіть шлях у змінній ISCC або додайте теку Inno Setup у PATH.' }
Write-Host "== ISCC: $iscc"

Write-Host "== Сховок $version"
# Клієнт Google вшивається в exe, щоб вхід був однією кнопкою. Файл не в репозиторії (*.local.json) — кладеться руками
# з Google Cloud Console (OAuth client «Desktop app») або копіюється з %LOCALAPPDATA%\Skhovok\gdrive-client.json.
$client = Join-Path $root 'src\Skhovok.App\google-client.local.json'
if (-not (Test-Path $client)) { throw "Немає $client — інсталятор без вшитого клієнта Google вимагав би від людини файл client_secret….json." }
Write-Host '== Перевірки'
dotnet run --project (Join-Path $root 'tests\Skhovok.Checks') -c Release
if ($LASTEXITCODE -ne 0) { throw 'Перевірки не пройшли — інсталятор не збирається.' }

Write-Host '== Publish'
dotnet publish (Join-Path $root 'src\Skhovok.App') -c Release -o (Join-Path $root 'publish') -nologo
if ($LASTEXITCODE -ne 0) { throw 'publish не вдався' }

Write-Host '== Inno Setup'
& $iscc "/DAppVersion=$version" (Join-Path $PSScriptRoot 'Skhovok.iss')
if ($LASTEXITCODE -ne 0) { throw "ISCC завершився з кодом $LASTEXITCODE" }
$setup = Join-Path $root "dist\Skhovok-Setup-$version.exe"

# Антивірус на цьому ПК — ESET (Defender вимкнений).
$ecls = "$env:ProgramFiles\ESET\ESET Security\ecls.exe"
if (Test-Path $ecls) {
    Write-Host '== ESET'
    # clean-mode=none і no-quarantine: лише повідомити, нічого не видаляти. Коди: 0 — чисто, 50 — загроза, 10 — не все перевірено.
    & $ecls /clean-mode=none /no-quarantine /unwanted /unsafe $setup (Join-Path $root 'publish\Skhovok.exe')
    if ($LASTEXITCODE -ne 0) { throw "ESET повідомив про загрозу або помилку (код $LASTEXITCODE)" }
} else {
    Write-Warning "ESET (ecls.exe) не знайдено — антивірусну перевірку НЕ виконано."
}

$h = (Get-FileHash $setup -Algorithm SHA256).Hash
Write-Host "== Готово: $setup"
Write-Host "   $([math]::Round((Get-Item $setup).Length / 1MB, 1)) МБ, SHA-256 $h"
