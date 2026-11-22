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

    public static bool HasClient => File.Exists(ClientPath);

    public static GoogleClient LoadClient()
    {
        if (!HasClient) throw new FileNotFoundException("Немає даних OAuth-клієнта Google (client_secret….json). Оберіть файл, завантажений з Google Cloud Console.");
        return GoogleClient.Parse(File.ReadAllText(ClientPath));
    }

    /// <summary>Перевіряє і копіює файл клієнта з Google Cloud Console у локальну теку програми.</summary>
    public static void ImportClient(string jsonFile)
    {
        var text = File.ReadAllText(jsonFile);
        GoogleClient.Parse(text); // FormatException, якщо файл не той
        Directory.CreateDirectory(LocalState.Dir);
        File.WriteAllText(ClientPath, text);
    }

    /// <summary>Вхід у Google через браузер. Блокує до завершення входу (до 5 хвилин).</summary>
    public static void SignIn()
    {
        var token = GoogleOAuth.Authorize(LoadClient(),
            url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }), TimeSpan.FromMinutes(5));
        Directory.CreateDirectory(LocalState.Dir);
        File.WriteAllBytes(TokenPath, ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser));
        Log.Write("Вхід у Google виконано, токен збережено під DPAPI.");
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
    }
}
