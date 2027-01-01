using System.Diagnostics;
using Skhovok.Core.Backup;
using Skhovok.Core.Crypto;
using Skhovok.Core.Git;
using Skhovok.Core.Repo;
using Skhovok.Core.Restore;
using Skhovok.Core.Settings;
using Skhovok.Core.Storage;

namespace Skhovok.Checks;

/// <summary>Режим «є на GitHub — лише посилання». «GitHub» тут — локальний bare-репозиторій поруч із тестовою текою.</summary>
public static class GitLinkChecks
{
    static readonly Argon2Settings FastArgon = new(8 * 1024, 1, 1, Primitives.Random(32));

    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("GitHub: адреси розпізнаються, токен з адреси зникає", Urls);
        yield return ("GitHub: проєкт зберігається посиланням і збирається назад таким самим (гілки, stash, теги, зміни, staged, CRLF)", RoundTrip);
        yield return ("GitHub: опублікований проєкт без змін — без комітів у копії; другий бекап нічого нового не заливає", Published);
        yield return ("GitHub: сумнів (адреса, мережа, LFS, злиття, MM, підмодуль, неповний клон) — проєкт цілком", Doubts);
        yield return ("GitHub: те, що локально «origin/…», але вже не на сервері, вважається неопублікованим", StaleRemoteRefs);
        yield return ("GitHub: інший ПК пішов далі, тут ще не отримували — все одно посилання, свої коміти в копії", BehindOther);
        yield return ("GitHub: вкладений worktree — власне посилання, його коміти не губляться", Worktree);
        yield return ("GitHub: без галочки джерело зберігається, як і раніше, з .git", Off);
        yield return ("GitHub: збирання без репозиторію на сервері нічого не псує; переписана історія — відмова", AssembleFails);
        yield return ("GitHub: сторож — перехід на посилання не тривога, масова зміна файлів — тривога", Guard);
    }

    sealed class Lab : IDisposable
    {
        public readonly string Root = Path.Combine(AppContext.BaseDirectory, "gitlab-" + Guid.NewGuid().ToString("N")[..8]);
        public string Source => Path.Combine(Root, "джерело");
        public string Project => Path.Combine(Source, "робота", "проєкт");
        public string Hub => Path.Combine(Root, "hub.git");
        public string Out => Path.Combine(Root, "out");
        public readonly Repository Repo;
        public readonly SourceSetting Setting;
        public IReadOnlyList<GitLinkOutcome> Links = [];

        public Lab()
        {
            if (!HasGit()) throw new SkipException("Git не встановлено");
            Directory.CreateDirectory(Source);
            (Repo, _) = Repository.Create(new FolderStorage(Path.Combine(Root, "сховище")), "тестовий-пароль-1", FastArgon);
            Setting = new SourceSetting { Name = "Код", Path = Source, Profile = SourceProfile.Code, GitHubLinks = true };
        }

        /// <summary>Проєкт із двома комітами, обидва «на GitHub».</summary>
        public Lab Seed()
        {
            G(Root, "init", "-q", "--bare", "-b", "main", Hub);
            Directory.CreateDirectory(Project);
            G(Project, "init", "-q", "-b", "main");
            Ident(Project);
            Put("a.txt", "один\n");
            Put("src/b.cs", "class B {}\r\n");
            Put("src/c.cs", "class C {}\n");
            Put("del.txt", "зникне\n");
            Put("bin/tool.txt", "у bin, але в git\n");
            Put(".gitignore", "obj/\n.env\n*.db\n");
            G(Project, "add", "-A", "-f");
            G(Project, "commit", "-q", "-m", "перший");
            Put("a.txt", "два\n");
            G(Project, "commit", "-q", "-am", "другий");
            G(Project, "remote", "add", "origin", Hub);
            G(Project, "push", "-q", "-u", "origin", "main");
            Age(Project);
            return this;
        }

        public void Ident(string dir)
        {
            foreach (var (k, v) in new[] { ("user.name", "Олена"), ("user.email", "olena@example.com"), ("core.autocrlf", "true"), ("core.safecrlf", "false"), ("commit.gpgsign", "false") })
                G(dir, "config", k, v);
        }

        public void Put(string rel, string text, string? dir = null)
        {
            var p = Path.Combine(dir ?? Project, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, text);
        }

        /// <summary>
        /// Файли «старші за бекап»: щойно змінені в посилання не йдуть навмисно. Кожен виклик дає іншу секунду: git порівнює
        /// час із точністю до секунди і не помітив би підробленого часу, якщо збіглася ще й довжина (так падав CI).
        /// </summary>
        public static void Age(string dir)
        {
            var time = DateTime.UtcNow.AddHours(-1).AddSeconds(2 * ++_aged);
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Where(f => !f.Contains(@"\.git\")))
                if (File.GetLastWriteTimeUtc(f) > DateTime.UtcNow.AddMinutes(-30)) File.SetLastWriteTimeUtc(f, time);
        }
        private static int _aged;

        public Snapshot Backup()
        {
            var progress = new BackupProgress();
            var engine = new BackupEngine(Repo, FileCache.InMemory(), progress) { IsGitHub = u => u.Replace('\\', '/').Equals(Hub.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase) };
            var s = engine.Run([Setting]);
            Links = engine.GitLinks;
            Assert.True(!progress.Log.Any(l => l.Contains("Не вдалося прибрати")), "тимчасову теку з комітами прибрано: " + string.Join("; ", progress.Log));
            Assert.Equal(0, s.Errors.Count, "бекап без помилок: " + string.Join("; ", s.Errors.Select(e => e.Path + " " + e.Message)));
            return Snapshot.Load(Repo, s.Name);
        }

        public string Restore(Snapshot s)
        {
            if (Directory.Exists(Out)) Kill(Out);
            Assert.True(new RestoreEngine(Repo, new BackupProgress()).Run(s, Out).Ok, "відновлення без помилок");
            return Path.Combine(Out, "Код", "робота", "проєкт");
        }

        public AssembleResult Assemble(string dir) => GitAssembler.Assemble(dir, accept: _ => true);

        public void Dispose() { Kill(Root); }
        static void Kill(string dir)
        {
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories)) if (f.IsReadOnly) f.IsReadOnly = false;
            Directory.Delete(dir, true);
        }
    }

    static bool HasGit()
    {
        try { G(AppContext.BaseDirectory, "--version"); return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    static string G(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = new System.Text.UTF8Encoding(false) };
        foreach (var a in (string[])["-c", "core.quotepath=false", "-c", "protocol.file.allow=always", .. args]) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 ? o : throw new Exception($"git {string.Join(' ', args)}: {err.Result}");
    }

    /// <summary>Усе, чим проєкт видно людині: стан, гілки, stash, історія, вміст кожного файлу поза .git.</summary>
    static string Portrait(string dir)
    {
        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/'))
            .Where(f => !f.StartsWith(".git/")).Order(StringComparer.Ordinal).Select(f => f + " " + Convert.ToHexString(File.ReadAllBytes(Path.Combine(dir, f))));
        return string.Join("\n---\n", G(dir, "status", "--porcelain=v2", "--branch", "--ignored"), G(dir, "for-each-ref", "refs/heads", "refs/tags", "--format=%(refname) %(objectname) %(upstream)"),
            G(dir, "stash", "list", "--format=%H %gs"), G(dir, "log", "--all", "--format=%H %s", "--topo-order", "--exclude=refs/remotes/*"), string.Join("\n", files));
    }

    static void Urls()
    {
        foreach (var u in new[] { "https://github.com/olena/proj.git", "https://github.com/olena/proj", "https://x-token:abc@github.com/olena/proj.git", "git@github.com:olena/proj.git", "ssh://git@github.com/olena/proj.git", "ssh://git@ssh.github.com:443/olena/proj.git" })
            Assert.True(GitHubUrl.IsGitHub(u), u + " — GitHub");
        foreach (var u in new[] { "https://gitlab.com/olena/proj.git", "https://github.com.evil.example/olena/proj", "https://evil.example/github.com/olena/proj", "C:/repos/proj.git", "", "https://github.com/olena", "ext::sh -c x github.com/a/b" })
            Assert.True(!GitHubUrl.IsGitHub(u), u + " — не GitHub");
        Assert.Equal("https://github.com/olena/proj.git", GitHubUrl.Clean("https://olena:ghp_secret@github.com/olena/proj.git"), "без токена");
        Assert.Equal("fatal: 'https://github.com/o/p/' not found", GitHubUrl.HideSecrets("fatal: 'https://ghp_secret@github.com/o/p/' not found"), "токен не йде в журнал");
        Assert.True(!GitProject.Portable("http.https://github.com/.extraheader") && !GitProject.Portable("core.sshcommand") && !GitProject.Portable("core.fsmonitor")
                    && !GitProject.Portable("remote.origin.uploadpack") && GitProject.Portable("remote.origin.url") && GitProject.Portable("branch.main.merge"), "у копію — лише безпечні налаштування");
    }

    static void RoundTrip()
    {
        using var lab = new Lab().Seed();
        var p = lab.Project;
        // Неопубліковане: коміт у main, гілка, тег, два stash (один із невідстежуваним файлом).
        lab.Put("local.txt", "коміт поза GitHub\n"); G(p, "add", "local.txt"); G(p, "commit", "-q", "-m", "локальний");
        G(p, "branch", "ідея"); G(p, "tag", "-a", "v1", "-m", "мій тег");
        G(p, "checkout", "-q", "ідея"); lab.Put("idea.txt", "ідея\n"); G(p, "add", "-A"); G(p, "commit", "-q", "-m", "ідея"); G(p, "checkout", "-q", "main");
        lab.Put("a.txt", "для stash 1\n"); G(p, "stash", "push", "-q", "-m", "перший stash");
        lab.Put("новий.txt", "stash -u\n"); G(p, "stash", "push", "-q", "-u", "-m", "другий stash");
        // Незакомічене: змінений файл, змінений у bin/, видалений, staged, staged-видалений, невідстежувані, ігноровані.
        lab.Put("a.txt", "незакомічена зміна\n");
        lab.Put("bin/tool.txt", "змінено в bin\n");
        lab.Put("bin/сміття.dll", "збірка");
        lab.Put("obj/x.obj", "збірка");
        File.Delete(Path.Combine(p, "del.txt"));
        lab.Put("staged.txt", "у staged\n"); G(p, "add", "staged.txt");
        lab.Put("src/нотатка.md", "не в git\n");
        lab.Put(".env", "SECRET=1\n"); lab.Put("дані.db", "база");
        lab.Put("../сусід.txt", "поза проєктом\n");
        File.WriteAllText(Path.Combine(p, ".git", "hooks", "pre-commit"), "#!/bin/sh\nexit 0\n");
        Lab.Age(lab.Source);

        var snap = lab.Backup();
        var link = lab.Links.Single();
        Assert.True(link.Linked, "посилання: " + link.Project.Reason);
        var paths = snap.Entries.Select(e => e.Path).ToHashSet();
        const string at = "Код/робота/проєкт/";
        Assert.True(!paths.Any(x => x.StartsWith(at + ".git/") || x == at + ".git"), "історії .git у версії немає");
        Assert.True(!paths.Contains(at + "src/b.cs") && !paths.Contains(at + "src/c.cs") && !paths.Contains(at + "local.txt"), "незмінених файлів немає");
        foreach (var need in new[] { "a.txt", "bin/tool.txt", "staged.txt", "src/нотатка.md", ".env", "дані.db", "_skhovok-git/project.json", "_skhovok-git/commits.pack", "_skhovok-git/ЯК ЗІБРАТИ.txt", "_skhovok-git/hooks/pre-commit" })
            Assert.True(paths.Contains(at + need), need + " є у версії");
        Assert.True(!paths.Contains(at + "bin/сміття.dll") && !paths.Contains(at + "obj/x.obj"), "зібране, як і раніше, пропущено");
        // 2 звичайні, 2 stash, невідстежуване і index-коміт кожного stash (в одну секунду вони виходять однакові).
        Assert.True(link.Project.Link!.UnpublishedCommits is 6 or 7, "комітів поза GitHub: " + link.Project.Link.UnpublishedCommits);

        // Те саме, що було, крім пропущеного сміття збірки.
        File.Delete(Path.Combine(p, "bin", "сміття.dll")); Directory.Delete(Path.Combine(p, "obj"), true);
        var back = lab.Restore(snap);
        Assert.Equal(back, GitAssembler.Find(lab.Out).Single(), "проєкт знайдено у відновленій теці");
        var r = lab.Assemble(back);
        Assert.True(r.Error is null, "зібрано: " + r.Error);
        Assert.Equal(Portrait(p), Portrait(back), "зібраний проєкт такий самий");
        Assert.True(!Directory.Exists(Path.Combine(back, GitLink.Folder)) && File.Exists(Path.Combine(back, ".git", "hooks", "pre-commit")), "службову теку прибрано, хук на місці");
        G(back, "fsck", "--full", "--strict");
        Assert.Equal(G(p, "config", "user.email"), G(back, "config", "user.email"), "автор");
        Assert.True(lab.Assemble(back).Error is not null, "вдруге — відмова, а не перезапис");
    }

    static void Published()
    {
        using var lab = new Lab().Seed();
        var one = lab.Backup();
        Assert.True(!one.Entries.Any(e => e.Path.EndsWith(GitLink.PackName)), "усе на GitHub — пакета немає");
        var two = lab.Backup();
        Assert.Equal(0L, two.NewBytes, "другий бекап без нових даних");
        var back = lab.Restore(two);
        Assert.True(lab.Assemble(back).Error is null, "зібрано");
        Assert.Equal(Portrait(lab.Project), Portrait(back), "такий самий");

        // Коміт поза GitHub: пакет щоразу однаковий.
        lab.Put("x.txt", "x\n"); G(lab.Project, "add", "-A"); G(lab.Project, "commit", "-q", "-m", "x"); Lab.Age(lab.Project);
        lab.Backup();
        Assert.Equal(0L, lab.Backup().NewBytes, "незмінений пакет удруге не заливається");
    }

    static void Doubts()
    {
        using var lab = new Lab().Seed();
        var p = lab.Project;
        void Whole(string what, string reason)
        {
            Lab.Age(p);
            var s = lab.Backup();
            Assert.True(lab.Links.Count == 1 && !lab.Links[0].Linked && lab.Links[0].Project.Reason.Contains(reason), $"{what}: «{lab.Links[0].Project.Reason}»");
            var paths = s.Entries.Select(e => e.Path).ToHashSet();
            Assert.True(paths.Contains("Код/робота/проєкт/.git/HEAD") && paths.Contains("Код/робота/проєкт/src/b.cs") && !paths.Any(x => x.Contains(GitLink.Folder)), what + ": збережено цілком");
        }
        G(p, "remote", "set-url", "origin", "https://gitlab.com/olena/proj.git"); Whole("інша адреса", "немає адреси");
        G(p, "remote", "set-url", "origin", lab.Hub);
        Directory.Move(lab.Hub, lab.Hub + "-нема"); Whole("сервер недоступний", "ls-remote"); Directory.Move(lab.Hub + "-нема", lab.Hub);
        lab.Put(".gitattributes", "*.bin filter=lfs\n"); lab.Put("великий.bin", "x"); G(p, "-c", "filter.lfs.required=false", "-c", "filter.lfs.clean=cat", "add", "-A"); Whole("LFS", "перетворення");
        G(p, "reset", "-q", "--hard");
        G(p, "config", "filter.x.clean", "cat"); Whole("власний фільтр", "фільтри"); G(p, "config", "--remove-section", "filter.x");
        lab.Put("a.txt", "staged\n"); G(p, "add", "a.txt"); lab.Put("a.txt", "і ще раз\n"); Whole("staged і змінений", "staged"); G(p, "reset", "-q", "--hard");
        G(p, "checkout", "-q", "-b", "інша", "HEAD~1"); lab.Put("a.txt", "конфлікт\n"); G(p, "commit", "-q", "-am", "конфлікт");
        try { G(p, "merge", "main"); } catch (Exception) { /* конфлікт і потрібен */ }
        Whole("злиття", "злиття"); G(p, "merge", "--abort"); G(p, "checkout", "-q", "main"); G(p, "branch", "-q", "-D", "інша");
        G(p, "update-index", "--add", "--cacheinfo", "160000," + G(p, "rev-parse", "HEAD").Trim() + ",sub"); Whole("підмодуль", "підмодулі"); G(p, "reset", "-q", "--hard");

        // Неповний клон: опублікований — посилання, з власними комітами — цілком.
        Directory.Move(p, Path.Combine(lab.Root, "відкладено"));
        G(lab.Root, "clone", "-q", "--depth", "1", new Uri(lab.Hub).AbsoluteUri, p); lab.Ident(p); G(p, "remote", "set-url", "origin", lab.Hub); Lab.Age(p);
        lab.Backup(); Assert.True(lab.Links[0].Linked, "неповний клон без своїх комітів: " + lab.Links[0].Project.Reason);
        lab.Put("своє.txt", "1"); G(p, "add", "-A"); G(p, "commit", "-q", "-m", "своє"); Whole("неповний клон із комітом", "неповний клон");
    }

    static void StaleRemoteRefs()
    {
        using var lab = new Lab().Seed();
        var p = lab.Project;
        G(p, "checkout", "-q", "-b", "гілка"); lab.Put("г.txt", "г\n"); G(p, "add", "-A"); G(p, "commit", "-q", "-m", "гілка");
        G(p, "push", "-q", "-u", "origin", "гілка"); G(p, "checkout", "-q", "main");
        G(lab.Hub, "update-ref", "-d", "refs/heads/гілка"); // хтось видалив гілку на GitHub, тут про це не знають
        Lab.Age(p);
        var s = lab.Backup();
        Assert.Equal(1, lab.Links.Single().Project.Link!.UnpublishedCommits, "коміт видаленої на сервері гілки — у копії");
        var back = lab.Restore(s);
        Assert.True(lab.Assemble(back).Error is null, "зібрано");
        Assert.Equal(G(p, "rev-parse", "гілка"), G(back, "rev-parse", "гілка"), "гілка на місці");
    }

    static void BehindOther()
    {
        using var lab = new Lab().Seed();
        var p = lab.Project;
        var other = Path.Combine(lab.Root, "інший-пк");
        G(lab.Root, "clone", "-q", lab.Hub, other); lab.Ident(other);
        lab.Put("з-іншого.txt", "1", other); G(other, "add", "-A"); G(other, "commit", "-q", "-m", "з іншого ПК"); G(other, "push", "-q");
        var before = G(p, "count-objects", "-v");
        lab.Backup();
        Assert.True(lab.Links.Single() is { Linked: true } l && l.Project.Link is { UnpublishedCommits: 0, HasPack: false }, "лише відстали: " + lab.Links[0].Project.Reason);
        Assert.Equal(before, G(p, "count-objects", "-v"), "у проєкт нічого не довантажено");

        lab.Put("своє.txt", "1"); G(p, "add", "-A"); G(p, "commit", "-q", "-m", "своє"); Lab.Age(p);
        var s = lab.Backup();
        Assert.Equal(1, lab.Links.Single().Project.Link?.UnpublishedCommits, "розійшлися: один свій коміт. " + lab.Links[0].Project.Reason);
        var back = lab.Restore(s);
        Assert.True(lab.Assemble(back).Error is null, "зібрано");
        Assert.Equal(G(p, "log", "--format=%H %s"), G(back, "log", "--format=%H %s"), "історія гілки");
        Assert.True(!File.Exists(Path.Combine(back, "з-іншого.txt")), "чуже новіше в теку не потрапило");
    }

    static void Worktree()
    {
        using var lab = new Lab().Seed();
        var p = lab.Project;
        var wt = Path.Combine(p, ".worktrees", "друга");
        G(p, "worktree", "add", "-q", "-b", "друга", wt);
        lab.Put("w.txt", "w\n", wt); G(wt, "add", "-A"); G(wt, "commit", "-q", "-m", "у worktree");
        lab.Put("w.txt", "w2\n", wt);
        Lab.Age(p);
        var s = lab.Backup();
        Assert.Equal(2, lab.Links.Count(l => l.Linked), "два посилання: " + string.Join("; ", lab.Links.Select(l => l.Project.Reason)));
        var back = lab.Restore(s);
        var found = GitAssembler.Find(lab.Out);
        Assert.Equal(2, found.Count, "обидва знайдено");
        foreach (var d in found) Assert.True(lab.Assemble(d).Error is null, "зібрано " + d);
        var w = Path.Combine(back, ".worktrees", "друга");
        Assert.Equal("w2\n", File.ReadAllText(Path.Combine(w, "w.txt")), "зміна у worktree");
        Assert.Equal(G(wt, "rev-parse", "HEAD"), G(w, "rev-parse", "HEAD"), "коміт worktree");
        Assert.Equal("друга", G(w, "branch", "--show-current").Trim(), "гілка worktree");
    }

    static void Off()
    {
        using var lab = new Lab().Seed();
        lab.Setting.GitHubLinks = false;
        var s = lab.Backup();
        Assert.Equal(0, lab.Links.Count, "git не чіпали");
        Assert.True(s.Entries.Any(e => e.Path == "Код/робота/проєкт/.git/HEAD") && s.Entries.Any(e => e.Path == "Код/робота/проєкт/src/b.cs"), "усе на місці");
    }

    static void AssembleFails()
    {
        using var lab = new Lab().Seed();
        var p = lab.Project;
        lab.Put("a.txt", "зміна\n"); Lab.Age(p);
        var s = lab.Backup();
        var back = lab.Restore(s);
        string Files() => string.Join("\n", Directory.EnumerateFileSystemEntries(back, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
        var before = Files();

        Assert.True(GitAssembler.Assemble(back).Error!.Contains("не з GitHub"), "чужа адреса в копії — не завантажується");
        Directory.Move(lab.Hub, lab.Hub + "-нема");
        Assert.True(lab.Assemble(back).Error is not null, "сервера немає — помилка");
        Assert.Equal(before, Files(), "тека така, як була");

        // На «GitHub» тепер зовсім інша історія.
        G(lab.Root, "init", "-q", "--bare", "-b", "main", lab.Hub);
        var other = Path.Combine(lab.Root, "інший"); Directory.CreateDirectory(other); G(other, "init", "-q", "-b", "main"); lab.Ident(other);
        lab.Put("z.txt", "z", other); G(other, "add", "-A"); G(other, "commit", "-q", "-m", "z"); G(other, "push", "-q", lab.Hub, "main");
        var r = lab.Assemble(back);
        Assert.True(r.Error?.Contains("немає частини історії") == true, "переписана історія: " + r.Error);
        Assert.Equal(before, Files(), "тека така, як була, і після цього");

        // Сервер повернувся — та сама тека збирається.
        foreach (var f in new DirectoryInfo(lab.Hub).EnumerateFiles("*", SearchOption.AllDirectories)) f.IsReadOnly = false;
        Directory.Delete(lab.Hub, true); Directory.Move(lab.Hub + "-нема", lab.Hub);
        Assert.True(lab.Assemble(back).Error is null, "друга спроба вдала");
        Assert.Equal(Portrait(p), Portrait(back), "такий самий");
    }

    static void Guard()
    {
        using var lab = new Lab().Seed();
        var p = lab.Project;
        for (int i = 0; i < 80; i++) lab.Put($"src/f{i}.cs", $"class F{i} {{}}\n");
        G(p, "add", "-A"); G(p, "commit", "-q", "-m", "багато"); G(p, "push", "-q"); Lab.Age(p);
        var set = new GuardSetting();
        List<SourceSetting> sources = [lab.Setting];
        lab.Setting.GitHubLinks = false; var whole = lab.Backup();
        lab.Setting.GitHubLinks = true; var linked = lab.Backup();
        var r = ChangeGuard.Evaluate(whole, linked, set, sources, lab.Links);
        Assert.True(!r.Suspicious && r.Removed == 0, $"перехід на посилання: зниклих {r.Removed}, змінених {r.Changed}");
        Assert.True(ChangeGuard.Evaluate(whole, linked, set).Suspicious, "без пояснення це було б тривогою — перевірка не порожня");

        // «Шифрувальник» змінив усі файли, git лишився цілим.
        foreach (var f in Directory.EnumerateFiles(Path.Combine(p, "src"))) File.WriteAllText(f, "зашифровано " + f);
        Lab.Age(p);
        var hit = lab.Backup();
        r = ChangeGuard.Evaluate(linked, hit, set, sources, lab.Links);
        Assert.True(r.Suspicious && r.Changed >= 80, $"масова зміна в проєкті-посиланні: змінених {r.Changed} із {r.Compared}");
        // Дістався й до .git: git проєкту вже не читає.
        File.WriteAllText(Path.Combine(p, ".git", "HEAD"), "зашифровано");
        var broken = lab.Backup();
        r = ChangeGuard.Evaluate(linked, broken, set, sources, lab.Links);
        Assert.True(!lab.Links[0].Linked && r.Suspicious, $"пошкоджений .git: «{lab.Links[0].Project.Reason}», змінених {r.Changed} із {r.Compared}");

        // Новий виняток — не масове видалення; те саме зникнення без винятку — видалення.
        lab.Setting.GitHubLinks = false; lab.Setting.ExtraExcludes = ["src"];
        var cut = lab.Backup();
        Assert.Equal(0, ChangeGuard.Evaluate(whole, cut, new GuardSetting(), sources, lab.Links).Removed, "виняток — не зникнення");
        lab.Setting.ExtraExcludes = [];
        Assert.True(ChangeGuard.Evaluate(whole, cut, new GuardSetting(), sources, lab.Links).Removed >= 80, "без винятку — зникнення");
    }
}
