# Збірка інсталятора: publish → перевірки → ISCC → перевірка ESET.
# Запуск: pwsh -File installer\build.ps1   (з будь-якої теки); -NoOta — без каналу самооновлення.
param([switch]$NoOta)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$props = Join-Path $root 'src\Directory.Build.props'
$version = ([xml](Get-Content $props -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "Не знайдено <Version> у $props" }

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

# Канал самооновлення у форматі ota-sign (https://github.com/RiasJ1Dar/ota-sign): ті самі файли, що ставить інсталятор,
# під тими самими іменами. ota-sign кладе блоби в blobs/, а в релізі GitHub тек немає — тому dist\ota-<версія>\ пласка:
# manifest.json, manifest.sig і <sha512>.bin — усе це вантажиться в реліз поруч з інсталятором.
if ($NoOta) {
    Write-Warning 'Канал оновлень НЕ зібрано (-NoOta): такий реліз встановлені програми не побачать.'
} else {
    # Формат залежить від версії — той самий поріг, що Updater.Format3From. До 0.7.0 — формат 2: його розуміють
    # усі встановлені програми, і ним підписано перехідний реліз, що вчить клієнт формату 3. З 0.7.0 — формат 3
    # (ota-sign 0.2+) з лічильником, порахованим з версії так само, як Updater.SequenceFor. Розбіжність ловить
    # `update --verify` нижче: клієнт відкидає версію, підписану не тим форматом.
    $v = [version]$version
    $format3 = $v -ge [version]'0.7.0'
    $sequence = [uint64]$v.Major * 1000000 + [uint64]$v.Minor * 1000 + [uint64][Math]::Max(0, $v.Build)
    if ($format3) {
        Write-Host "== OTA (ota-sign, формат 3, лічильник $sequence)"
        $otaSign = (Get-Command ota-sign -ErrorAction SilentlyContinue).Source
        if (-not $otaSign) { throw 'Немає ota-sign: cargo install ota-sign --features cli' }
        if (-not ((& $otaSign publish --help) -match '--sequence')) { throw "$otaSign — стара ota-sign (без --sequence). Потрібна 0.2+: cargo install ota-sign --features cli --force" }
        $otaArgs = @('--sequence', $sequence)
    } else {
        Write-Host '== OTA (ota-sign 0.1, формат 2)'
        # Стара ota-sign лежить окремо, щоб не плутатися з новою в PATH. Змінна OTA_SIGN_LEGACY — повний шлях до неї.
        $otaSign = @($env:OTA_SIGN_LEGACY, 'D:\Tools\ota-sign-0.1\bin\ota-sign.exe') | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
        if (-not $otaSign) { throw 'Немає ota-sign 0.1 для формату 2: cargo install --git https://github.com/RiasJ1Dar/ota-sign --rev dd6ff3b3 --locked --root D:\Tools\ota-sign-0.1 (або шлях у OTA_SIGN_LEGACY)' }
        if ((& $otaSign publish --help) -match '--sequence') { throw "$otaSign підписує формат 3, а версія $version мусить бути у форматі 2 — інакше встановлені програми її не приймуть" }
        $otaArgs = @()
    }
    $secret = if ($env:SKHOVOK_OTA_SECRET) { $env:SKHOVOK_OTA_SECRET } else { Join-Path $HOME '.skhovok-release\skhovok.secret' }
    if (-not (Test-Path $secret)) { throw "Немає ключа підпису оновлень $secret (ota-sign keygen). Без нього реліз не оновить жодну встановлену програму." }
    $work = Join-Path $root "dist\ota-work-$version"
    $flat = Join-Path $root "dist\ota-$version"
    Remove-Item -Recurse -Force $work, $flat -ErrorAction SilentlyContinue
    $files = New-Item -ItemType Directory -Force (Join-Path $work 'files')
    Copy-Item (Join-Path $root 'publish\Skhovok.exe') $files
    Copy-Item (Join-Path $root 'LICENSE') (Join-Path $files 'LICENSE.txt')
    Copy-Item (Join-Path $root 'THIRD-PARTY-NOTICES.md') (Join-Path $files 'THIRD-PARTY-NOTICES.txt')
    & $otaSign publish --source $files --out (Join-Path $work 'channel') --app Skhovok --version $version --secret $secret @otaArgs
    if ($LASTEXITCODE -ne 0) { throw "ota-sign publish завершився з кодом $LASTEXITCODE" }
    New-Item -ItemType Directory -Force $flat | Out-Null
    Copy-Item (Join-Path $work 'channel\manifest.json'), (Join-Path $work 'channel\manifest.sig') $flat
    Copy-Item (Join-Path $work 'channel\blobs\*.bin') $flat
    Remove-Item -Recurse -Force $work
    # ⚠️ Запобіжник: перевірити канал САМЕ тим exe, що йде в реліз, — його вшитим ключем. Ключ підпису міг розійтися
    # з вшитим, і тоді оновлення мовчки відкидалось би в кожного (так було в TwitchDropFarm два тижні).
    & (Join-Path $root 'publish\Skhovok.exe') update --verify $flat $version | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Канал оновлень не проходить перевірку програмою (код $LASTEXITCODE) — реліз не публікувати." }
    Write-Host '== Самооновлення наскрізь'
    & (Join-Path $PSScriptRoot 'test-update.ps1') -Ota $flat
}

$h = (Get-FileHash $setup -Algorithm SHA256).Hash
Write-Host "== Готово: $setup"
Write-Host "   $([math]::Round((Get-Item $setup).Length / 1MB, 1)) МБ, SHA-256 $h"
if (-not $NoOta) {
    Write-Host "   Канал оновлень: $flat — у реліз v$version разом з інсталятором:"
    Write-Host "   gh release create v$version dist/Skhovok-Setup-$version.exe dist/ota-$version/* --title ""Сховок $version"" --notes-file <нотатки>"
}
