using Skhovok.Core.Backup;
using Skhovok.Core.Crypto;
using Skhovok.Core.Repo;
using Skhovok.Core.Settings;

namespace Skhovok.Core.Maintenance;

/// <param name="FilesHashed">Файлів сховища (зашифрованих), звірених за SHA-256 з записаним у момент запису.</param>
/// <param name="FilesVerified">Файлів людини (усіх версій, без повторів), складених із блоків і звірених за Купиною-512 і розміром.</param>
/// <param name="PackDownloads">Скільки разів завантажено пакети (в ідеалі — по разу на пакет).</param>
public sealed record CheckResult(int Packs, int Chunks, int Snapshots, IReadOnlyList<string> Problems, int FilesHashed = 0, int Unrecorded = 0,
    int CloudVerified = 0, int FilesVerified = 0, long BytesVerified = 0, int PackDownloads = 0)
{
    public bool Ok => Problems.Count == 0;
}

/// <summary>
/// Перевірка сховища.
/// Швидка: усі знімки читаються, кожен їхній блок є в індексі, кожен пакет з індексу існує і має свій розмір,
/// кожен файл із SHA256SUMS є на місці (на Google Drive — ще й MD5 сервера).
/// Повна — те саме, що відновлення, тільки без запису на диск: кожен файл кожної версії складається з блоків
/// (MAC → розшифрування → розпакування → звірка id блоку) і звіряється за розміром і Купиною-512, записаною під
/// час бекапу. Потім — блоки, на які не посилається жоден знімок, і заголовок кожного пакета. Кожен зашифрований
/// файл сховища звіряється з SHA-256 у момент запису; пакет хешується з тих самих байтів, що й розшифровується,
/// тож завантажується один раз (повторно — лише якщо файли різних версій розкидані по багатьох пакетах).
/// Нічого не пишеться на диск: пакети тримаються в пам'яті (до 4 одночасно).
/// </summary>
public sealed class CheckEngine(Repository repo, BackupProgress progress)
{
    private const int PacksInMemory = 4;

    public CheckResult Run(bool full, CancellationToken ct = default)
    {
        var problems = new List<string>();
        void Problem(string p) { problems.Add(p); Interlocked.Increment(ref progress.Errors); progress.Info("ПРОБЛЕМА: " + p); }

        // Пакети з індексу в повній перевірці хешуються пізніше, з тих самих байтів, що розшифровуються.
        var indexedPacks = repo.Index.Values.Select(l => RepoPaths.Pack(l.PackId)).ToHashSet(StringComparer.Ordinal);
        var (hashed, unrecorded, cloud) = CheckFileSums(full, full ? indexedPacks : new HashSet<string>(), Problem, ct);

        progress.Phase = "Перевірка знімків";
        var snapshots = Snapshot.List(repo);
        var loaded = new List<Snapshot>();
        foreach (var name in snapshots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var s = Snapshot.Load(repo, name);
                loaded.Add(s);
                int missing = s.Entries.Sum(e => e.Chunks.Count(c => !repo.Index.ContainsKey(c)));
                if (missing > 0) Problem($"Знімок {name}: {missing} блоків немає в індексі — ці файли не відновляться.");
            }
            catch (Exception ex) when (ex is TamperedException or InvalidDataException or IOException)
            {
                Problem($"Знімок {name} не читається: {ex.Message}");
            }
        }

        progress.Phase = "Перевірка пакетів";
        var byPack = repo.Index.GroupBy(kv => kv.Value.PackId).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        progress.FilesTotal = byPack.Count;
        progress.FilesDone = 0;
        var badPacks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (pack, entries) in byPack)
        {
            ct.ThrowIfCancellationRequested();
            var path = RepoPaths.Pack(pack);
            progress.CurrentFile = path;
            try
            {
                if (!repo.Storage.Exists(path)) { Problem($"Пакета {pack} немає, хоча індекс на нього посилається."); badPacks.Add(pack); }
                else
                {
                    var size = repo.Storage.Size(path);
                    if (entries.Any(kv => kv.Value.Offset + kv.Value.Length > size)) { Problem($"Пакет {pack} обрізаний ({size} байтів)."); badPacks.Add(pack); }
                }
            }
            catch (IOException ex) { Problem($"Пакет {pack}: {ex.Message}"); badPacks.Add(pack); }
            Interlocked.Increment(ref progress.FilesDone);
        }

        if (!full)
        {
            int indexed = repo.Index.Count;
            Finish(problems, $"Перевірено знімків {snapshots.Count}, пакетів {byPack.Count}, блоків {indexed:N0}" +
                             (cloud > 0 ? $", у хмарі за MD5 сервера {cloud:N0}" : "") + $"; проблем {problems.Count}.");
            return new CheckResult(byPack.Count, indexed, snapshots.Count, problems, hashed, unrecorded, cloud);
        }

        var v = VerifyContent(loaded, byPack, badPacks, Problem, ct);
        Finish(problems, $"Перевірено знімків {snapshots.Count}; файлів усіх версій за Купиною-512 {v.Files:N0} ({v.Bytes / 1048576.0:N1} МБ); " +
                         $"пакетів {byPack.Count} (завантажень {v.Downloads}), блоків {v.Chunks:N0}; " +
                         $"зашифрованих файлів за SHA-256 {hashed + v.PacksHashed:N0}" + (cloud > 0 ? $", у хмарі за MD5 сервера {cloud:N0}" : "") +
                         $"; проблем {problems.Count}.");
        return new CheckResult(byPack.Count, v.Chunks, snapshots.Count, problems, hashed + v.PacksHashed, unrecorded, cloud, v.Files, v.Bytes, v.Downloads);
    }

    private void Finish(List<string> problems, string summary)
    {
        progress.CurrentFile = "";
        progress.Phase = problems.Count == 0 ? "Сховище в порядку" : "Знайдено проблеми";
        progress.Info(summary);
    }

    /// <summary>
    /// Повна перевірка вмісту: кожен файл кожної версії — як під час відновлення (Купина-512 і розмір),
    /// потім решта блоків і заголовки пакетів. Пакет, завантажений уперше, звіряється з SHA-256 з SHA256SUMS.
    /// </summary>
    private (int Files, long Bytes, int Chunks, int Downloads, int PacksHashed) VerifyContent(
        List<Snapshot> snapshots, Dictionary<string, List<KeyValuePair<ChunkId, BlobLocation>>> byPack,
        HashSet<string> badPacks, Action<string> problem, CancellationToken ct)
    {
        var sums = repo.Checksums.Sums;
        var hashedPacks = new HashSet<string>(StringComparer.Ordinal);
        var cache = new PackCache(repo, PacksInMemory)
        {
            Loaded = (pack, data) =>
            {
                if (!hashedPacks.Add(pack)) return; // повторне завантаження вже звіреного пакета
                var path = RepoPaths.Pack(pack);
                if (!sums.TryGetValue(path, out var rec)) return; // без запису в SHA256SUMS — лишається MAC кожного блоку
                var actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
                if (actual != rec.Sha256) problem($"Файл {path} відрізняється від записаного (SHA-256 {actual} замість {rec.Sha256}).");
            },
        };

        // Кожен файл людини з усіх версій, без повторів: незмінний файл у сотні версій звіряється один раз.
        var files = new List<(SnapshotEntry Entry, string Version)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in snapshots)
            foreach (var e in s.Entries)
            {
                if (e.Type != EntryType.File) continue;
                if (e.Chunks.Any(c => !repo.Index.ContainsKey(c))) continue; // уже сказано у звірці знімків
                var chunkIds = new byte[e.Chunks.Length * 32];
                for (int i = 0; i < e.Chunks.Length; i++) e.Chunks[i].ToBytes().CopyTo(chunkIds, i * 32);
                var key = $"{e.Size}:{Convert.ToHexString(e.Kupyna512)}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(chunkIds))}";
                if (seen.Add(key)) files.Add((e, s.Name));
            }
        // Спершу — за пакетом і місцем першого блоку: файли з одного пакета йдуть підряд, пакет не витісняється.
        files = files.OrderBy(f => f.Entry.Chunks.Length == 0 ? "" : repo.Index[f.Entry.Chunks[0]].PackId, StringComparer.Ordinal)
                     .ThenBy(f => f.Entry.Chunks.Length == 0 ? 0 : repo.Index[f.Entry.Chunks[0]].Offset).ToList();

        progress.Phase = "Звірка кожного файлу всіх версій за Купиною-512";
        progress.FilesTotal = files.Count;
        progress.FilesDone = 0;
        progress.BytesTotal = files.Sum(f => f.Entry.Size);
        progress.BytesDone = 0;
        var verified = new HashSet<ChunkId>();
        int filesOk = 0;
        long bytesOk = 0;
        foreach (var (e, version) in files)
        {
            ct.ThrowIfCancellationRequested();
            progress.CurrentFile = e.Path;
            var lostPack = e.Chunks.Select(c => repo.Index[c].PackId).FirstOrDefault(badPacks.Contains);
            if (lostPack is not null)
                problem($"Файл «{e.Path}» (версія {version}) не відновиться: пакета {lostPack} немає або він обрізаний.");
            else
            {
                try
                {
                    var kupyna = new IncrementalKupyna(512);
                    long n = 0;
                    foreach (var id in e.Chunks)
                    {
                        ct.ThrowIfCancellationRequested();
                        var data = repo.ReadChunk(id, cache); // MAC + розшифрування + розпакування + звірка id
                        verified.Add(id);
                        kupyna.Update(data);
                        n += data.Length;
                        Interlocked.Add(ref progress.BytesDone, data.Length);
                    }
                    if (n != e.Size)
                        problem($"Файл «{e.Path}» (версія {version}): з блоків складається {n} байтів, а під час бекапу було {e.Size}.");
                    else if (!kupyna.Final().AsSpan().SequenceEqual(e.Kupyna512))
                        problem($"Файл «{e.Path}» (версія {version}): Купина-512 не збігається із записаною під час бекапу.");
                    else { filesOk++; bytesOk += n; }
                }
                catch (Exception ex) when (ex is TamperedException or InvalidDataException or IOException)
                {
                    problem($"Файл «{e.Path}» (версія {version}) не відновиться: {ex.Message}");
                }
            }
            Interlocked.Increment(ref progress.FilesDone);
        }

        // Решта: заголовок кожного пакета і блоки, на які жоден знімок не посилається. Спершу — пакети, що ще в пам'яті.
        progress.Phase = "Заголовки пакетів і решта блоків";
        var cached = cache.Cached;
        var order = cached.Where(byPack.ContainsKey).Concat(byPack.Keys.Where(p => !cached.Contains(p)).Order(StringComparer.Ordinal)).ToList();
        progress.FilesTotal = order.Count;
        progress.FilesDone = 0;
        progress.BytesTotal = 0;
        progress.BytesDone = 0;
        foreach (var pack in order)
        {
            ct.ThrowIfCancellationRequested();
            progress.CurrentFile = RepoPaths.Pack(pack);
            if (badPacks.Contains(pack)) { Interlocked.Increment(ref progress.FilesDone); continue; }
            try
            {
                var data = cache.Pack(pack);
                var header = new Dictionary<ChunkId, BlobLocation>();
                foreach (var (id, loc) in PackWriter.ReadHeader(repo, pack, data)) header.TryAdd(id, loc);
                foreach (var (id, loc) in byPack[pack])
                {
                    if (!header.TryGetValue(id, out var h) || h.Offset != loc.Offset || h.Length != loc.Length)
                        problem($"Пакет {pack}: блок {id} записаний в індексі, але не в заголовку пакета.");
                    if (verified.Contains(id)) continue;
                    try { repo.ReadChunkFromPack(id, loc, cache); verified.Add(id); }
                    catch (Exception ex) when (ex is TamperedException or InvalidDataException) { problem($"Пакет {pack}, блок {id}: {ex.Message}"); }
                }
            }
            catch (Exception ex) when (ex is TamperedException or InvalidDataException or IOException)
            {
                problem($"Пакет {pack}: {ex.Message}");
            }
            Interlocked.Increment(ref progress.FilesDone);
        }
        int packsHashed = hashedPacks.Count(p => sums.ContainsKey(RepoPaths.Pack(p)));
        return (filesOk, bytesOk, verified.Count, cache.Downloads, packsHashed);
    }

    /// <summary>
    /// Звірка файлів сховища з SHA256SUMS. Швидка — лише наявність; повна — читає кожен файл і рахує SHA-256.
    /// Розбіжність означає, що на диску (в хмарі) лежить не те, що Сховок записав.
    /// </summary>
    /// <param name="hashedLater">Файли, чий SHA-256 порахує повна перевірка вмісту (пакети з індексу) — тут не завантажуються.</param>
    private (int Hashed, int Unrecorded, int Cloud) CheckFileSums(bool full, IReadOnlySet<string> hashedLater, Action<string> problem, CancellationToken ct)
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
                if (full && !hashedLater.Contains(path))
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
    /// <summary>Чиї версії чистити.</summary>
    public Origin Origin { get; init; } = Origin.Here;
    /// <summary>Для перевірок: виконується, коли непотрібне вже визначено, але ще не видалено.</summary>
    internal Action? BeforeDelete { get; init; }

    /// <param name="allowRepack">Перепакування читає старі пакети — на Google Drive це завантаження. В автоматичному режимі вимкнено.</param>
    public PruneResult Run(RetentionPolicy policy, bool dryRun = false, bool allowRepack = true, CancellationToken ct = default)
    {
        progress.Phase = "Чистка версій";
        // Свіжий перелік ОБОВ'ЯЗКОВО: знімок, дописаний бекапом за розкладом поки вікно було відкрите,
        // інакше не потрапить у «лишаються», і його пакети підуть під видалення як нічиї.
        repo.Storage.Refresh();
        var all = Snapshot.List(repo);
        // Правило — лише для версій ЦЬОГО ПК. Чужі лишаються всі: у того ПК своє правило, і чистить він сам.
        // Нечитабельний знімок чистять як свій: інакше він застряг би в сховищі назавжди.
        var foreign = all.Where(n => Origins.Of(repo, n) is { } o && !o.Equals(Origin)).ToHashSet(StringComparer.Ordinal);
        var keep = Retention.SelectToKeep(all.Where(n => !foreign.Contains(n)).ToList(), policy);
        keep.UnionWith(foreign);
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
            try { foreach (var e in Snapshot.Load(repo, n).Entries) live.UnionWith(e.Chunks); }
            catch (IOException) when (foreign.Contains(n) && repo.IsGone(RepoPaths.Snapshot(n))) { } // той ПК сам щойно прибрав свою стару версію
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

        BeforeDelete?.Invoke();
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
        // Інший ПК міг тим часом завершити бекап, що спирається на блоки, які ми визнали непотрібними. Тоді нічого не чіпаємо:
        // нові пакети стануть «нічиїми» і приберуться наступного разу.
        repo.Storage.Refresh();
        if (Snapshot.List(repo).Except(keep).Any())
        {
            repo.ReloadIndex();
            progress.Phase = "Чистку відкладено";
            progress.Info("Поки йшла чистка, інший комп'ютер зробив бекап. Місце звільниться наступного разу.");
            repo.Checksums.Flush();
            return new PruneResult(remove.Count, 0, 0, 0);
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
