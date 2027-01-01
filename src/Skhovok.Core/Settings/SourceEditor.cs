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

    static SourceSetting Find(AppSettings s, string pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName)) throw new ArgumentException("Не вказано, яку теку зі списку.");
        var byPath = System.IO.Path.IsPathFullyQualified(pathOrName) ? Normalize(pathOrName) : null;
        return s.Sources.FirstOrDefault(x => byPath is not null && Normalize(x.Path).Equals(byPath, StringComparison.OrdinalIgnoreCase))
               ?? s.Sources.FirstOrDefault(x => x.Name.Equals(pathOrName.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw new ArgumentException($"У списку немає «{pathOrName}» (ні за шляхом, ні за назвою).");
    }

    /// <summary>
    /// Змінити джерело, яке вже є в списку. null — поле не чіпати. Назва й шлях не змінюються: за назвою теки впізнаються у версіях.
    /// Повертає джерело до і після.
    /// </summary>
    /// <param name="excludes">Замінити весь список винятків (порожній — прибрати всі).</param>
    public static (SourceSetting Before, SourceSetting After) Update(AppSettings s, string pathOrName, IReadOnlyList<string>? excludes = null,
        IReadOnlyList<string>? addExcludes = null, IReadOnlyList<string>? removeExcludes = null, SourceProfile? profile = null, bool? enabled = null, bool? gitHubLinks = null)
    {
        if (excludes is null && addExcludes is null && removeExcludes is null && profile is null && enabled is null && gitHubLinks is null)
            throw new ArgumentException("Не вказано, що змінити.");
        if (excludes is not null && (addExcludes is not null || removeExcludes is not null))
            throw new ArgumentException("Або весь список винятків, або додати чи прибрати окремі — не разом.");
        var src = Find(s, pathOrName);
        if (File.Exists(src.Path) && (excludes ?? addExcludes ?? removeExcludes) is not null | profile is not null | gitHubLinks == true)
            throw new ArgumentException($"«{src.Name}» — окремий файл: винятків, профілю й посилання на GitHub у нього не буває.");

        var list = (excludes ?? src.ExtraExcludes).ToList();
        foreach (var r in removeExcludes ?? [])
            if (list.RemoveAll(x => x.Equals(r.Trim(), StringComparison.OrdinalIgnoreCase)) == 0)
                throw new ArgumentException($"Винятку «{r}» у «{src.Name}» немає. Є: {(list.Count == 0 ? "жодного" : string.Join("; ", list))}.");
        // Перевіряється лише нове: те, що людина колись записала по-своєму, не має заважати змінити щось інше.
        if (excludes is not null) list = [.. list.Select(CheckExclude)];
        list = [.. list.Concat((addExcludes ?? []).Select(CheckExclude)).Distinct(StringComparer.OrdinalIgnoreCase)];

        var before = src.Copy();
        src.ExtraExcludes = list;
        src.Profile = profile ?? src.Profile;
        src.Enabled = enabled ?? src.Enabled;
        src.GitHubLinks = gitHubLinks ?? src.GitHubLinks;
        return (before, src);
    }

    /// <summary>Виняток, який мовчки не спрацював би (повний шлях, «..») або викинув би з бекапу все, — помилка, а не «гаразд».</summary>
    public static string CheckExclude(string raw)
    {
        var p = raw.Trim().Replace('\\', '/').Trim('/');
        if (p.Length == 0) throw new ArgumentException("Порожній виняток.");
        if (p.Contains(':') || raw.TrimStart().StartsWith("\\\\")) throw new ArgumentException($"«{raw.Trim()}»: потрібен шлях від теки джерела («vendor/big») або ім'я («*.tmp»), а не повний шлях.");
        if (p.Split('/').Any(x => x is ".." or "." or "")) throw new ArgumentException($"«{raw.Trim()}»: «.», «..» і подвійні скісні риски не підтримуються.");
        if (p.Contains(';')) throw new ArgumentException($"«{raw.Trim()}»: крапка з комою розділяє винятки.");
        if (p.Replace("*", "").Length == 0 || p == "*.*") throw new ArgumentException($"«{raw.Trim()}» викинув би з бекапу все. Щоб не зберігати теку, її вимикають.");
        return raw.TrimStart() is ['/' or '\\', ..] && !p.Contains('/') ? "/" + p : p;
    }

    /// <summary>Прибрати зі списку за шляхом або назвою. Шлях запам'ятовується, щоб автопошук не повернув його сам.</summary>
    public static SourceSetting Remove(AppSettings s, string pathOrName)
    {
        var src = Find(s, pathOrName);
        s.Sources.Remove(src);
        if (!s.AutoDiscover.Ignored.Contains(src.Path, StringComparer.OrdinalIgnoreCase)) s.AutoDiscover.Ignored.Add(src.Path);
        return src;
    }

    /// <summary>
    /// Злити відредаговану людиною таблицю «Мої файли» з тим, що змінилось у файлі, поки таблиця була відкрита
    /// (агент через MCP, автопошук бекапу за розкладом). <paramref name="baseList"/> — з чого таблицю заповнено,
    /// <paramref name="edited"/> — таблиця зараз, <paramref name="disk"/> — свіжий список з файлу.
    /// Правки людини перемагають; додане ззовні, чого в таблиці немає, — додається (з унікальною назвою);
    /// прибране ззовні — прибирається, якщо людина цього рядка не змінювала. Якщо той самий рядок змінили обидва, зливаються
    /// окремі поля: винятки від агента не пропадають через галочку, яку людина саме клацнула.
    /// </summary>
    public static (List<SourceSetting> Merged, List<SourceSetting> AddedOutside, List<SourceSetting> RemovedOutside) MergeEdited(
        IReadOnlyList<SourceSetting> baseList, IReadOnlyList<SourceSetting> edited, IReadOnlyList<SourceSetting> disk)
    {
        static bool SamePath(SourceSetting a, SourceSetting b) =>
            a.Path.Length > 0 && b.Path.Length > 0 && Normalize(a.Path).Equals(Normalize(b.Path), StringComparison.OrdinalIgnoreCase);

        var merged = edited.Select(x => x.Copy()).ToList();
        foreach (var m in merged)
        {
            if (baseList.FirstOrDefault(b => SamePath(b, m)) is not { } was || disk.FirstOrDefault(d => SamePath(d, m)) is not { } now) continue;
            if (m.Enabled == was.Enabled) m.Enabled = now.Enabled;
            if (m.Profile == was.Profile) m.Profile = now.Profile;
            if (m.GitHubLinks == was.GitHubLinks) m.GitHubLinks = now.GitHubLinks;
            if (m.ExtraExcludes.SequenceEqual(was.ExtraExcludes)) m.ExtraExcludes = [.. now.ExtraExcludes];
            if (m.Name == was.Name && !merged.Any(x => x != m && x.Name.Equals(now.Name, StringComparison.OrdinalIgnoreCase))) m.Name = now.Name;
        }
        var removed = baseList.Where(b => !disk.Any(d => SamePath(d, b)) && merged.Any(m => SamePath(m, b) && m.Same(b))).Select(x => x.Copy()).ToList();
        merged.RemoveAll(m => removed.Any(r => SamePath(r, m)));

        var added = new List<SourceSetting>();
        foreach (var d in disk.Where(d => !baseList.Any(b => SamePath(b, d)) && !merged.Any(m => SamePath(m, d))))
        {
            var a = d.Copy();
            var used = merged.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int k = 2; used.Contains(a.Name); k++) a.Name = $"{d.Name} ({k})";
            merged.Add(a);
            added.Add(a);
        }
        return (merged, added, removed);
    }

    internal static string Normalize(string p)
    {
        var full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(p.Trim()));
        return full.Length == 2 && full[1] == ':' ? full + "\\" : full;
    }

    internal static bool Inside(string path, string dir) =>
        path.Equals(dir, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(dir.EndsWith('\\') ? dir : dir + "\\", StringComparison.OrdinalIgnoreCase);
}
