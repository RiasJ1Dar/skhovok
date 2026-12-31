namespace Skhovok.Core.Settings;

/// <summary>
/// Приватні копії стану. Програмам, запущеним із застосунку-пакета (MSIX, напр. Claude), Windows підміняє запис у
/// <c>%LOCALAPPDATA%</c> на <c>Packages\&lt;пакет&gt;\LocalCache\Local</c>. Сховок до 0.7.2, запущений звідти як MCP-сервер,
/// писав налаштування туди, а бекап за розкладом читав справжні. Тут — розпізнати таку копію і не загубити те, що в неї додали.
/// </summary>
public static class PrivateState
{
    /// <summary>Назва пакета, якщо шлях (справжній, від Windows) веде в приватну копію; null — звичайний шлях.</summary>
    public static string? PackageOf(string finalPath)
    {
        var p = finalPath.Split('\\', '/');
        for (int i = 0; i + 2 < p.Length; i++)
            if (p[i].Equals("Packages", StringComparison.OrdinalIgnoreCase) && p[i + 2].Equals("LocalCache", StringComparison.OrdinalIgnoreCase))
                return p[i + 1];
        return null;
    }

    /// <summary>Приватні копії теки <paramref name="dir"/> в усіх пакетах, де є settings.json.</summary>
    public static List<(string Package, string Dir)> Copies(string localAppData, string dir)
    {
        var rel = Path.GetRelativePath(localAppData, dir);
        var packages = Path.Combine(localAppData, "Packages");
        if (Path.IsPathRooted(rel) || rel.StartsWith("..", StringComparison.Ordinal) || !Directory.Exists(packages)) return [];
        return [.. Directory.EnumerateDirectories(packages)
            .Select(p => (Package: Path.GetFileName(p), Dir: Path.Combine(p, "LocalCache", "Local", rel)))
            .Where(c => File.Exists(Path.Combine(c.Dir, "settings.json")))];
    }

    /// <summary>
    /// Додати в справжні налаштування джерела, які є лише в приватній копії. Нічого не прибирає і наявного не змінює;
    /// прибране людиною (<see cref="AutoDiscoverSetting.Ignored"/>) не повертає. Шлях, якого зараз немає (від'єднаний диск),
    /// пропускає — копія лишається на місці, тож джерело додасться, коли він з'явиться. Повторний виклик нічого не змінює.
    /// </summary>
    public static List<SourceSetting> Adopt(AppSettings real, AppSettings copy)
    {
        var added = new List<SourceSetting>();
        foreach (var c in copy.Sources)
        {
            if (!Path.IsPathFullyQualified(c.Path) || !(Directory.Exists(c.Path) || File.Exists(c.Path))) continue;
            if (real.Sources.Any(r => Same(r.Path, c.Path)) || real.AutoDiscover.Ignored.Any(i => Same(i, c.Path))) continue;
            var used = real.Sources.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var name = c.Name;
            for (int k = 2; used.Contains(name); k++) name = $"{c.Name} ({k})";
            var s = new SourceSetting { Name = name, Path = c.Path, Enabled = c.Enabled, Profile = c.Profile, ExtraExcludes = [.. c.ExtraExcludes] };
            real.Sources.Add(s);
            added.Add(s);
        }
        return added;

        static bool Same(string a, string b) => Trim(a).Equals(Trim(b), StringComparison.OrdinalIgnoreCase);
        static string Trim(string p) => Path.IsPathFullyQualified(p) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) : p;
    }
}
