using Skhovok.Core.Backup;
using Skhovok.Core.Crypto;
using Skhovok.Core.Repo;
using Skhovok.Core.Settings;

namespace Skhovok.Core.Maintenance;

public sealed record CheckResult(int Packs, int Chunks, int Snapshots, IReadOnlyList<string> Problems, int FilesHashed = 0, int Unrecorded = 0, int CloudVerified = 0)
{
    public bool Ok => Problems.Count == 0;
}

/// <summary>
/// Перевірка сховища.
/// Швидка: усі знімки читаються, кожен їхній блок є в індексі, кожен пакет з індексу існує і має свій розмір,
/// кожен файл із SHA256SUMS є на місці.
/// Повна: додатково кожен файл сховища (на Google Drive — завантажується) звіряється з SHA-256, записаним
/// у момент запису, і кожен блок кожного пакета розшифровується (MAC) зі звіркою вмісту з ідентифікатором.
/// </summary>
public sealed class CheckEngine(Repository repo, BackupProgress progress)
{
    public CheckResult Run(bool full, CancellationToken ct = default)
    {
        var problems = new List<string>();
        void Problem(string p) { problems.Add(p); Interlocked.Increment(ref progress.Errors); progress.Info("ПРОБЛЕМА: " + p); }

        var (hashed, unrecorded, cloud) = CheckFileSums(full, Problem, ct);

        progress.Phase = "Перевірка знімків";
        var snapshots = Snapshot.List(repo);
        foreach (var name in snapshots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var s = Snapshot.Load(repo, name);
                int missing = s.Entries.Sum(e => e.Chunks.Count(c => !repo.Index.ContainsKey(c)));
                if (missing > 0) Problem($"Знімок {name}: {missing} блоків немає в індексі — ці файли не відновляться.");
            }
            catch (Exception ex) when (ex is TamperedException or InvalidDataException or IOException)
            {
                Problem($"Знімок {name} не читається: {ex.Message}");
            }
        }

        progress.Phase = full ? "Повна перевірка пакетів" : "Перевірка пакетів";
        var byPack = repo.Index.GroupBy(kv => kv.Value.PackId).ToList();
        progress.FilesTotal = byPack.Count;
        progress.FilesDone = 0;
        int chunks = 0;
        foreach (var g in byPack)
        {
            ct.ThrowIfCancellationRequested();
            var path = RepoPaths.Pack(g.Key);
            progress.CurrentFile = path;
            try
            {
                if (!repo.Storage.Exists(path)) { Problem($"Пакета {g.Key} немає, хоча індекс на нього посилається."); continue; }
                var size = repo.Storage.Size(path);
                if (g.Any(kv => kv.Value.Offset + kv.Value.Length > size)) { Problem($"Пакет {g.Key} обрізаний ({size} байтів)."); continue; }
                if (full)
                {
                    var header = PackWriter.ReadHeader(repo, g.Key);
                    var cache = new PackCache(repo, 1);
                    foreach (var (id, _) in header)
                    {
                        if (!repo.Index.TryGetValue(id, out var loc) || loc.PackId != g.Key) continue;
                        repo.ReadChunk(id, cache); // MAC + розшифрування + звірка id
                        chunks++;
                    }
                }
                else chunks += g.Count();
            }
            catch (Exception ex) when (ex is TamperedException or InvalidDataException or IOException)
            {
                Problem($"Пакет {g.Key}: {ex.Message}");
            }
            Interlocked.Increment(ref progress.FilesDone);
        }
        progress.Phase = problems.Count == 0 ? "Сховище в порядку" : "Знайдено проблеми";
        progress.Info($"Перевірено знімків {snapshots.Count}, пакетів {byPack.Count}, блоків {chunks:N0}" +
                      (full ? $", файлів за SHA-256 {hashed:N0}" : "") + (cloud > 0 ? $", у хмарі за MD5 сервера {cloud:N0}" : "") +
                      $"; проблем {problems.Count}.");
        return new CheckResult(byPack.Count, chunks, snapshots.Count, problems, hashed, unrecorded, cloud);
    }

    /// <summary>
    /// Звірка файлів сховища з SHA256SUMS. Швидка — лише наявність; повна — читає кожен файл і рахує SHA-256.
    /// Розбіжність означає, що на диску (в хмарі) лежить не те, що Сховок записав.
    /// </summary>
    private (int Hashed, int Unrecorded, int Cloud) CheckFileSums(bool full, Action<string> problem, CancellationToken ct)
    {
        var sums = repo.Checksums.Sums;
        // Хмара сама рахує MD5 кожного файлу (Google Drive API: md5Checksum) — звірка без завантаження.
        var remote = repo.Checksums.Inner as Storage.IRemoteChecksums;
        int cloud = 0;
        progress.Phase = full ? "Звірка файлів сховища за SHA-256" : "Наявність файлів сховища";
        progress.FilesTotal = sums.Count;
        progress.FilesDone = 0;
        int hashed = 0;
        foreach (var (path, (sha, md5)) in sums.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            progress.CurrentFile = path;
            try
            {
                if (!repo.Storage.Exists(path)) { problem($"Файлу {path} немає в сховищі, хоча його було записано."); Interlocked.Increment(ref progress.FilesDone); continue; }
                if (remote is not null && md5.Length > 0)
                {
                    var server = remote.RemoteMd5(path);
                    if (string.IsNullOrEmpty(server)) problem($"{remote.RemoteName} не повідомив MD5 файлу {path}.");
                    else if (!server.Equals(md5, StringComparison.OrdinalIgnoreCase))
                        problem($"Файл {path} у {remote.RemoteName} відрізняється від записаного (MD5 сервера {server} замість {md5}).");
                    else cloud++;
                }
                if (full)
                {
                    var actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(repo.Storage.ReadAll(path)));
                    hashed++;
                    if (actual != sha) problem($"Файл {path} відрізняється від записаного (SHA-256 {actual} замість {sha}).");
                }
            }
            catch (IOException ex) { problem($"Файл {path} не читається: {ex.Message}"); }
            Interlocked.Increment(ref progress.FilesDone);
        }
        var unrecorded = repo.Storage.List("", recursive: true).Count(p => Storage.ChecksummedStorage.IsTracked(p) && !sums.ContainsKey(p));
        if (unrecorded > 0)
            progress.Info($"Файлів без запису в SHA256SUMS: {unrecorded} (записані до появи обліку або під час перерваного бекапу). " +
                          "Їх можна додати кнопкою «Записати суми наявних файлів».");
        return (hashed, unrecorded, cloud);
    }
}

/// <summary>Які знімки лишити: N останніх + по одному на день / тиждень / місяць (найновіший у кожному періоді).</summary>
public static class Retention
{
    public static HashSet<string> SelectToKeep(IReadOnlyList<string> names, RetentionPolicy p)
    {
        var ordered = names.OrderByDescending(n => n, StringComparer.Ordinal).ToList(); // від найновішого
        var keep = new HashSet<string>(ordered.Take(Math.Max(p.KeepLast, 1)));
        void KeepPer(Func<DateTime, string> bucket, int count)
        {
            var buckets = new HashSet<string>();
            foreach (var n in ordered)
            {
                if (buckets.Count >= count) break;
                if (buckets.Add(bucket(Snapshot.TimeFromName(n).ToLocalTime()))) keep.Add(n);
            }
        }
        KeepPer(t => t.ToString("yyyy-MM-dd"), p.KeepDaily);
        KeepPer(t => $"{System.Globalization.ISOWeek.GetYear(t)}-W{System.Globalization.ISOWeek.GetWeekOfYear(t)}", p.KeepWeekly);
        KeepPer(t => t.ToString("yyyy-MM"), p.KeepMonthly);
        return keep;
    }
}

public sealed record PruneResult(int SnapshotsRemoved, int PacksRemoved, int PacksRepacked, long BytesFreed);

/// <summary>
/// Чистка: видалити знімки поза політикою, потім пакети, в яких не лишилось потрібних блоків.
/// Пакети, де живих блоків менше половини, перепаковуються.
/// Безпечний порядок: нові пакети і новий індекс записуються ДО видалення старих —
/// обрив посередині лишає зайві файли, але не втрачає даних.
/// </summary>
public sealed class PruneEngine(Repository repo, BackupProgress progress)
{
    /// <param name="allowRepack">Перепакування читає старі пакети — на Google Drive це завантаження. В автоматичному режимі вимкнено.</param>
    public PruneResult Run(RetentionPolicy policy, bool dryRun = false, bool allowRepack = true, CancellationToken ct = default)
    {
        progress.Phase = "Чистка версій";
        var all = Snapshot.List(repo);
        var keep = Retention.SelectToKeep(all, policy);
        var remove = all.Where(n => !keep.Contains(n)).ToList();
        progress.Info($"Знімків {all.Count}: лишаються {keep.Count}, видаляються {remove.Count}.");
        if (dryRun) return new PruneResult(remove.Count, 0, 0, 0);

        foreach (var n in remove) repo.Storage.Delete(RepoPaths.Snapshot(n));
        // Свіжий індекс і точний список його файлів: видалятимемо ЛИШЕ їх. Індекс, який інший ПК
        // допише під час чистки, не зачепиться.
        repo.ReloadIndex();
        var consumedIndexFiles = repo.LoadedIndexFiles.ToList();

        // Живі блоки — ті, на які посилаються знімки, що лишились.
        progress.Phase = "Пошук непотрібних блоків";
        var live = new HashSet<ChunkId>();
        foreach (var n in keep)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var e in Snapshot.Load(repo, n).Entries) live.UnionWith(e.Chunks);
        }

        var packsOnDisk = repo.Storage.List(RepoPaths.Packs, recursive: true)
            .Where(p => p.EndsWith(".pack")).Select(PackWriter.PackIdFromPath).ToHashSet();
        var byPack = repo.Index.GroupBy(kv => kv.Value.PackId).ToDictionary(g => g.Key, g => g.ToList());

        var toDelete = new List<string>();
        var toRepack = new List<string>();
        foreach (var (pack, chunks) in byPack)
        {
            long liveBytes = chunks.Where(c => live.Contains(c.Key)).Sum(c => (long)c.Value.Length);
            long allBytes = chunks.Sum(c => (long)c.Value.Length);
            if (liveBytes == 0) toDelete.Add(pack);
            else if (allowRepack && liveBytes < allBytes / 2) toRepack.Add(pack);
        }
        // Пакети без індексу (обірваний бекап) старші за добу — теж сміття.
        foreach (var orphan in packsOnDisk.Where(p => !byPack.ContainsKey(p)))
        {
            // Свіжі не чіпаємо: можливо, саме зараз інший бекап дописує свій індекс.
            if (repo.Storage.ModifiedUtc(RepoPaths.Pack(orphan)) < DateTime.UtcNow.AddDays(-1)) toDelete.Add(orphan);
        }

        progress.Phase = "Перепакування";
        var writer = new PackWriter(repo);
        var newIndex = new Dictionary<ChunkId, BlobLocation>();
        foreach (var pack in toRepack)
        {
            ct.ThrowIfCancellationRequested();
            var cache = new PackCache(repo, 1);
            foreach (var (id, loc) in byPack[pack].Where(c => live.Contains(c.Key)))
            {
                var data = repo.ReadChunkFromPack(id, loc, cache);
                repo.Index.TryRemove(id, out _); // щоб writer не вважав блок уже наявним
                writer.Add(id, data);
            }
        }
        foreach (var (id, loc) in writer.Finish()) newIndex[id] = loc;

        // Новий консолідований індекс: живі блоки зі старих пакетів, що лишаються, + перепаковані.
        var gone = toDelete.Concat(toRepack).ToHashSet();
        foreach (var (pack, chunks) in byPack)
        {
            if (gone.Contains(pack)) continue;
            foreach (var (id, loc) in chunks) newIndex.TryAdd(id, loc);
        }
        IndexFile.Write(repo, newIndex.Select(kv => (kv.Key, kv.Value)).ToList());
        foreach (var f in consumedIndexFiles) repo.Storage.Delete($"{RepoPaths.Index}/{f}");

        long freed = 0;
        foreach (var pack in gone)
        {
            var path = RepoPaths.Pack(pack);
            if (repo.Storage.Exists(path)) { freed += repo.Storage.Size(path); repo.Storage.Delete(path); }
        }
        repo.ReloadIndex();
        progress.Phase = "Чистку завершено";
        progress.Info($"Видалено знімків {remove.Count}, пакетів {toDelete.Count}, перепаковано {toRepack.Count}, звільнено {Format.Bytes(freed - writer.BytesWritten)}.");
        repo.Checksums.Flush();
        return new PruneResult(remove.Count, toDelete.Count, toRepack.Count, freed - writer.BytesWritten);
    }
}
