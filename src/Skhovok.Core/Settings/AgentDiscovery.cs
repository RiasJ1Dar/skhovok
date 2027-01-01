using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skhovok.Core.Settings;

/// <summary>Знайдене, що варто зберігати. <see cref="Suggested"/> — галочка за замовчуванням; <see cref="Covered"/> — уже в бекапі.</summary>
public sealed record SourceCandidate(string Group, string Name, string Path, SourceProfile Profile, string[] ExtraExcludes,
                                     bool Suggested, string Note, bool Covered = false);

/// <summary>
/// Пошук того, що люди забувають зберігати: теки ШІ-агентів (Claude Code, Codex, Grok, Gemini) з розмовами, пам'яттю
/// і скілами, сховища нотаток Obsidian і теки проєктів, у яких агенти працювали (зі списків самих агентів).
/// Нічого не змінює — лише читає конфіги агентів і Obsidian. Чого немає на диску — не пропонується.
/// </summary>
public static partial class AgentDiscovery
{
    public const string GroupClaude = "Claude Code";
    public const string GroupCodex = "Codex";
    public const string GroupOther = "Інші агенти";
    public const string GroupObsidian = "Нотатки Obsidian";
    public const string GroupProjects = "Теки проєктів Claude і Codex";

    /// <param name="home">Тека користувача (%USERPROFILE%).</param>
    /// <param name="appData">%APPDATA% (Roaming) — там список сховищ Obsidian.</param>
    /// <param name="existing">Шляхи, що вже є у «Мої файли».</param>
    public static List<SourceCandidate> Find(string home, string appData, IEnumerable<string> existing)
    {
        var have = existing.Select(Normalize).Where(p => p.Length > 0).ToList();
        var list = new List<SourceCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string group, string name, string path, SourceProfile profile, string[] extra, bool suggested, string note)
        {
            path = Normalize(path);
            if (path.Length == 0 || !seen.Add(path)) return;
            if (!Directory.Exists(path) && !File.Exists(path)) return;
            var covering = have.FirstOrDefault(h => IsSameOrInside(path, h));
            if (covering is not null)
            {
                list.Add(new SourceCandidate(group, name, path, profile, extra, false,
                    covering.Equals(path, StringComparison.OrdinalIgnoreCase) ? "уже в бекапі" : $"уже в бекапі у складі «{covering}»", Covered: true));
                return;
            }
            var inside = have.Where(h => IsSameOrInside(h, path)).ToList();
            if (inside.Count > 0) note = Join(note, $"містить теки, що вже в бекапі ({inside.Count}) — вони збережуться двічі");
            list.Add(new SourceCandidate(group, name, path, profile, extra, suggested, note));
        }

        // ── агенти ── (профіль «Агент» відкидає плагіни, кеші й файли входу; тут — ще те, що лише в цього агента)
        var claude = Path.Combine(home, ".claude");
        var codex = Path.Combine(home, ".codex");
        var grok = Path.Combine(home, ".grok");
        var gemini = Path.Combine(home, ".gemini");
        Add(GroupClaude, "Claude Code", claude, SourceProfile.Agent, [], true, "розмови, пам'ять, скіли, налаштування");
        Add(GroupClaude, "Claude Code — налаштування", Path.Combine(home, ".claude.json"), SourceProfile.Documents, [], true,
            "MCP-сервери і проєкти; може містити ключі — у сховищі він зашифрований");
        Add(GroupClaude, "Правила агентів", Path.Combine(home, "AGENTS.md"), SourceProfile.Documents, [], true, "спільні правила для агентів");
        Add(GroupCodex, "Codex", codex, SourceProfile.Agent, [], true, "розмови, пам'ять, скіли, налаштування");
        Add(GroupOther, "Grok", grok, SourceProfile.Agent, ["/bin", "/downloads", "/bundled", "/vendor", "/installed-plugins", "/marketplace-cache", "/logs"], true, "розмови, пам'ять, скіли, налаштування");
        Add(GroupOther, "Gemini", gemini, SourceProfile.Agent, [], true, "Gemini / Antigravity: розмови, пам'ять, скіли");
        var shared = Path.Combine(home, ".agents");
        Add(GroupOther, "Скіли агентів", shared, SourceProfile.Agent, [], true, "спільні скіли Codex та інших агентів");
        var agentHomes = new[] { claude, codex, grok, gemini, shared };

        // ── Obsidian ── сховища з його власного списку
        foreach (var vault in ObsidianVaults(appData))
            Add(GroupObsidian, "Obsidian — " + System.IO.Path.GetFileName(vault), vault, SourceProfile.Documents, [], true, "сховище нотаток");

        // ── проєкти ── теки, які агенти самі запам'ятали як робочі. Від коротших до довших: батьківська тека йде першою,
        // і вкладені в неї проєкти автододавання вже бачить як покриті.
        var codexScratch = Normalize(Path.Combine(home, "Documents", "Codex"));
        var homeN = Normalize(home);
        var projects = ClaudeProjects(Path.Combine(home, ".claude.json")).Concat(CodexProjects(Path.Combine(codex, "config.toml")))
            .Select(Normalize).Where(p => p.Length > 0 && Path.IsPathFullyQualified(p))           // wsl:… та інше не з цього ПК
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p.Length).ToList();
        foreach (var raw in projects)
        {
            var p = RealCase(raw);
            if (IsSameOrInside(homeN, p)) continue;                                               // уся тека користувача, C:\Users чи корінь диска — забагато
            if (Path.GetPathRoot(p) is { } root && Normalize(root).Equals(p, StringComparison.OrdinalIgnoreCase)) continue;
            if (p.Contains(@"\.claude\worktrees\", StringComparison.OrdinalIgnoreCase)) continue; // копії гілок усередині проєкту
            if (agentHomes.Any(a => IsSameOrInside(p, a))) continue;
            bool scratch = IsSameOrInside(p, codexScratch);
            Add(GroupProjects, System.IO.Path.GetFileName(p), p, SourceProfile.Code, [], !scratch,
                scratch ? "тимчасова тека розмови Codex" : "без проміжних файлів збірки");
        }
        return list;
    }

    /// <summary>
    /// Автододавання: усе запропоноване (<see cref="SourceCandidate.Suggested"/>), чого ще немає в бекапі і чого людина
    /// не прибирала зі списку (<see cref="AutoDiscoverSetting.Ignored"/>), одразу дописується в <paramref name="s"/>.Sources.
    /// Повертає додане (порожньо — нічого нового). Вимкнено в налаштуваннях — нічого не робить.
    /// </summary>
    public static List<SourceSetting> AutoAdd(AppSettings s, string home, string appData)
    {
        if (!s.AutoDiscover.Enabled) return [];
        var ignored = s.AutoDiscover.Ignored.Select(Normalize).Where(p => p.Length > 0).ToList();
        var have = s.Sources.Select(x => Normalize(x.Path)).Where(p => p.Length > 0).ToList();
        var names = s.Sources.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<SourceSetting>();
        foreach (var c in Find(home, appData, have).Where(c => c.Suggested && !c.Covered).OrderBy(c => c.Path.Length))
        {
            if (ignored.Any(i => IsSameOrInside(c.Path, i))) continue;
            if (have.Any(h => IsSameOrInside(c.Path, h))) continue;   // уже покрито доданим у цьому ж проході
            var name = SafeName(c.Name);
            for (int k = 2; names.Contains(name); k++) name = $"{SafeName(c.Name)} ({k})";
            var src = new SourceSetting { Name = name, Path = c.Path, Profile = c.Profile, ExtraExcludes = [.. c.ExtraExcludes] };
            s.Sources.Add(src);
            names.Add(name);
            have.Add(c.Path);
            added.Add(src);
        }
        return added;
    }

    /// <summary>Назва теки у версіях: без / \ : * ? " &lt; &gt; |.</summary>
    public static string SafeName(string name)
    {
        foreach (var c in "/\\:*?\"<>|") name = name.Replace(c.ToString(), "");
        name = name.Trim();
        return name.Length == 0 ? "Тека" : name;
    }

    /// <summary>
    /// Шлях у тому регістрі, як він на диску (агенти пишуть «c:/users/…»): інакше назва в списку й тека у версіях
    /// виглядали б не так, як у Провіднику. Не вдалося — шлях як є.
    /// </summary>
    public static string RealCase(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return path;
            var cur = root.ToUpperInvariant();
            foreach (var part in path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.IndexOfAny(['*', '?']) >= 0) return path;
                var hit = Directory.EnumerateFileSystemEntries(cur, part).FirstOrDefault(e =>
                    System.IO.Path.GetFileName(e).Equals(part, StringComparison.OrdinalIgnoreCase));
                if (hit is null) return path;
                cur = hit;
            }
            return cur;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return path; }
    }

    /// <summary>Шляхи сховищ з %APPDATA%\obsidian\obsidian.json («vaults»: { id: { path } }).</summary>
    public static IEnumerable<string> ObsidianVaults(string appData)
    {
        var file = Path.Combine(appData, "obsidian", "obsidian.json");
        if (!File.Exists(file)) return [];
        using var doc = ReadJson(file);
        if (doc is null || !doc.RootElement.TryGetProperty("vaults", out var vaults) || vaults.ValueKind != JsonValueKind.Object) return [];
        return vaults.EnumerateObject()
            .Select(v => v.Value.ValueKind == JsonValueKind.Object && v.Value.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "")
            .Where(p => p.Length > 0).ToList();
    }

    /// <summary>Ключі «projects» у ~/.claude.json — теки, в яких відкривали Claude Code.</summary>
    public static IEnumerable<string> ClaudeProjects(string claudeJson)
    {
        if (!File.Exists(claudeJson)) return [];
        using var doc = ReadJson(claudeJson);
        if (doc is null || !doc.RootElement.TryGetProperty("projects", out var projects) || projects.ValueKind != JsonValueKind.Object) return [];
        return projects.EnumerateObject().Select(p => p.Name).ToList();
    }

    /// <summary>Розділи <c>[projects.'шлях']</c> або <c>[projects."шлях"]</c> у ~/.codex/config.toml.</summary>
    public static IEnumerable<string> CodexProjects(string configToml)
    {
        if (!File.Exists(configToml)) return [];
        var result = new List<string>();
        foreach (var line in File.ReadLines(configToml))
        {
            var m = CodexProjectLine().Match(line.Trim());
            if (!m.Success) continue;
            result.Add(m.Groups["lit"].Success ? m.Groups["lit"].Value : m.Groups["basic"].Value.Replace(@"\\", @"\").Replace("\\\"", "\""));
        }
        return result;
    }

    [GeneratedRegex("""^\[projects\.(?:'(?<lit>[^']*)'|"(?<basic>(?:[^"\\]|\\.)*)")\]$""")]
    private static partial Regex CodexProjectLine();

    /// <summary>
    /// Конфіг агента, який не читається, — не привід ламати пошук: пропускаємо ЦЕЙ файл і кажемо про це в журнал програми.
    /// </summary>
    private static JsonDocument? ReadJson(string file)
    {
        try { return JsonDocument.Parse(File.ReadAllBytes(file), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Unreadable.Add($"{file}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Файли, які не вдалося прочитати під час останнього пошуку (показуються людині, а не ковтаються).</summary>
    public static readonly List<string> Unreadable = [];

    private static string Normalize(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return "";
        p = p.Trim().Replace('/', '\\');
        if (p.Length >= 2 && p[1] == ':') p = char.ToUpperInvariant(p[0]) + p[1..];
        p = p.TrimEnd('\\');
        return p.Length == 2 && p[1] == ':' ? p + "\\" : p;
    }

    private static bool IsSameOrInside(string path, string root)
    {
        if (path.Equals(root, StringComparison.OrdinalIgnoreCase)) return true;
        var r = root.EndsWith('\\') ? root : root + "\\";
        return path.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    private static string Join(string a, string b) => a.Length == 0 ? b : a + "; " + b;
}
