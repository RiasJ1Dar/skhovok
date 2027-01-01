using System.Text;

namespace Skhovok.Core.Git;

/// <summary>
/// Чи можна замість проєкту зберегти посилання на GitHub. <see cref="Link"/> is null — ні, брати цілком; причина — у <see cref="Reason"/>.
/// </summary>
public sealed class GitProject
{
    public GitLink? Link { get; private init; }
    public string Reason { get; private init; } = "";
    /// <summary>Не склалося через сам проєкт на диску (git його не читає), а не через мережу чи правила. Так виглядає і робота шифрувальника.</summary>
    public bool Damaged { get; private init; }
    /// <summary>Файли, точно такі самі, як у HEAD: їх дасть GitHub (або <see cref="GitLink.PackName"/>). Шляхи від теки проєкту через «/».</summary>
    public HashSet<string> Clean { get; private init; } = [];
    /// <summary>Коли почали дивитися: файл, змінений пізніше, вже може бути не таким, як у <see cref="Clean"/>.</summary>
    public DateTime StartedUtc { get; private init; }
    /// <summary>Файли проєкту, змінені проти HEAD.</summary>
    public HashSet<string> Modified { get; private init; } = [];
    /// <summary>Тимчасовий файл з комітами поза GitHub; null — таких немає.</summary>
    public string? PackFile { get; private init; }
    public string? HooksDir { get; private init; }

    static GitProject Whole(string reason, bool damaged = false) => new() { Reason = reason, Damaged = damaged };

    /// <summary>Сумнів, через який проєкт зберігається цілком.</summary>
    sealed class Doubt(string reason) : Exception(reason);

    /// <summary>
    /// Лише читає: у самому проєкті нічого не змінюється. «Є на GitHub» — те, що GitHub відповів щойно; локальним refs/remotes
    /// віри немає. Будь-який сумнів (немає мережі, доступу, підмодулі, LFS, незавершене злиття…) — зберігати цілком.
    /// </summary>
    /// <param name="temp">Тека для тимчасових файлів (її прибирає той, хто викликав).</param>
    /// <param name="accept">Які адреси вважати GitHub.</param>
    public static GitProject Analyze(string dir, string temp, Func<string, bool> accept, CancellationToken ct = default)
    {
        if (!GitRunner.Available) return Whole("Git не встановлено на цьому ПК");
        if (Directory.Exists(Path.Combine(dir, GitLink.Folder))) return Whole($"у теці вже є {GitLink.Folder}");
        bool network = false; // питаємо GitHub: збій тут — не ознака пошкодження проєкту
        try { return Read(dir, temp, accept, on => network = on, ct); }
        catch (Doubt ex) { return Whole(ex.Message); }
        catch (GitException ex) { return Whole(ex.Message, damaged: !network); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Whole(ex.Message); }
    }

    static GitProject Read(string dir, string temp, Func<string, bool> accept, Action<bool> network, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var git = new GitRunner(dir);
        // Пошкоджений .git git мовчки минає і бере репозиторій теки вище — а це вже інший проєкт.
        if (git.Text(["rev-parse", "--show-prefix"], ct: ct).Trim().Length > 0) throw new GitException("git не читає .git цього проєкту (пошкоджено?)");
        var dirs = git.Lines(["rev-parse", "--path-format=absolute", "--git-dir", "--git-common-dir", "--is-shallow-repository"], ct: ct);
        if (dirs.Length != 3) throw new GitException("git rev-parse: неочікувана відповідь");
        var (gitDir, commonDir, shallow) = (dirs[0], dirs[1], dirs[2].Trim() == "true");
        if (git.TextOrNull(["rev-parse", "--verify", "--quiet", "HEAD^{commit}"], ct)?.Trim() is not { Length: > 0 } head)
            throw new Doubt("у проєкті ще немає комітів");

        // ── адреса ──
        var config = git.Items(["config", "--local", "--list", "-z"], ct: ct)
            .Select(x => x.Split('\n', 2)).Select(x => new GitLink.Setting(x[0], x.Length > 1 ? x[1] : "true")).ToList();
        if (config.Any(c => c.Key.StartsWith("filter.", StringComparison.Ordinal))) throw new Doubt("проєкт має власні фільтри git (LFS чи подібне)");
        var partial = config.Any(c => c.Key.StartsWith("extensions.partialclone", StringComparison.Ordinal) || c.Key.EndsWith(".promisor", StringComparison.Ordinal));
        string? remote = null, url = null;
        foreach (var r in git.Lines(["remote"], ct: ct).Select(r => r.Trim()).OrderBy(r => r != "origin"))
        {
            var u = git.Lines(["remote", "get-url", r], ct: ct)[0].Trim();
            if (accept(u)) { (remote, url) = (r, u); break; }
        }
        if (remote is null || url is null) throw new Doubt("немає адреси на GitHub");

        // ── стан, який посиланням не передати ──
        foreach (var f in (string[])["MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "BISECT_LOG", "rebase-merge", "rebase-apply", "sequencer"])
            if (Path.Exists(Path.Combine(gitDir, f))) throw new Doubt("не завершено злиття, rebase чи подібну дію git");
        var tracked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in git.Items(["ls-files", "-s", "-z"], ct: ct)) // «100644 sha 0\tшлях»
        {
            var tab = line.IndexOf('\t');
            var meta = line[..tab].Split(' ');
            if (meta[0] == "160000") throw new Doubt("у проєкті є підмодулі git");
            if (meta[2] != "0") throw new Doubt("у проєкті є нерозв'язані конфлікти");
            tracked.Add(line[(tab + 1)..]);
        }
        // Питаємо сам git, а не читаємо .gitattributes: правила бувають і в підтеках, і в налаштуваннях користувача.
        var attrs = git.Items(["check-attr", "-z", "--stdin", "filter", "ident", "working-tree-encoding"], string.Concat(tracked.Select(t => t + "\0")), ct: ct);
        for (int n = 2; n < attrs.Length; n += 3) // шлях, властивість, значення
            if (attrs[n] is not ("unspecified" or "unset")) throw new Doubt("файли проєкту проходять через перетворення git (LFS, кодування)");

        // ── що змінено ──
        var modified = new HashSet<string>(StringComparer.Ordinal);
        List<string> deleted = [], staged = [], stagedRemoved = [];
        foreach (var line in git.Items(["status", "--porcelain=v2", "-z", "--untracked-files=no", "--no-renames", "--ignore-submodules=none"], seconds: 600, ct: ct))
        {
            if (line[0] == 'u') throw new Doubt("у проєкті є нерозв'язані конфлікти");
            if (line[0] != '1') continue; // «1 XY sub mH mI mW hH hI шлях»
            var p = line.Split(' ', 9);
            var (x, y, path) = (p[1][0], p[1][1], p[8]);
            if (x != '.' && y != '.') throw new Doubt("у staged лежить інша версія файлу, ніж на диску");
            if (x == 'D') stagedRemoved.Add(path);
            else if (x != '.') staged.Add(path);
            if (x == 'D' || y == 'D') { if (!File.Exists(Path.Combine(dir, path))) deleted.Add(path); }
            else modified.Add(path);
        }
        // Позначені assume-unchanged і skip-worktree git вважає незміненими, хоч би що в них було.
        var hidden = git.Items(["ls-files", "-v", "-z"], ct: ct).Where(l => char.IsLower(l[0]) || l[0] == 'S').Select(l => l[2..]).ToHashSet(StringComparer.Ordinal);

        // ── кінці рядків ── «незмінений» для git файл на диску може відрізнятися від того, що дасть checkout.
        var clean = new HashSet<string>(StringComparer.Ordinal);
        var crlf = new List<string>();
        foreach (var line in git.Items(["ls-files", "--eol", "-z"], ct: ct)) // «i/lf    w/crlf  attr/text=auto \tшлях»
        {
            var tab = line.IndexOf('\t');
            var path = line[(tab + 1)..];
            if (modified.Contains(path) || hidden.Contains(path) || staged.Contains(path) || !tracked.Contains(path)) continue;
            var f = line[..tab].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            string i = f[0][2..], w = f[1][2..], attr = f.Length > 2 ? f[2] : "";
            if (w.Length == 0) continue; // на диску немає
            if (i == w && !(w == "lf" && attr.Contains("eol=crlf"))) clean.Add(path);
            else if (i == "lf" && w == "crlf" && !attr.Contains("eol=lf")) { clean.Add(path); crlf.Add(path); }
            // Решта (мішані кінці рядків тощо) зберігається файлом: так він повернеться байт у байт.
        }

        // ── що GitHub має просто зараз ──
        var refs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var l in git.Lines(["for-each-ref", "--format=%(objectname) %(refname)"], ct: ct))
        {
            var (sha, name) = (l[..l.IndexOf(' ')], l[(l.IndexOf(' ') + 1)..].Trim());
            if (name.StartsWith("refs/heads/") || name.StartsWith("refs/tags/") || name == "refs/notes/commits") refs[name] = sha;
        }
        var local = refs.Values.Append(head).ToHashSet(StringComparer.Ordinal);
        network(true);
        var online = git.Lines(["ls-remote", "--heads", "--tags", remote], seconds: 45, ct: ct).Select(l => l.Split('\t')[0].Trim()).Where(s => s.Length >= 40).ToHashSet(StringComparer.Ordinal);
        if (online.Count == 0) throw new Doubt("репозиторій на GitHub порожній");
        var known = git.Lines(["cat-file", "--batch-check=%(objectname) %(objecttype)"], string.Concat(online.Order().Select(s => s + "\n")), 120, ct)
            .Where(l => l.TrimEnd().EndsWith(" commit") || l.TrimEnd().EndsWith(" tag")).Select(l => l.Split(' ')[0]).ToList();
        // На GitHub є коміти, яких тут ще не отримували (скажімо, з іншого ПК): самі їхні назви не кажуть, що з тутешнього
        // там уже є. Питаємо історію комітів — без файлів.
        if (!local.IsSubsetOf(online) && known.Count < online.Count) known = [.. known.Union(Behind(temp, commonDir, url, online, git, ct))];
        network(false);
        if (known.Count == 0) throw new Doubt("історія на GitHub не має нічого спільного з тутешньою");

        // ── чого GitHub не має ──
        var stashes = git.TextOrNull(["rev-parse", "--verify", "--quiet", "refs/stash"], ct) is not null
            ? git.Items(["reflog", "show", "-z", "--format=%H %gs", "refs/stash"], ct: ct).Select(l => l.Trim('\n').Split(' ', 2)).Select(x => new GitLink.Stash(x[0], x.Length > 1 ? x[1] : "stash")).ToList()
            : [];
        var worktrees = git.Lines(["worktree", "list", "--porcelain"], ct: ct).Where(l => l.StartsWith("HEAD ")).Select(l => l[5..].Trim()).Where(s => s.Trim('0').Length > 0);
        var tips = refs.Values.Append(head).Concat(stashes.Select(s => s.Sha)).Concat(worktrees).Distinct().Where(s => !online.Contains(s)).Order(StringComparer.Ordinal).ToList();
        int unpublished = 0;
        string? pack = null;
        if (tips.Count > 0)
        {
            var range = string.Concat(tips.Select(t => t + "\n")) + string.Concat(known.Select(k => "^" + k + "\n"));
            unpublished = int.Parse(git.Text(["rev-list", "--count", "--stdin"], range, 300, ct));
            if (unpublished > 0 && (shallow || partial)) throw new Doubt("неповний клон, у якому є коміти поза GitHub");
            pack = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".pack");
            // Один потік — однаковий вхід дає однаковий файл, тож незмінене вдруге не заливається.
            git.ToFile(["pack-objects", "--revs", "--stdout", "-q", "--threads=1", "--delta-base-offset"], range, pack, 1800, ct);
            if (ObjectCount(pack) == 0) { File.Delete(pack); pack = null; }
        }

        var hooks = Path.Combine(commonDir, "hooks");
        return new GitProject
        {
            StartedUtc = started, Clean = clean, Modified = modified, PackFile = pack, HooksDir = Directory.Exists(hooks) ? hooks : null,
            Link = new GitLink
            {
                Url = GitHubUrl.Clean(url), Remote = remote, HeadCommit = head,
                HeadRef = git.TextOrNull(["symbolic-ref", "--quiet", "HEAD"], ct)?.Trim() is { } hr && hr.StartsWith("refs/heads/") ? hr : null,
                Refs = refs, Stashes = stashes, Published = known.Order(StringComparer.Ordinal).ToList(), HasPack = pack is not null, UnpublishedCommits = unpublished,
                Config = config.Where(c => Portable(c.Key) && !c.Value.Contains("::")).Select(c => c with { Value = GitHubUrl.Clean(c.Value) }).ToList(),
                Crlf = crlf, Changed = [.. modified.Order(StringComparer.Ordinal)], Deleted = deleted, Staged = staged, StagedRemoved = stagedRemoved,
            },
        };
    }

    /// <summary>
    /// Тутешні коміти, від яких на GitHub пішли далі: вони там є, хоч жодна гілка на них уже не вказує. У чужий проєкт нічого
    /// не довантажується — історія йде в тимчасовий репозиторій, який бачить тутешні об'єкти (alternates).
    /// </summary>
    static IEnumerable<string> Behind(string temp, string commonDir, string url, HashSet<string> online, GitRunner project, CancellationToken ct)
    {
        var dir = Directory.CreateDirectory(Path.Combine(temp, Guid.NewGuid().ToString("N"))).FullName;
        var git = new GitRunner(dir);
        git.Text(["init", "--quiet", "--bare"], ct: ct);
        File.WriteAllText(Path.Combine(dir, "objects", "info", "alternates"), Path.Combine(commonDir, "objects").Replace('\\', '/') + "\n");
        git.Text(["remote", "add", "online", url], ct: ct);
        git.Text(["fetch", "--quiet", "--no-tags", "--filter=tree:0", "online", "+refs/heads/*:refs/online/*"], seconds: 180, ct: ct);
        var have = project.Lines(["for-each-ref", "--format=%(objectname)"], ct: ct).Append(project.Text(["rev-parse", "HEAD"], ct: ct)).Select(s => s.Trim()).Distinct();
        var fetched = git.Lines(["for-each-ref", "--format=%(objectname)", "refs/online"], ct: ct).Select(s => s.Trim()).ToList();
        // «-sha» — межа: тутешній коміт, батько чогось нового на GitHub.
        return git.Lines(["rev-list", "--boundary", "--stdin"], string.Concat(fetched.Select(s => s + "\n")) + string.Concat(have.Select(s => "^" + s + "\n")), 300, ct)
            .Where(l => l.StartsWith('-')).Select(l => l[1..].Trim()).Concat(fetched.Where(f => project.Run(["cat-file", "-e", f], null, 30, null, ct).Code == 0)).ToList();
    }

    /// <summary>Кількість об'єктів — байти 8…11 заголовка пакета.</summary>
    static int ObjectCount(string pack)
    {
        using var fs = File.OpenRead(pack);
        Span<byte> h = stackalloc byte[12];
        fs.ReadExactly(h);
        if (!h[..4].SequenceEqual("PACK"u8)) throw new GitException("git pack-objects: неочікувана відповідь");
        return System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(h[8..]);
    }

    /// <summary>
    /// Налаштування проєкту, які варто повернути. Решта (заголовки з токенами, команди, фільтри) у версію не йде:
    /// git виконує дещо з конфігу, тож він не має приїжджати з копії мовчки.
    /// </summary>
    internal static bool Portable(string key)
    {
        var k = key.ToLowerInvariant();
        if (k is "user.name" or "user.email" or "user.signingkey" or "core.autocrlf" or "core.eol" or "core.filemode" or "core.ignorecase" or "core.symlinks"
            or "core.longpaths" or "commit.gpgsign" or "pull.rebase" or "pull.ff" or "push.default") return true;
        var last = k[(k.LastIndexOf('.') + 1)..];
        return k.StartsWith("remote.") && last is "url" or "pushurl" or "fetch" or "tagopt" or "prune"
            || k.StartsWith("branch.") && last is "remote" or "merge" or "rebase" or "pushremote" or "description";
    }

    /// <summary>Хуки, які людина справді написала (зразки *.sample git кладе сам).</summary>
    public IEnumerable<string> Hooks() =>
        HooksDir is null ? [] : Directory.EnumerateFiles(HooksDir).Where(f => !f.EndsWith(".sample", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal);
}
