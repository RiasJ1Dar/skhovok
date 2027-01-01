namespace Skhovok.Core.Git;

/// <summary>Чим закінчилося збирання одного проєкту. <see cref="Error"/> is null — зібрано; зауваги — у <see cref="Notes"/>.</summary>
public sealed record AssembleResult(string Dir, string Title, string? Error, IReadOnlyList<string> Notes);

/// <summary>
/// Зібрати проєкт назад: клон з GitHub + коміти, гілки й stash із копії + збережені файли поверх.
/// Відновлених файлів не перезаписує: з GitHub беруться лише ті, яких у теці немає. Історія з'являється в теці
/// останнім кроком, коли все вже звірено, — після збою тека лишається такою, як була, і спробу можна повторити.
/// </summary>
public static class GitAssembler
{
    /// <summary>Теки проєктів під <paramref name="root"/>, які ще треба зібрати.</summary>
    public static List<string> Find(string root)
    {
        var found = new List<string>();
        var stack = new Stack<string>([root]);
        var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        while (stack.TryPop(out var d))
        {
            if (File.Exists(Path.Combine(d, GitLink.Folder, GitLink.FileName))) found.Add(d);
            foreach (var c in Directory.EnumerateDirectories(d, "*", opts))
                if (Path.GetFileName(c) is not (GitLink.Folder or ".git" or "node_modules")) stack.Push(c);
        }
        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }

    /// <param name="interactive">Дозволити вікно входу в GitHub (лише коли людина біля екрана).</param>
    public static AssembleResult Assemble(string dir, bool interactive = false, Func<string, bool>? accept = null, CancellationToken ct = default)
    {
        var title = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
        var service = Path.Combine(dir, GitLink.Folder);
        var clone = Path.Combine(service, "clone");
        try
        {
            if (!GitRunner.Available) throw new GitException("Git не встановлено на цьому ПК (git-scm.com)");
            if (Path.Exists(Path.Combine(dir, ".git"))) throw new GitException("у теці вже є .git — нічого не змінено");
            var link = GitLink.Parse(File.ReadAllBytes(Path.Combine(service, GitLink.FileName)));
            if (!(accept ?? GitHubUrl.IsGitHub)(link.Url)) throw new GitException("адреса в копії не з GitHub — нічого не завантажено");
            if (link.Remote.StartsWith('-') || link.Remote.Any(char.IsWhiteSpace)) throw new InvalidDataException("хибна назва віддаленого репозиторію в копії");
            ForceDelete(clone); // недороблене з минулої спроби
            var notes = Build(dir, service, clone, link, interactive, ct);
            Directory.Move(Path.Combine(clone, ".git"), Path.Combine(dir, ".git"));
            ForceDelete(service);
            return new AssembleResult(dir, $"{title} ({link.HeadTitle})", null, notes);
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            var tail = "";
            try { ForceDelete(clone); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { tail = $" Лишилася тимчасова тека {clone}: {e.Message}"; }
            return new AssembleResult(dir, title, ex.Message + tail, []);
        }
    }

    static List<string> Build(string dir, string service, string clone, GitLink link, bool interactive, CancellationToken ct)
    {
        var notes = new List<string>();
        new GitRunner(service, interactive).Text(["clone", "--quiet", "--no-checkout", "--origin", link.Remote, "--", link.Url, clone], null, 3600, ct);
        // Далі git працює з історією в тимчасовій теці, а файлами — у теці проєкту.
        var git = new GitRunner(dir, interactive);
        git.Env["GIT_DIR"] = Path.Combine(clone, ".git");
        git.Env["GIT_WORK_TREE"] = dir;

        var pack = Path.Combine(service, GitLink.PackName);
        if (link.HasPack) git.FromFile(["index-pack", "--stdin"], pack, 1800, ct);

        // Усе, на що посилаються гілки, теги й stash, мусить бути на місці — інакше «зібраний» проєкт був би з дірами.
        var tips = link.Refs.Values.Append(link.HeadCommit).Concat(link.Stashes.Select(s => s.Sha)).Distinct().ToList();
        if (tips.Any(t => t.Length < 40 || !t.All(char.IsAsciiHexDigit))) throw new InvalidDataException("хибний номер коміту в копії");
        if (Gap(git, tips, ct) is { } gap)
        {
            // Історію на GitHub могли переписати після бекапу: старі коміти він ще віддає за номером.
            var missing = git.Lines(["cat-file", "--batch-check=%(objectname)"], string.Concat(link.Published.Select(s => s + "\n")), 120, ct)
                .Where(l => l.TrimEnd().EndsWith("missing")).Select(l => l.Split(' ')[0]).ToArray();
            if (missing.Length > 0)
            {
                var (code, _, _) = git.Run(["fetch", "--quiet", "--no-tags", link.Remote, .. missing], null, 1800, null, ct);
                if (code == 0) notes.Add("на GitHub історію переписали після бекапу; старі коміти вдалося дістати");
            }
            if (Gap(git, tips, ct) is not null)
                throw new GitException($"на GitHub уже немає частини історії цього проєкту ({gap}). Файли з копії на місці, зібрати повністю неможливо");
        }

        foreach (var s in link.Config.Where(s => GitProject.Portable(s.Key) && !s.Value.Contains("::") && !s.Value.StartsWith('-')))
            if (!(s.Key.StartsWith("remote." + link.Remote + ".", StringComparison.OrdinalIgnoreCase) && s.Key.EndsWith(".fetch"))) // його вже записав clone
                git.Text(["config", s.Key.EndsWith(".fetch") ? "--add" : "--replace-all", s.Key, s.Value], ct: ct);

        // Гілки — рівно ті, що були: clone сам створив головну, а вона могла бути іншою або не бути зовсім.
        git.Text(["update-ref", "--no-deref", "HEAD", link.HeadCommit], ct: ct);
        var cloned = git.Lines(["for-each-ref", "--format=%(refname)", "refs/heads"], ct: ct).Select(l => l.Trim());
        git.Text(["update-ref", "--stdin"], string.Concat(cloned.Where(r => !link.Refs.ContainsKey(r)).Select(r => $"delete {r}\n")) +
                                            string.Concat(link.Refs.Select(r => $"update {r.Key} {r.Value}\n")), 120, ct);
        if (link.HeadRef is not null) git.Text(["symbolic-ref", "HEAD", link.HeadRef], ct: ct);
        foreach (var s in Enumerable.Reverse(link.Stashes)) git.Text(["stash", "store", "-m", s.Message, s.Sha], ct: ct);

        // ── файли ── лише ті, яких у теці немає; видалені до бекапу не повертаються.
        git.Text(["read-tree", "HEAD"], ct: ct);
        var lostEdits = link.Changed.Where(p => !File.Exists(Path.Combine(dir, p))).ToList();
        if (lostEdits.Count > 0) notes.Add($"змінених файлів не було в копії, тепер вони такі, як в останньому коміті: {lostEdits.Count} (перший — {lostEdits[0]})");
        var gone = link.Deleted.ToHashSet(StringComparer.Ordinal);
        var crlf = link.Crlf.ToHashSet(StringComparer.Ordinal);
        var need = git.Items(["ls-files", "-z"], ct: ct).Where(p => !gone.Contains(p) && !File.Exists(Path.Combine(dir, p))).ToList();
        // Кінці рядків — як були на тому ПК, а не як велять налаштування цього.
        Checkout(git, need.Where(p => !crlf.Contains(p)), "false", "lf", ct);
        Checkout(git, need.Where(crlf.Contains), "true", "crlf", ct);

        var staged = link.Staged.Where(p => File.Exists(Path.Combine(dir, p))).ToList();
        if (staged.Count > 0) git.Text(["update-index", "--add", "-z", "--stdin"], string.Concat(staged.Select(p => p + "\0")), 300, ct);
        if (link.StagedRemoved.Count > 0) git.Text(["update-index", "--force-remove", "-z", "--stdin"], string.Concat(link.StagedRemoved.Select(p => p + "\0")), 300, ct);
        git.Run(["update-index", "-q", "--refresh"], null, 600, null, ct); // код 1 = «є змінені файли», це не помилка

        var hooks = Path.Combine(service, GitLink.HooksName);
        if (Directory.Exists(hooks))
        {
            var to = Directory.CreateDirectory(Path.Combine(clone, ".git", "hooks")).FullName;
            foreach (var h in Directory.EnumerateFiles(hooks)) File.Copy(h, Path.Combine(to, Path.GetFileName(h)), overwrite: true);
            notes.Add("повернуто хуки git цього проєкту");
        }

        var lost = need.Where(p => !File.Exists(Path.Combine(dir, p))).ToList();
        if (lost.Count > 0) throw new GitException($"git не поклав файлів: {lost.Count} (перший — {lost[0]})");
        return notes;
    }

    static void Checkout(GitRunner git, IEnumerable<string> paths, string autocrlf, string eol, CancellationToken ct)
    {
        var list = string.Concat(paths.Select(p => p + "\0"));
        if (list.Length > 0) git.Text(["-c", "core.autocrlf=" + autocrlf, "-c", "core.eol=" + eol, "checkout-index", "-u", "-z", "--stdin"], list, 1800, ct);
    }

    /// <summary>null — від усіх <paramref name="tips"/> досяжне все; інакше — чого бракує.</summary>
    static string? Gap(GitRunner git, List<string> tips, CancellationToken ct)
    {
        var (code, _, error) = git.Run(["rev-list", "--objects", "--quiet", "--stdin"], string.Concat(tips.Select(t => t + "\n")), 1800, null, ct);
        return code == 0 ? null : error.Split('\n')[0].Trim();
    }

    /// <summary>Файли в .git/objects — лише для читання, звичайне видалення на них падає.</summary>
    internal static void ForceDelete(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
            if (f.IsReadOnly) f.IsReadOnly = false;
        Directory.Delete(dir, recursive: true);
    }
}
