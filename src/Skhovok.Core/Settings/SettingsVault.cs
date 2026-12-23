using System.Text;
using Skhovok.Core.Crypto;
using Skhovok.Core.Repo;

namespace Skhovok.Core.Settings;

/// <summary>
/// Копії налаштувань у сховищі (зашифровані). У кожного ПК — свої: інакше список тек одного ПК затирав би список іншого.
/// Чиї налаштування — видно з мітки в імені файлу; мітка рахується з ключем сховища, тож назви ПК не видає.
/// </summary>
public static class SettingsVault
{
    private const int KeepPerComputer = 3;

    private static string Tag(Repository repo, Origin o) =>
        repo.ComputeChunkId(Encoding.UTF8.GetBytes($"settings-origin|{o.Host.ToUpperInvariant()}|{o.User.ToUpperInvariant()}")).ToString()[..8].ToLowerInvariant();

    private static List<string> Names(Repository repo) =>
        repo.Storage.List(RepoPaths.Settings).Where(f => f.EndsWith(".set")).Select(f => f[..^4]).Order(StringComparer.Ordinal).ToList();

    // Ім'я: дата-час-випадкове[-мітка]. Без мітки писали версії до 0.8.
    private static string TagOf(string name) => name.Split('-') is { Length: 4 } p ? p[3] : "";

    public static void Save(Repository repo, AppSettings settings, Origin origin)
    {
        var tag = Tag(repo, origin);
        var name = $"{RepoPaths.NewTimedName(DateTime.UtcNow)}-{tag}";
        repo.Storage.WriteAll(RepoPaths.SettingsFile(name), repo.SealObject(BlobKind.Settings, name, settings.Serialize()));
        var all = Names(repo);
        // Старі файли без мітки: досить найновішого — з нього почне ПК, якого тут ще не було.
        foreach (var old in all.Where(n => TagOf(n) == tag).SkipLast(KeepPerComputer).Concat(all.Where(n => TagOf(n).Length == 0).SkipLast(1)))
            repo.Storage.Delete(RepoPaths.SettingsFile(old));
    }

    /// <summary>
    /// Налаштування для цього ПК: його власні, а якщо він тут уперше — чужі, пристосовані (див. <see cref="ForNewComputer"/>).
    /// null — у сховищі налаштувань немає.
    /// </summary>
    public static AppSettings? Load(Repository repo, Origin origin)
    {
        var names = Names(repo);
        var tag = Tag(repo, origin);
        if (names.LastOrDefault(n => TagOf(n) == tag) is { } own) return Read(repo, own);
        return names.LastOrDefault() is { } other ? ForNewComputer(Read(repo, other)) : null;
    }

    private static AppSettings Read(Repository repo, string name) =>
        AppSettings.Parse(repo.OpenObject(BlobKind.Settings, name, repo.Storage.ReadAll(RepoPaths.SettingsFile(name))));

    /// <summary>
    /// Список тек іншого ПК — лише підказка: чого тут немає, лишається в списку без галочки, розклад вмикає людина,
    /// а друга копія і отримання тек прив'язані до дисків того ПК.
    /// </summary>
    public static AppSettings ForNewComputer(AppSettings other)
    {
        var s = other.Clone();
        foreach (var src in s.Sources) src.Enabled &= Directory.Exists(src.Path) || File.Exists(src.Path);
        s.Schedule.Enabled = false;
        s.Mirror = new();
        s.Receive = new();
        return s;
    }
}
