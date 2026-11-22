# Сховок

Зашифровані резервні копії на Google Drive (або будь-яку теку) з GUI. Один exe,
усе вбудовано (.NET 10, self-contained). Безкоштовні залежності: BouncyCastle (MIT).

## Що вміє

- **Шифрування** — каскад ДСТУ 7624 «Калина-512» → AES-256, автентичність HMAC-SHA512,
  пароль — Argon2id, плюс ключ відновлення на папері.
- **Дедуплікація і версії** — змінені частини файлів, політика «останні / щоденні /
  щотижневі / щомісячні», чистка старого.
- **Цілісність** — Купина-512 кожного файлу в знімку; `SHA256SUMS`/`MD5SUMS` кожного
  файлу сховища; швидка й повна перевірка (повна звіряє кожен файл на Google Drive).
- **Перевірка хешів** без зовнішніх програм — MD5, SHA-1/2/3, Купина, ДСТУ ГОСТ 34.311,
  EXLIBRIS; файли сум `.md5`/`.sha256`/… і `.hash`.
- **Розклад** через Планувальник завдань Windows, без прав адміністратора.

## Збірка

```powershell
dotnet run --project tests/Skhovok.Checks -c Release      # перевірки
dotnet publish src/Skhovok.App -c Release -o publish       # publish\Skhovok.exe
pwsh -File installer/build.ps1                             # інсталятор (потрібен Inno Setup 6)
```

## Командний рядок

```
Skhovok.exe backup [--scheduled]        бекап (ключ має бути збережений на ПК)
Skhovok.exe check [--full]              перевірка сховища
Skhovok.exe hash <файл> [-a MD5,SHA-256] [-e очікуваний]
Skhovok.exe hash --check <файл-сум>     перевірити .md5/.sha256/.hash
Skhovok.exe hash --create <тека> [-a SHA-256]
Skhovok.exe hash                        окреме вікно перевірки хешу
```

Початковий список тек для нового сховища — у локальному
`%LOCALAPPDATA%\Skhovok\default-sources.json` (JSON-масив `{Name, Path, Profile, ExtraExcludes}`),
у репозиторій не потрапляє.

План — [PLAN.md](PLAN.md).
