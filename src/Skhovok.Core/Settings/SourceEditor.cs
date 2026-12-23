namespace Skhovok.Core.Settings;

/// <summary>
/// Додати чи прибрати джерело в «Мої файли» поза вікном (MCP-сервер для агентів). Правила ті самі, що й у вікні:
/// шлях мусить існувати, назва унікальна й без заборонених символів, прибране не додається автопошуком знову.
/// Самі файли не чіпаються ніколи — змінюється лише список.
/// </summary>
public static class SourceEditor
{
    /// <summary>
    /// Додати теку або файл. <paramref name="forbidden"/> — теки, яких додавати не можна (тека налаштувань із ключем,
    /// локальне сховище): разом із вкладеними й тими, що їх містять. Кидає <see cref="ArgumentException"/> з поясненням.
    /// </summary>
    public static SourceSetting Add(AppSettings s, string path, string? name, SourceProfile profile, IEnumerable<string> forbidden)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Не вказано шлях.");
        if (!System.IO.Path.IsPathFullyQualified(path)) throw new ArgumentException($"Потрібен повний шлях (з диском), а не «{path}».");
        var full = Normalize(path);
        bool isDir = Directory.Exists(full), isFile = !isDir && File.Exists(full);
        if (!isDir && !isFile) throw new ArgumentException($"Немає ні теки, ні файлу «{full}».");
        foreach (var f in forbidden.Where(f => !string.IsNullOrWhiteSpace(f)).Select(Normalize))
            if (Inside(full, f) || Inside(f, full))
                throw new ArgumentException($"«{full}» не можна зберігати: це (або всередині) службова тека Сховка «{f}».");
        if (s.Sources.FirstOrDefault(x => Normalize(x.Path).Equals(full, StringComparison.OrdinalIgnoreCase)) is { } have)
            throw new ArgumentException($"«{full}» уже в списку під назвою «{have.Name}».");

        var baseName = AgentDiscovery.SafeName(string.IsNullOrWhiteSpace(name)
            ? (isDir ? (System.IO.Path.GetFileName(full.TrimEnd('\\')) is { Length: > 0 } n ? n : "Диск " + full[..1])
                     : System.IO.Path.GetFileNameWithoutExtension(full))
            : name);
        var used = s.Sources.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(name) && used.Contains(baseName))
            throw new ArgumentException($"Назва «{baseName}» уже зайнята — у версіях теки змішались би. Дайте іншу.");
        var unique = baseName;
        for (int k = 2; used.Contains(unique); k++) unique = $"{baseName} ({k})";

        var src = new SourceSetting { Name = unique, Path = full, Profile = profile };
        s.Sources.Add(src);
        // Людина (чи агент) додала знову те, що колись прибрала, — більше не «ігнорується».
        s.AutoDiscover.Ignored.RemoveAll(i => Normalize(i).Equals(full, StringComparison.OrdinalIgnoreCase));
        return src;
    }

    /// <summary>Прибрати зі списку за шляхом або назвою. Шлях запам'ятовується, щоб автопошук не повернув його сам.</summary>
    public static SourceSetting Remove(AppSettings s, string pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName)) throw new ArgumentException("Не вказано, що прибрати.");
        var byPath = System.IO.Path.IsPathFullyQualified(pathOrName) ? Normalize(pathOrName) : null;
        var src = s.Sources.FirstOrDefault(x => byPath is not null && Normalize(x.Path).Equals(byPath, StringComparison.OrdinalIgnoreCase))
                  ?? s.Sources.FirstOrDefault(x => x.Name.Equals(pathOrName.Trim(), StringComparison.OrdinalIgnoreCase))
                  ?? throw new ArgumentException($"У списку немає «{pathOrName}» (ні за шляхом, ні за назвою).");
        s.Sources.Remove(src);
        if (!s.AutoDiscover.Ignored.Contains(src.Path, StringComparer.OrdinalIgnoreCase)) s.AutoDiscover.Ignored.Add(src.Path);
        return src;
    }

    /// <summary>
    /// Злити відредаговану людиною таблицю «Мої файли» з тим, що змінилось у файлі, поки таблиця була відкрита
    /// (агент через MCP, автопошук бекапу за розкладом). <paramref name="baseList"/> — з чого таблицю заповнено,
    /// <paramref name="edited"/> — таблиця зараз, <paramref name="disk"/> — свіжий список з файлу.
    /// Правки людини перемагають; додане ззовні, чого в таблиці немає, — додається (з унікальною назвою);
    /// прибране ззовні — прибирається, якщо людина цього рядка не змінювала.
    /// </summary>
    public static (List<SourceSetting> Merged, List<SourceSetting> AddedOutside, List<SourceSetting> RemovedOutside) MergeEdited(
        IReadOnlyList<SourceSetting> baseList, IReadOnlyList<SourceSetting> edited, IReadOnlyList<SourceSetting> disk)
    {
        static bool SamePath(SourceSetting a, SourceSetting b) =>
            a.Path.Length > 0 && b.Path.Length > 0 && Normalize(a.Path).Equals(Normalize(b.Path), StringComparison.OrdinalIgnoreCase);
        static bool Same(SourceSetting a, SourceSetting b) =>
            a.Enabled == b.Enabled && a.Name == b.Name && a.Path == b.Path && a.Profile == b.Profile && a.ExtraExcludes.SequenceEqual(b.ExtraExcludes);

        var merged = edited.Select(Copy).ToList();
        var removed = baseList.Where(b => !disk.Any(d => SamePath(d, b)) && merged.Any(m => SamePath(m, b) && Same(m, b))).Select(Copy).ToList();
        merged.RemoveAll(m => removed.Any(r => SamePath(r, m)));

        var added = new List<SourceSetting>();
        foreach (var d in disk.Where(d => !baseList.Any(b => SamePath(b, d)) && !merged.Any(m => SamePath(m, d))))
        {
            var a = Copy(d);
            var used = merged.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int k = 2; used.Contains(a.Name); k++) a.Name = $"{d.Name} ({k})";
            merged.Add(a);
            added.Add(a);
        }
        return (merged, added, removed);
    }

    static SourceSetting Copy(SourceSetting s) => new()
    {
        Enabled = s.Enabled, Name = s.Name, Path = s.Path, Profile = s.Profile, ExtraExcludes = [.. s.ExtraExcludes],
    };

    internal static string Normalize(string p)
    {
        var full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(p.Trim()));
        return full.Length == 2 && full[1] == ':' ? full + "\\" : full;
    }

    internal static bool Inside(string path, string dir) =>
        path.Equals(dir, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(dir.EndsWith('\\') ? dir : dir + "\\", StringComparison.OrdinalIgnoreCase);
}
