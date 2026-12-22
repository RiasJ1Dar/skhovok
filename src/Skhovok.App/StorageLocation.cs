using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Skhovok.Core.Storage;

namespace Skhovok.App;

/// <summary>
/// Місце сховища одним рядком: шлях до теки або «gdrive://Назва» — тека в «Мій диск», робота через Google Drive API.
/// Тут же — дані OAuth-клієнта і refresh-токен Google (під DPAPI: розшифрує лише цей користувач на цьому ПК).
/// </summary>
internal static class StorageLocation
{
    public const string DefaultDriveFolder = "Skhovok";
    public static string ClientPath => Path.Combine(LocalState.Dir, "gdrive-client.json");
    static string TokenPath => Path.Combine(LocalState.Dir, "gdrive-token.dpapi");
    static readonly byte[] Entropy = "Skhovok Google refresh token v1"u8.ToArray();

    public static bool IsDrive(string location) => GoogleDriveStorage.IsLocation(location);

    public static IStorage Open(string location)
    {
        if (!IsDrive(location)) return new FolderStorage(location);
        var token = LoadToken() ?? throw new UnauthorizedAccessException(
            "Не виконано вхід у Google. У вікні налаштування сховища натисніть «Google Drive напряму…».");
        return new GoogleDriveStorage(new RefreshTokenSource(LoadClient(), token), GoogleDriveStorage.RootNameOf(location));
    }

    public static string Of(IStorage inner) => inner switch
    {
        FolderStorage f => f.Root,
        GoogleDriveStorage g => g.Location,
        _ => throw new NotSupportedException("Невідомий тип сховища: " + inner.GetType().Name),
    };

    /// <summary>
    /// Клієнт Google, вшитий у програму під час збирання (installer\build.ps1 бере його з локального файлу, у репозиторій
    /// він не потрапляє). Для настільних програм Google не вважає client_secret таємницею: без входу людини він нічого не відкриває.
    /// </summary>
    static string? BuiltInJson
    {
        get
        {
            using var s = typeof(StorageLocation).Assembly.GetManifestResourceStream("Skhovok.google-client.json");
            return s is null ? null : new StreamReader(s).ReadToEnd();
        }
    }

    /// <summary>Чи вшито клієнт: тоді вхід — одна кнопка, без файлу client_secret….json.</summary>
    public static bool HasBuiltInClient => BuiltInJson is not null;

    public static bool HasClient => File.Exists(ClientPath) || HasBuiltInClient;

    /// <summary>Свій файл клієнта (якщо людина його поклала) має перевагу над вшитим — токен прив'язаний до клієнта, яким його видано.</summary>
    public static GoogleClient LoadClient()
    {
        if (File.Exists(ClientPath)) return GoogleClient.Parse(File.ReadAllText(ClientPath));
        return BuiltInJson is { } json ? GoogleClient.Parse(json)
            : throw new FileNotFoundException("У цій збірці немає вшитого клієнта Google. Оберіть файл client_secret….json, завантажений з Google Cloud Console.");
    }

    static string AccountPath => Path.Combine(LocalState.Dir, "gdrive-account.txt");

    /// <summary>Під яким обліковим записом Google виконано вхід (запам'ятовується при вході); null — невідомо.</summary>
    public static string? Account => File.Exists(AccountPath) ? File.ReadAllText(AccountPath).Trim() is { Length: > 0 } a ? a : null : null;

    /// <summary>Перевіряє і копіює файл клієнта з Google Cloud Console у локальну теку програми.</summary>
    public static void ImportClient(string jsonFile)
    {
        var text = File.ReadAllText(jsonFile);
        GoogleClient.Parse(text); // FormatException, якщо файл не той
        Directory.CreateDirectory(LocalState.Dir);
        File.WriteAllText(ClientPath, text);
    }

    /// <summary>Вхід у Google через браузер. Блокує до завершення входу (до 5 хвилин).</summary>
    /// <returns>Адреса облікового запису Google або null, якщо Google її не назвав.</returns>
    public static string? SignIn()
    {
        var client = LoadClient();
        var token = GoogleOAuth.Authorize(client,
            url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }), TimeSpan.FromMinutes(5));
        Directory.CreateDirectory(LocalState.Dir);
        File.WriteAllBytes(TokenPath, ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser));
        if (File.Exists(AccountPath)) File.Delete(AccountPath); // адреса попереднього акаунта вже не про цей вхід
        var account = RefreshAccount();
        Log.Write("Вхід у Google виконано" + (account is null ? "" : $" ({account})") + ", токен збережено під DPAPI.");
        return account;
    }

    /// <summary>
    /// Запитати в Google адресу облікового запису і запам'ятати. Невдача не зриває роботу (адреса — лише підпис на «Головній»),
    /// але пишеться в журнал.
    /// </summary>
    public static string? RefreshAccount()
    {
        if (LoadToken() is not { } token) return null;
        try
        {
            var account = GoogleOAuth.AccountEmail(new RefreshTokenSource(LoadClient(), token));
            File.WriteAllText(AccountPath, account ?? "");
            return account;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException or TaskCanceledException or FormatException)
        {
            Log.Write("Адресу облікового запису Google отримати не вдалося: " + ex.Message);
            return null;
        }
    }

    public static string? LoadToken()
    {
        if (!File.Exists(TokenPath)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(TokenPath), Entropy, DataProtectionScope.CurrentUser)); }
        catch (CryptographicException ex) { Log.Write("Токен Google не розшифровується (інший користувач/ПК?): " + ex.Message); return null; }
    }

    public static void SignOut()
    {
        if (File.Exists(TokenPath)) File.Delete(TokenPath);
        if (File.Exists(AccountPath)) File.Delete(AccountPath);
    }
}
