using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Skhovok.Core.Crypto;
using Skhovok.Core.Git;
using Skhovok.Core.Repo;
using Skhovok.Core.Settings;

namespace Skhovok.Core.Backup;

/// <summary>Лічильники прогресу. UI опитує їх таймером — без потоку подій з робочих потоків.</summary>
public sealed class BackupProgress
{
    public long FilesTotal, FilesDone, BytesTotal, BytesDone, BytesNew, BytesUploaded, Errors, FromCache;
    /// <summary>Звірка хешів: файлів перечитано попри незмінну дату; із них вміст справді змінився.</summary>
    public long Rehashed, SilentChanges;
    public volatile string Phase = "";
    public volatile string CurrentFile = "";
    public readonly ConcurrentQueue<string> Log = new();
    public void Info(string message) => Log.Enqueue($"{DateTime.Now:HH:mm:ss}  {message}");
}

/// <summary>
/// Бекап: обхід тек → для кожного файлу блоки (нові шифруються і пакуються) → індекс → знімок.
/// Порядок запису гарантує цілісність: знімок записується останнім і посилається лише на вже записані пакети.
/// Перерваний бекап лишає пакети без знімка — вони не шкодять і прибираються чисткою.
/// </summary>
public sealed class BackupEngine(Repository repo, FileCache cache, BackupProgress progress)
{
    private sealed record Item(SourceSetting Source, string FullPath, string RelPath, bool IsDir, long Size, DateTime Modified, DateTime Created, FileAttributes Attrs,
        bool Temporary = false);

    /// <summary>
    /// Перечитати й перехешувати КОЖЕН файл, а не вірити розміру й даті зміни з кешу.
    /// Вміст, змінений без зміни дати, потрапить у знімок, а в журнал — окремим рядком.
    /// </summary>
    public bool VerifyHashes { get; init; }
    /// <summary>Чий це бекап.</summary>
    public Origin Origin { get; init; } = Origin.Here;
    /// <summary>Які адреси вважати GitHub (у перевірках — локальні теки).</summary>
    public Func<string, bool> IsGitHub { get; init; } = GitHubUrl.IsGitHub;
    /// <summary>Проєкти git, замість яких останній <see cref="Run"/> зберіг (або не зміг зберегти) посилання на GitHub.</summary>
    public IReadOnlyList<GitLinkOutcome> GitLinks => _links;
    private readonly List<GitLinkOutcome> _links = [];
    private string? _temp;

    public Snapshot Run(IReadOnlyList<SourceSetting> sources, int threads = 0, CancellationToken ct = default)
    {
        _links.Clear();
        try { return RunCore(sources, threads, ct); }
        finally
        {
            if (_temp is not null) DeleteTemp(_temp);
            _temp = null;
        }
    }

    private const string TempPrefix = "skhovok-git-";

    /// <summary>Там незашифровані коміти проєктів — лишати їх не можна.</summary>
    private void DeleteTemp(string dir)
    {
        try { GitAssembler.ForceDelete(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { progress.Info($"Не вдалося прибрати тимчасову теку {dir}: {ex.Message}"); }
    }

    private Snapshot RunCore(IReadOnlyList<SourceSetting> sources, int threads, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        if (cache.ResetReason is not null) progress.Info(cache.ResetReason);

        progress.Phase = "Пошук файлів";
        var errors = new ConcurrentBag<SnapshotError>();
        var items = new List<Item>();
        var snapshotSources = new List<SnapshotSource>();
        foreach (var src in sources.Where(s => s.Enabled))
        {
            ct.ThrowIfCancellationRequested();
            snapshotSources.Add(new SnapshotSource(src.Name, src.Path));
            if (File.Exists(src.Path))
            {
                // Джерело — окремий файл: у версіях він лежить у теці з назвою джерела («Назва/файл.docx»),
                // тож відновлення, порівняння версій і сторож працюють так само, як для тек.
                var f = new FileInfo(src.Path);
                var parent = f.Directory!;
                items.Add(new Item(src, parent.FullName, src.Name, true, 0, parent.LastWriteTimeUtc, parent.CreationTimeUtc, FileAttributes.Directory));
                items.Add(new Item(src, f.FullName, src.Name + "/" + f.Name, false, f.Length, f.LastWriteTimeUtc, f.CreationTimeUtc, f.Attributes));
                continue;
            }
            if (!Directory.Exists(src.Path))
            {
                errors.Add(new SnapshotError(src.Name, $"Джерело не знайдено (тека чи файл): {src.Path}"));
                progress.Info($"ПОМИЛКА: «{src.Name}» не знайдено: {src.Path}");
                continue;
            }
            Walk(src, items, errors, ct);
        }
        progress.FilesTotal = items.Count(i => !i.IsDir);
        progress.BytesTotal = items.Where(i => !i.IsDir).Sum(i => i.Size);
        progress.Info($"Знайдено {progress.FilesTotal:N0} файлів, {Format.Bytes(progress.BytesTotal)}.");

        progress.Phase = "Шифрування і запис";
        var writer = new PackWriter(repo);
        writer.PackUploaded += n => { Interlocked.Add(ref progress.BytesUploaded, n); progress.Info($"Записано пакет {Format.Bytes(n)}."); };
        var entries = new ConcurrentBag<SnapshotEntry>();
        var seen = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in items.Where(i => i.IsDir))
            entries.Add(new SnapshotEntry { Type = EntryType.Directory, Path = d.RelPath, ModifiedUtc = d.Modified, CreatedUtc = d.Created, Attributes = d.Attrs });

        bool cancelled = false;
        PackUploadException? uploadFailure = null;
        try
        {
            Parallel.ForEach(
                items.Where(i => !i.IsDir).OrderByDescending(i => i.Size), // великі спершу — рівніше завантаження потоків
                new ParallelOptions { MaxDegreeOfParallelism = threads > 0 ? threads : Environment.ProcessorCount, CancellationToken = ct },
                item =>
                {
                    // Поточний файл показує BackupFile — лише той, що справді читається. Незмінені (з кешу) проскакують
                    // миттєво; якби їх теж показувати, великі старі файли миготіли б так, ніби їх зберігають заново.
                    try
                    {
                        entries.Add(BackupFile(item, writer));
                        if (!item.Temporary) seen[item.FullPath] = 0;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileChangedException)
                    {
                        errors.Add(new SnapshotError(item.RelPath, ex.Message));
                        Interlocked.Increment(ref progress.Errors);
                        progress.Info($"ПОМИЛКА: {item.RelPath}: {ex.Message}");
                    }
                    Interlocked.Increment(ref progress.FilesDone);
                });
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (AggregateException ae) when (ae.InnerExceptions.Any(e => e is PackUploadException))
        {
            uploadFailure = ae.InnerExceptions.OfType<PackUploadException>().First();
        }

        // Навіть при скасуванні чи збої запису індексуємо вже залиті пакети — щоб наступний запуск їх не повторював.
        progress.Phase = "Запис індексу";
        IReadOnlyList<(ChunkId Id, BlobLocation Location)> written;
        if (uploadFailure is null)
        {
            try { written = writer.Finish(); }
            catch (PackUploadException ex) { uploadFailure = ex; written = writer.Drain(); }
        }
        else written = writer.Drain();
        if (written.Count > 0)
        {
            IndexFile.Write(repo, written);
            foreach (var (id, loc) in written) repo.Index[id] = loc;
        }
        if (uploadFailure is not null)
        {
            progress.Info($"ПОМИЛКА запису в сховище: {uploadFailure.InnerException?.Message}. Залите збережено в індексі, знімок НЕ створено.");
            cache.Save();
            ExceptionDispatchInfo.Throw(uploadFailure);
        }
        if (cancelled)
        {
            progress.Info("Скасовано. Залите збережено в індексі, знімок НЕ створено.");
            cache.Save();
            throw new OperationCanceledException(ct);
        }

        progress.Phase = "Запис знімка";
        // Ім'я — секунда + випадковий суфікс, а «найновіший» і чистка версій сортують за іменем. Два бекапи в одну секунду
        // впорядкувались би навмання, і чистка могла б лишити старий знімок замість нового. Тому ім'я завжди після останнього.
        var nameTime = started;
        if (Snapshot.List(repo).LastOrDefault() is { } last && Snapshot.TimeFromName(last) >= started.AddTicks(-(started.Ticks % TimeSpan.TicksPerSecond)))
            nameTime = Snapshot.TimeFromName(last).AddSeconds(1);
        var snap = new Snapshot
        {
            Name = RepoPaths.NewTimedName(nameTime),
            TimeUtc = started,
            Host = Origin.Host,
            User = Origin.User,
            // InformationalVersion — «0.5.0+коміт», спільна для програми і ядра (src\Directory.Build.props).
            ProgramVersion = typeof(BackupEngine).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                                 .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
                             ?? typeof(BackupEngine).Assembly.GetName().Version?.ToString() ?? "",
            Sources = snapshotSources,
            Entries = entries.OrderBy(e => e.Path, StringComparer.Ordinal).ToList(),
            Errors = errors.OrderBy(e => e.Path, StringComparer.Ordinal).ToList(),
            TotalBytes = progress.BytesTotal,
            NewBytes = Interlocked.Read(ref progress.BytesNew),
            UploadedBytes = Interlocked.Read(ref progress.BytesUploaded),
        };
        snap.Save(repo);
        EnsureChunksSurvived(snap, written);
        cache.RetainOnly(seen.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
        cache.Save();
        if (VerifyHashes)
            progress.Info($"Звірка хешів: перечитано незмінених за датою файлів {Interlocked.Read(ref progress.Rehashed):N0}, " +
                          $"із них вміст змінився без зміни дати — {Interlocked.Read(ref progress.SilentChanges):N0}.");
        progress.Phase = snap.IsComplete ? "Готово" : "Готово з помилками";
        progress.Info($"Знімок {snap.Name}: {snap.FileCount:N0} файлів, нових даних {Format.Bytes(snap.NewBytes)}, записано {Format.Bytes(snap.UploadedBytes)}, помилок {snap.Errors.Count}.");
        return snap;
    }

    /// <summary>
    /// Чистка на ІНШОМУ ПК могла прибрати блоки, які цей бекап вважав наявними і тому не залив. Ознака чистки — зник
    /// індексний файл, прочитаний на початку. Знімок із дірами не лишається: краще повторити, ніж дізнатись під час відновлення.
    /// </summary>
    private void EnsureChunksSurvived(Snapshot snap, IReadOnlyList<(ChunkId Id, BlobLocation Location)> written)
    {
        repo.Storage.Refresh();
        var now = repo.Storage.List(RepoPaths.Index).ToHashSet(StringComparer.Ordinal);
        if (repo.LoadedIndexFiles.All(now.Contains)) return;
        progress.Info("Поки йшов бекап, сховище почистив інший комп'ютер — перевіряю, чи все на місці.");
        repo.ReloadIndex();
        if (snap.Entries.All(e => e.Chunks.All(repo.Index.ContainsKey))) return;
        repo.Storage.Delete(RepoPaths.Snapshot(snap.Name));
        repo.Checksums.Flush();
        throw new VaultChangedException("Поки йшов бекап, інший комп'ютер почистив сховище, і частини даних уже немає. Зробіть бекап ще раз.");
    }

    private void Walk(SourceSetting src, List<Item> items, ConcurrentBag<SnapshotError> errors, CancellationToken ct)
    {
        var excl = Exclusions.For(src);
        var root = new DirectoryInfo(src.Path);
        var stack = new Stack<(DirectoryInfo Dir, string Rel, GitLinkOutcome? Project)>();
        stack.Push((root, src.Name, null));
        items.Add(new Item(src, root.FullName, src.Name, true, 0, root.LastWriteTimeUtc, root.CreationTimeUtc, root.Attributes));
        var opts = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false };
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, rel, project) = stack.Pop();
            FileSystemInfo[] children;
            try { children = dir.GetFileSystemInfos("*", opts); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(new SnapshotError(rel, "Не вдалося прочитати теку: " + ex.Message));
                Interlocked.Increment(ref progress.Errors);
                continue;
            }
            var atGit = src.GitHubLinks && children.Any(c => c.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)) &&
                        !excl.IsExcluded((rel + "/.git")[(src.Name.Length + 1)..], ".git");
            if (atGit) project = LinkProject(src, dir, rel, items, ct);
            foreach (var fi in children)
            {
                if (atGit && project is not null && fi.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue; // історія — на GitHub і в commits.pack
                var childRel = rel + "/" + fi.Name;
                var relInSource = childRel[(src.Name.Length + 1)..];
                if (excl.IsExcluded(relInSource, fi.Name)) continue;
                // Посилання (junction, symlink) не відкриваємо: інакше можна піти по колу або в чужу теку.
                if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint)) { progress.Info($"Пропущено посилання: {childRel}"); continue; }
                if (fi is DirectoryInfo di)
                {
                    items.Add(new Item(src, di.FullName, childRel, true, 0, di.LastWriteTimeUtc, di.CreationTimeUtc, di.Attributes));
                    stack.Push((di, childRel, project));
                }
                else if (fi is FileInfo f)
                {
                    if (project?.TrySkip(childRel, f) == true) continue; // такий самий файл дасть GitHub
                    items.Add(new Item(src, f.FullName, childRel, false, f.Length, f.LastWriteTimeUtc, f.CreationTimeUtc, f.Attributes));
                }
            }
        }
    }

    /// <summary>
    /// Проєкт git у джерелі з галочкою «лише посилання». Підтверджено, що він є на GitHub, — дописує службову теку з адресою
    /// й комітами, яких там немає, і повертає перелік файлів, які брати не треба. null — зберігати цілком (причина — в журналі).
    /// </summary>
    private GitLinkOutcome? LinkProject(SourceSetting src, DirectoryInfo dir, string rel, List<Item> items, CancellationToken ct)
    {
        progress.Phase = "Звірка з GitHub: " + rel;
        if (_temp is null)
        {
            // Залишки бекапу, який обірвало (вимкнули ПК, вбили процес). Молодші за добу може ще вживати інший бекап.
            foreach (var old in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(TempPrefix + "*").Where(d => d.CreationTimeUtc < DateTime.UtcNow.AddDays(-1)))
                DeleteTemp(old.FullName);
            _temp = Directory.CreateTempSubdirectory(TempPrefix).FullName;
        }
        var g = GitProject.Analyze(dir.FullName, _temp, IsGitHub, ct);
        progress.Phase = "Пошук файлів";
        var outcome = new GitLinkOutcome(rel, g);
        _links.Add(outcome);
        if (g.Link is not { } link)
        {
            progress.Info($"Проєкт «{rel}» збережено цілком, без посилання на GitHub: {g.Reason}.");
            return null;
        }

        // Змінене в теках, які профіль пропускає (bin, target…), збірка не відтворить: це файли самого проєкту.
        // А виняток, який задала людина, сильніший — про нього скажемо під час збирання.
        var own = new Exclusions(src.ExtraExcludes);
        var all = Exclusions.For(src);
        bool Hit(Exclusions ex, string path)
        {
            var parts = ((rel + "/")[(src.Name.Length + 1)..] + path).Split('/');
            return Enumerable.Range(1, parts.Length).Any(n => ex.IsExcluded(string.Join('/', parts[..n]), parts[n - 1]));
        }
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in g.Modified.Order(StringComparer.Ordinal))
        {
            if (!Hit(all, path)) continue; // його знайде звичайний обхід
            if (Hit(own, path)) { link.NotSaved.Add(path); continue; }
            var f = new FileInfo(Path.Combine(dir.FullName, path));
            if (!f.Exists) continue; // щойно видалили
            for (var d = f.Directory; d is not null && d.FullName.Length > dir.FullName.TrimEnd('\\').Length && dirs.Add(d.FullName); d = d.Parent)
            {
                var inProject = Path.GetRelativePath(dir.FullName, d.FullName).Replace('\\', '/');
                if (Hit(all, inProject)) items.Add(new Item(src, d.FullName, rel + "/" + inProject, true, 0, d.LastWriteTimeUtc, d.CreationTimeUtc, d.Attributes));
            }
            items.Add(new Item(src, f.FullName, rel + "/" + path, false, f.Length, f.LastWriteTimeUtc, f.CreationTimeUtc, f.Attributes));
        }

        // Службова тека.
        var work = Directory.CreateDirectory(Path.Combine(_temp, Guid.NewGuid().ToString("N")));
        var service = rel + "/" + GitLink.Folder;
        var now = DateTime.UtcNow;
        void Dir(string path) => items.Add(new Item(src, work.FullName, path, true, 0, now, now, FileAttributes.Directory));
        void Put(string name, string file)
        {
            var f = new FileInfo(file);
            items.Add(new Item(src, f.FullName, service + "/" + name, false, f.Length, f.LastWriteTimeUtc, f.CreationTimeUtc, FileAttributes.Normal, Temporary: true));
        }
        string Write(string name, byte[] data) { var p = Path.Combine(work.FullName, name); File.WriteAllBytes(p, data); return p; }
        Dir(service);
        Put(GitLink.FileName, Write(GitLink.FileName, link.Serialize()));
        Put(GitLink.ReadmeName, Write(GitLink.ReadmeName, [.. System.Text.Encoding.UTF8.GetPreamble(), .. System.Text.Encoding.UTF8.GetBytes(link.Readme())]));
        if (g.PackFile is not null) Put(GitLink.PackName, g.PackFile);
        var hooks = g.Hooks().ToList();
        if (hooks.Count > 0) Dir(service + "/" + GitLink.HooksName);
        foreach (var h in hooks) Put(GitLink.HooksName + "/" + Path.GetFileName(h), h);

        progress.Info($"Проєкт «{rel}» є на GitHub ({link.Url}, {link.HeadTitle}): збережено посилання" +
                      (link.UnpublishedCommits > 0 ? $", комітів поза GitHub — {link.UnpublishedCommits}" : "") +
                      $", змінених файлів — {g.Modified.Count}" + (link.NotSaved.Count > 0 ? $", із них пропущено через винятки — {link.NotSaved.Count}" : "") + ".");
        return outcome;
    }

    private SnapshotEntry BackupFile(Item item, PackWriter writer)
    {
        // Незмінений файл, усі блоки якого вже в сховищі — не читаємо (крім режиму звірки хешів).
        var known = cache.TryGet(item.FullPath, item.Size, item.Modified.Ticks, out var cached);
        if (known && !VerifyHashes && cached.Chunks.All(writer.Contains))
        {
            Interlocked.Add(ref progress.BytesDone, item.Size);
            Interlocked.Increment(ref progress.FromCache);
            return Entry(item, cached.Kupyna512, cached.Chunks);
        }

        progress.CurrentFile = item.FullPath;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var (hash, chunks, size, modified) = ReadAndStore(item, writer);
                if (known)
                {
                    Interlocked.Increment(ref progress.Rehashed);
                    if (size == cached.Size && modified.Ticks == cached.ModifiedTicks && !hash.AsSpan().SequenceEqual(cached.Kupyna512))
                    {
                        Interlocked.Increment(ref progress.SilentChanges);
                        progress.Info($"Вміст змінився без зміни дати (новий хеш, збережено нову версію): {item.RelPath}");
                    }
                }
                if (!item.Temporary) cache.Set(item.FullPath, new FileCache.Entry(size, modified.Ticks, hash, chunks));
                return Entry(item with { Size = size, Modified = modified }, hash, chunks);
            }
            catch (FileChangedException) when (attempt < 3)
            {
                progress.Info($"Файл змінювався під час читання, повтор {attempt + 1}/3: {item.RelPath}");
            }
        }
    }

    private (byte[] Hash, ChunkId[] Chunks, long Size, DateTime Modified) ReadAndStore(Item item, PackWriter writer)
    {
        var info = new FileInfo(item.FullPath);
        long lenBefore = info.Length;
        var modBefore = info.LastWriteTimeUtc;
        var kupyna = new IncrementalKupyna(512);
        var chunks = new List<ChunkId>();
        long read = 0;
        // ReadWrite|Delete — щоб читати і файли, відкриті іншими програмами (журнали, бази SQLite).
        using (var fs = new FileStream(item.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan))
        {
            foreach (var chunk in repo.Chunker.Split(fs, span => kupyna.Update(span)))
            {
                var id = repo.ComputeChunkId(chunk.Span);
                if (writer.Add(id, chunk.Span)) Interlocked.Add(ref progress.BytesNew, chunk.Length);
                chunks.Add(id);
                read += chunk.Length;
                Interlocked.Add(ref progress.BytesDone, chunk.Length);
            }
        }
        info.Refresh();
        if (info.Length != lenBefore || info.LastWriteTimeUtc != modBefore || read != lenBefore)
        {
            Interlocked.Add(ref progress.BytesDone, -read);
            throw new FileChangedException($"Файл змінювався під час читання: {item.RelPath}");
        }
        return (kupyna.Final(), chunks.ToArray(), lenBefore, modBefore);
    }

    private static SnapshotEntry Entry(Item i, byte[] hash, ChunkId[] chunks) => new()
    {
        Type = EntryType.File, Path = i.RelPath, Size = i.Size, ModifiedUtc = i.Modified, CreatedUtc = i.Created,
        Attributes = i.Attrs, Kupyna512 = hash, Chunks = chunks,
    };
}

/// <summary>Що вийшло з проєктом git у джерелі «лише посилання на GitHub».</summary>
public sealed class GitLinkOutcome(string path, GitProject project)
{
    /// <summary>Тека проєкту у версії: «Назва джерела/підтека».</summary>
    public string Path => path;
    public GitProject Project => project;
    public bool Linked => project.Link is not null;
    /// <summary>Файли, яких немає у версії, бо їх дасть GitHub. Шляхи — як у версії.</summary>
    public HashSet<string> Skipped { get; } = new(StringComparer.Ordinal);
    public long SkippedBytes { get; private set; }

    internal bool TrySkip(string entryPath, FileInfo file)
    {
        if (!project.Clean.Contains(entryPath[(path.Length + 1)..])) return false;
        if (file.LastWriteTimeUtc > project.StartedUtc.AddSeconds(-2)) return false; // змінили, поки ми питали git
        Skipped.Add(entryPath);
        SkippedBytes += file.Length;
        return true;
    }
}

public sealed class FileChangedException(string message) : IOException(message);

public static class Format
{
    public static string Bytes(long b)
    {
        string[] u = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
        double v = b;
        int i = 0;
        while (Math.Abs(v) >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{b} Б" : $"{v:0.##} {u[i]}";
    }
}
