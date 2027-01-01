using System.Text.Json;
using Skhovok.Core.Settings;

namespace Skhovok.Checks;

/// <summary>
/// Автопошук тек: агенти (Claude Code, Codex), їхні проєкти й сховища Obsidian — одразу у «Що зберігати».
/// Усе на вигаданій домашній теці: справжні ~/.claude, ~/.codex і Obsidian перевірка не читає.
/// </summary>
public static class DiscoveryChecks
{
    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Автопошук: агенти, проєкти й Obsidian додаються одразу, зайве — ні", AutoAddFindsWhatMatters);
        yield return ("Автопошук: прибране людиною не повертається; вимкнено — нічого не додає", AutoAddRespectsIgnoredAndOff);
    }

    sealed class FakeHome : IDisposable
    {
        public readonly string Root, Home, AppData, ProjA, ProjB, Vault;

        public FakeHome()
        {
            // Без коротких імен 8.3 (як у %TEMP%): справжня домівка теж повна, і порівняння шляхів мусить це враховувати.
            Root = Path.Combine(AppContext.BaseDirectory, "discovery-" + Guid.NewGuid().ToString("N")[..8]);
            Home = Path.Combine(Root, "Користувач");
            AppData = Path.Combine(Home, "AppData", "Roaming");
            ProjA = Path.Combine(Root, "Робота", "ПроєктА");
            ProjB = Path.Combine(Root, "Код", "bravo");
            Vault = Path.Combine(Root, "Нотатки", "Мій мозок");
            foreach (var d in new[] { Path.Combine(Home, ".claude", "projects"), Path.Combine(Home, ".claude", "worktrees", "гілка"),
                                      Path.Combine(Home, ".codex"), Path.Combine(Home, ".grok"), Path.Combine(Home, ".agents", "skills"),
                                      Path.Combine(Home, "Documents", "Codex", "2026-12-04", "розмова"),
                                      Path.Combine(ProjA, "src"), ProjB, Vault, Path.Combine(AppData, "obsidian") })
                Directory.CreateDirectory(d);

            // Claude Code пише шляхи як заманеться: малими літерами, з «/». Вкладений проєкт, сама домівка, гілка-копія,
            // теки, якої вже немає, і шлях WSL — не мають з'явитися окремо.
            var lowerA = ProjA.ToLowerInvariant().Replace('\\', '/');
            var claudeJson = new Dictionary<string, object>
            {
                ["projects"] = new Dictionary<string, object>
                {
                    [lowerA] = new { },
                    [lowerA + "/src"] = new { },
                    [Home] = new { },
                    [Path.Combine(Home, ".claude", "worktrees", "гілка")] = new { },
                    [Path.Combine(Root, "немає-такої")] = new { },
                    ["wsl:/home/user/proj"] = new { },
                },
            };
            File.WriteAllText(Path.Combine(Home, ".claude.json"), JsonSerializer.Serialize(claudeJson));
            File.WriteAllLines(Path.Combine(Home, ".codex", "config.toml"),
            [
                "model = \"x\"",
                $"[projects.'{ProjB}']",
                "trust_level = \"trusted\"",
                $"[projects.\"{Path.Combine(Home, "Documents", "Codex", "2026-12-04", "розмова").Replace("\\", "\\\\")}\"]",
                "trust_level = \"trusted\"",
            ]);
            File.WriteAllText(Path.Combine(AppData, "obsidian", "obsidian.json"),
                JsonSerializer.Serialize(new { vaults = new Dictionary<string, object> { ["abc"] = new { path = Vault, ts = 1 } } }));
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException ex) { Console.WriteLine("      (не вдалося прибрати тимчасову теку: " + ex.Message + ")"); }
        }
    }

    static void AutoAddFindsWhatMatters()
    {
        using var h = new FakeHome();
        var s = new AppSettings();
        s.Sources.Add(new SourceSetting { Name = "Codex", Path = Path.Combine(h.Root, "інший-codex") }); // назва зайнята
        var added = AgentDiscovery.AutoAdd(s, h.Home, h.AppData);
        Assert.True(AgentDiscovery.Unreadable.Count == 0, "усі конфіги прочитано: " + string.Join("; ", AgentDiscovery.Unreadable));

        var byPath = added.ToDictionary(a => a.Path, StringComparer.OrdinalIgnoreCase);
        string[] expected = [Path.Combine(h.Home, ".claude"), Path.Combine(h.Home, ".claude.json"), Path.Combine(h.Home, ".codex"), Path.Combine(h.Home, ".grok"), Path.Combine(h.Home, ".agents"), h.ProjA, h.ProjB, h.Vault];
        foreach (var e in expected) Assert.True(byPath.ContainsKey(e), "додано " + e);
        Assert.Equal(expected.Length, added.Count, "додано рівно потрібне: " + string.Join(" | ", added.Select(a => a.Path)));

        Assert.Equal(h.ProjA, byPath[h.ProjA].Path, "шлях у регістрі, як на диску (а не як записав агент)");
        Assert.Equal("ПроєктА", byPath[h.ProjA].Name, "назва — ім'я теки");
        Assert.Equal(SourceProfile.Code, byPath[h.ProjA].Profile, "проєкт — профіль «Код»");
        Assert.Equal(SourceProfile.Agent, byPath[Path.Combine(h.Home, ".claude")].Profile, "тека агента — профіль «Агент»");
        var grok = Exclusions.For(byPath[Path.Combine(h.Home, ".grok")]);
        Assert.True(grok.IsExcluded("bin", "bin") && grok.IsExcluded("downloads", "downloads") && !grok.IsExcluded("skills/x/bin", "bin") && !grok.IsExcluded("memory", "memory"),
            "Grok: програма й завантаження — ні, пам'ять і скіли (з їхніми bin) — так");
        Assert.Equal("Codex (2)", byPath[Path.Combine(h.Home, ".codex")].Name, "зайнята назва отримує номер");
        Assert.Equal("Obsidian — Мій мозок", byPath[h.Vault].Name, "сховище Obsidian");
        Assert.True(s.Sources.Count == 1 + added.Count, "додане записано в налаштування");

        Assert.Equal(0, AgentDiscovery.AutoAdd(s, h.Home, h.AppData).Count, "повторний пошук нічого нового не додає");
    }

    static void AutoAddRespectsIgnoredAndOff()
    {
        using var h = new FakeHome();
        var s = new AppSettings();
        s.AutoDiscover.Enabled = false;
        Assert.Equal(0, AgentDiscovery.AutoAdd(s, h.Home, h.AppData).Count, "вимкнено — нічого");
        Assert.Equal(0, s.Sources.Count, "вимкнено — список не змінено");

        s.AutoDiscover.Enabled = true;
        // Людина прибрала проєкт (шлях — як був у списку) і весь Obsidian-корінь.
        s.AutoDiscover.Ignored.Add(h.ProjB);
        s.AutoDiscover.Ignored.Add(Path.Combine(h.Root, "Нотатки"));
        var added = AgentDiscovery.AutoAdd(s, h.Home, h.AppData);
        Assert.True(!added.Any(a => a.Path.Equals(h.ProjB, StringComparison.OrdinalIgnoreCase)), "прибраний проєкт не повертається");
        Assert.True(!added.Any(a => a.Path.Equals(h.Vault, StringComparison.OrdinalIgnoreCase)), "вкладене в прибране — теж ні");
        Assert.True(added.Any(a => a.Path.Equals(h.ProjA, StringComparison.OrdinalIgnoreCase)), "решта додається");
    }
}
