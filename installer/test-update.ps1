# Наскрізна перевірка самооновлення в Program Files, лише без UAC: програма зі старішою версією підміняє себе
# щойно зібраним каналом оновлень тим самим кодом (update --apply-elevated) у тимчасовій теці.
# Навіщо: у 0.6.0–0.6.2 підміна падала на КОЖНОМУ ПК, а помітила це людина. Окремі перевірки підміни файлів
# проходили — ламалась саме робота одного exe після того, як його замінено.
# Запуск: pwsh -File installer\test-update.ps1 -Ota dist\ota-<версія>
param([Parameter(Mandatory)][string]$Ota)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$Ota = (Resolve-Path $Ota).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ('skhovok-upd-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$app = Join-Path $work 'app'; $stage = Join-Path $work 'stage'; $state = Join-Path $work 'home'
$null = New-Item -ItemType Directory -Force $app, (Join-Path $stage 'files'), $state
try {
    # Той самий код, але «старіша» версія — інакше підміна справедливо відмовиться.
    dotnet publish (Join-Path $root 'src\Skhovok.App') -c Release -o $app -nologo -v q -p:Version=0.0.1 "-p:IntermediateOutputPath=$work\obj\"
    if ($LASTEXITCODE -ne 0) { throw 'publish для перевірки оновлення не вдався' }
    Copy-Item (Join-Path $Ota 'manifest.json'), (Join-Path $Ota 'manifest.sig') $stage
    $blobs = @{}
    Get-ChildItem $Ota -Filter *.bin | ForEach-Object { $blobs[(Get-FileHash $_ -Algorithm SHA512).Hash] = $_.FullName }
    $files = (Get-Content (Join-Path $stage 'manifest.json') -Raw | ConvertFrom-Json).files
    foreach ($f in $files) {
        $dest = Join-Path $stage "files\$($f.path)"
        $null = New-Item -ItemType Directory -Force (Split-Path $dest)
        Copy-Item $blobs[$f.sha512.ToUpperInvariant()] $dest
    }
    $env:SKHOVOK_HOME = $state
    $p = Start-Process (Join-Path $app 'Skhovok.exe') -ArgumentList "update --apply-elevated `"$stage`"" -WorkingDirectory $app -PassThru -WindowStyle Hidden
    if (-not $p.WaitForExit(120000)) { $p.Kill(); throw 'Оновлення за 2 хвилини не завершилось.' }
    $log = Get-ChildItem $state -Recurse -Filter *.log | Get-Content -Raw
    if ($p.ExitCode -ne 0) { throw "Самооновлення не працює (код $($p.ExitCode)):`n$log" }
    foreach ($f in $files) {
        if ((Get-FileHash (Join-Path $app $f.path) -Algorithm SHA512).Hash -ne $f.sha512) { throw "$($f.path) після оновлення не той, що в каналі." }
    }
    Write-Host "Самооновлення працює: файлів $($files.Count), пробний запуск нової версії пройдено."
} finally {
    Remove-Item Env:SKHOVOK_HOME -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
