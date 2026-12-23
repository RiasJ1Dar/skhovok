using System.Text.Json;
using Skhovok.Core.Backup;
using Skhovok.Core.Crypto;
using Skhovok.Core.Repo;
using Skhovok.Core.Restore;
using Skhovok.Core.Settings;

namespace Skhovok.Core.Receive;

/// <summary>Яким файл був, коли його тут востаннє записав Сховок: за цим видно, чи змінила його потім людина.</summary>
public sealed record ReceivedFile(long Size, DateTime ModifiedUtc, string Hash);

/// <summary>Пам'ять про одну отримувану теку. Лежить лише на цьому ПК; втрата не шкодить — файли звіряться за хешем.</summary>
public sealed class ReceiveState
{
    /// <summary>Версія, яку отримано повністю, без помилок і без зупинки сторожа.</summary>
    public string Snapshot { get; set; } = "";
    public DateTime? LastUtc { get; set; }
    public bool LastOk { get; set; }
    public string LastSummary { get; set; } = "";
    /// <summary>Сторож зупинив отримання цієї версії: яка вона і чому. Порожньо — не зупиняв.</summary>
    public string HeldSnapshot { get; set; } = "";
    public string Hold { get; set; } = "";
    /// <summary>Лежить окремим файлом поруч: для підсумку на екрані сотні тисяч рядків не потрібні.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, ReceivedFile> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    static string FilesPath(string path) => path + ".files";

    /// <param name="withFiles">false — лише підсумок. Такий стан не можна зберігати: перелік файлів загубився б.</param>
    public static ReceiveState Load(string path, Action<string>? onDamaged = null, bool withFiles = true)
    {
        if (!File.Exists(path)) return new();
        try
        {
            var s = JsonSerializer.Deserialize<ReceiveState>(File.ReadAllBytes(path)) ?? new();
            if (withFiles && File.Exists(FilesPath(path)))
                s.Files = new(JsonSerializer.Deserialize<Dictionary<string, ReceivedFile>>(File.ReadAllBytes(FilesPath(path))) ?? [], StringComparer.OrdinalIgnoreCase);
            return s;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            onDamaged?.Invoke($"{path} пошкоджено, файли звірятимуться заново: {ex.Message}");
            return new();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        void Put(string to, byte[] data)
        {
            var tmp = to + ".tmp-" + Environment.ProcessId;
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, to, overwrite: true);
        }
        Put(FilesPath(path), JsonSerializer.SerializeToUtf8Bytes(Files));
        Put(path, JsonSerializer.SerializeToUtf8Bytes(this));
    }
}

/// <param name="Beside">Версія того ПК лягла поруч із файлом, зміненим тут.</param>
/// <param name="KeptLocal">Змінено лише тут — не чіпали.</param>
/// <param name="Hold">Не null — сторож зупинив отримання, жодного файлу не записано.</param>
public sealed record ReceiveResult(string Snapshot, int Created, int Updated, int Beside, int KeptLocal, int Same, long Bytes,
    IReadOnlyList<SnapshotError> Errors, string? Hold)
{
    public bool Ok => Errors.Count == 0 && Hold is null;
}

/// <summary>
/// Тека іншого ПК — тут: найновіша його версія накладається на теку цього ПК. Лише в один бік і без втрат:
/// видалене там тут лишається; змінене тут не перезаписується — версія того ПК лягає поруч «ім'я (з ПК).розш»;
/// якщо замінити довелося б надто багато файлів (так виглядає робота шифрувальника на тому ПК), не міняється нічого.
/// </summary>
public sealed class ReceiveEngine(Repository repo, BackupProgress progress)
{
    private enum Act { Same, Create, Replace, KeepLocal }
    private sealed record Step(SnapshotEntry Entry, string Key, string Dest, Act Act, long SeenSize, DateTime SeenUtc, bool Beside);

    /// <summary>Скільки файлів одночасно складається зі сховища.</summary>
    private const int Threads = 4;

    /// <param name="source">Назва теки в «Моїх файлах» того ПК — перша частина шляхів у знімку.</param>
    /// <param name="state">Оновлюється на місці, навіть якщо отримання перервано; зберегти його має той, хто кличе.</param>
    /// <param name="allowMass">Людина подивилась і дозволила масову заміну.</param>
    public ReceiveResult Run(Snapshot snap, string source, string targetDir, ReceiveState state, GuardSetting guard, bool allowMass = false, CancellationToken ct = default)
    {
        var prefix = source + "/";
        var entries = snap.Entries.Where(e => e.Path.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (entries.Count == 0 && !snap.Entries.Any(e => e.Path == source))
            throw new InvalidOperationException($"У найновішій копії комп'ютера {snap.Host} немає теки «{source}»: її там прибрали зі списку або перейменували.");

        var root = Path.GetFullPath(targetDir);
        var errors = new List<SnapshotError>();
        void Fail(string path, string why)
        {
            lock (errors) errors.Add(new SnapshotError(path, why));
            Interlocked.Increment(ref progress.Errors);
            progress.Info($"ПОМИЛКА: {path}: {why}");
        }

        // Тек може бути кілька поспіль: лічильники — для кожної свої.
        progress.FilesDone = progress.BytesDone = progress.BytesTotal = 0;
        progress.Phase = $"«{source}» з {snap.Host}: порівнюю з тим, що вже є";
        progress.FilesTotal = entries.Count(e => e.Type == EntryType.File);
        var steps = new List<Step>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var theirNames = entries.Select(e => e.Path[prefix.Length..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries.Where(e => e.Type == EntryType.File))
        {
            ct.ThrowIfCancellationRequested();
            var key = e.Path[prefix.Length..];
            Interlocked.Increment(ref progress.FilesDone);
            // Теки з розрізненням регістру (WSL): «Файл» і «файл» тут лягли б один на одного.
            if (!keys.Add(key)) { Fail(e.Path, "тут уже є файл із такою ж назвою, що відрізняється лише великими літерами."); continue; }
            try
            {
                var step = Decide(e, key, FileWriter.Target(root, key), state, beside: false, ct);
                if (step is null)
                {
                    var besideKey = BesideKey(key, snap.Host);
                    if (theirNames.Contains(besideKey)) { Fail(e.Path, $"змінено і тут, і там, а назва «{besideKey}» уже зайнята."); continue; }
                    step = Decide(e, besideKey, FileWriter.Target(root, besideKey), state, beside: true, ct)
                           // Змінили й файл, що лежить поруч: не плодити третього, обидва лишаються за людиною.
                           ?? new Step(e, key, "", Act.KeepLocal, 0, default, false);
                }
                steps.Add(step);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { Fail(e.Path, ex.Message); }
        }

        var work = steps.Where(s => s.Act is Act.Create or Act.Replace).ToList();
        int existing = steps.Count(s => s.Act != Act.Create), replace = work.Count(s => s.Act == Act.Replace);
        int kept = steps.Count(s => s.Act == Act.KeepLocal), same = steps.Count(s => s.Act == Act.Same);
        ReceiveResult Result(int created, int updated, int beside, long bytes, string? hold) =>
            new(snap.Name, created, updated, beside, kept, same, bytes, errors.OrderBy(x => x.Path, StringComparer.Ordinal).ToList(), hold);

        // Файли того ПК міг зіпсувати вірус. Там стереже ChangeGuard, але копія вже в сховищі — цілі файли тут не віддаємо.
        if (!allowMass && guard.Enabled && existing >= guard.MinFiles && replace * 100L >= (long)guard.ThresholdPercent * existing)
        {
            var hold = $"на комп'ютері {snap.Host} змінилося {replace:N0} з {existing:N0} файлів";
            progress.Info($"Отримання теки «{source}» зупинено: {hold}. Файли тут не змінено.");
            return Result(0, 0, 0, 0, hold);
        }

        EnsureSpace(root, work.Sum(s => s.Entry.Size));
        Directory.CreateDirectory(root);
        foreach (var d in entries.Where(e => e.Type == EntryType.Directory))
        {
            try { Directory.CreateDirectory(FileWriter.Target(root, d.Path[prefix.Length..])); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { Fail(d.Path, ex.Message); }
        }

        progress.Phase = $"«{source}» з {snap.Host}: отримую файли";
        progress.FilesDone = 0;
        progress.FilesTotal = work.Count;
        progress.BytesTotal = work.Sum(s => s.Entry.Size);
        int createdN = 0, updatedN = 0, besideN = 0;
        long bytesN = 0;
        var cache = new PackCache(repo, maxPacks: 6);
        var ordered = work.OrderBy(s => s.Entry.Chunks.Length > 0 && repo.Index.TryGetValue(s.Entry.Chunks[0], out var l) ? l.PackId : "", StringComparer.Ordinal).ToList();
        Parallel.ForEach(ordered, new ParallelOptions { MaxDegreeOfParallelism = Threads, CancellationToken = ct }, s =>
        {
            progress.CurrentFile = s.Dest;
            try
            {
                FileWriter.Write(repo, s.Entry, s.Dest, cache, progress, (tmp, dest) => Commit(s, tmp, dest), ct);
                Record(state, s.Key, s.Dest, s.Entry);
                if (s.Beside)
                {
                    Interlocked.Increment(ref besideN);
                    progress.Info($"Змінено і тут, і там — версія того комп'ютера лежить поруч: {s.Dest}");
                }
                else if (s.Act == Act.Create) Interlocked.Increment(ref createdN);
                else Interlocked.Increment(ref updatedN);
                Interlocked.Add(ref bytesN, s.Entry.Size);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TamperedException or KeyNotFoundException or InvalidDataException)
            {
                Fail(s.Entry.Path, ex.Message);
            }
            finally { Interlocked.Increment(ref progress.FilesDone); }
        });
        return Result(createdN, updatedN, besideN, bytesN, null);
    }

    /// <summary>Що робити з файлом. null — змінено і тут, і там: версію того ПК треба класти поруч.</summary>
    private static Step? Decide(SnapshotEntry e, string key, string dest, ReceiveState state, bool beside, CancellationToken ct)
    {
        if (Directory.Exists(dest)) throw new IOException("тут уже є тека з такою назвою.");
        var file = new FileInfo(dest);
        if (!file.Exists) return new Step(e, key, dest, Act.Create, 0, default, beside);
        Step As(Act act) => new(e, key, dest, act, file.Length, file.LastWriteTimeUtc, beside);

        ReceivedFile? rec;
        lock (state.Files) state.Files.TryGetValue(key, out rec);
        var theirs = Convert.ToBase64String(e.Kupyna512);
        if (rec is not null && rec.Hash == theirs && rec.Size == file.Length && rec.ModifiedUtc == file.LastWriteTimeUtc) return As(Act.Same);

        // Даті не віримо, коли йдеться про заміну: чи це справді той файл, що ми поклали, каже лише хеш.
        var here = HashOf(dest, ct);
        if (here == theirs)
        {
            lock (state.Files) state.Files[key] = new ReceivedFile(file.Length, file.LastWriteTimeUtc, theirs);
            return As(Act.Same);
        }
        if (rec is not null && here == rec.Hash) return As(Act.Replace);
        if (rec is not null && rec.Hash == theirs) return As(Act.KeepLocal);
        return null;
    }

    private static void Commit(Step s, string tmp, string dest)
    {
        if (s.Act == Act.Create) { File.Move(tmp, dest, overwrite: false); return; } // з'явився, поки завантажували, — помилка, а не затирання
        var now = new FileInfo(dest);
        if (now.Exists && (now.Length != s.SeenSize || now.LastWriteTimeUtc != s.SeenUtc))
            throw new IOException("файл змінили тут, поки завантажувалась нова версія; наступного разу розберуся.");
        if (now.Exists && now.IsReadOnly) now.IsReadOnly = false; // інакше Windows не дасть замінити
        File.Move(tmp, dest, overwrite: true);
    }

    // Дата — яка вийшла на диску, а не зі знімка: FAT і exFAT округлюють її до 2 секунд.
    private static void Record(ReceiveState state, string key, string dest, SnapshotEntry e)
    {
        var f = new FileInfo(dest);
        lock (state.Files) state.Files[key] = new ReceivedFile(f.Length, f.LastWriteTimeUtc, Convert.ToBase64String(e.Kupyna512));
    }

    private static string HashOf(string path, CancellationToken ct)
    {
        var kupyna = new IncrementalKupyna(512);
        var buf = new byte[1 << 20];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        for (int n; (n = fs.Read(buf)) > 0;) { ct.ThrowIfCancellationRequested(); kupyna.Update(buf.AsSpan(0, n)); }
        return Convert.ToBase64String(kupyna.Final());
    }

    /// <summary>«Тека/звіт.docx» → «Тека/звіт (з НОУТБУК).docx».</summary>
    public static string BesideKey(string key, string host)
    {
        var safe = string.Concat(host.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var slash = key.LastIndexOf('/') + 1;
        var name = key[slash..];
        var dot = name.LastIndexOf('.');
        return key[..slash] + (dot > 0 ? $"{name[..dot]} (з {safe}){name[dot..]}" : $"{name} (з {safe})");
    }

    private static void EnsureSpace(string root, long need)
    {
        if (need == 0 || Path.GetPathRoot(root) is not { Length: > 0 } drive || drive.StartsWith(@"\\", StringComparison.Ordinal)) return; // мережева тека: місця не спитати
        var free = new DriveInfo(drive).AvailableFreeSpace;
        if (free < need + (64L << 20))
            throw new IOException($"На диску {drive} замало місця: треба {Format.Bytes(need)}, вільно {Format.Bytes(free)}. Файли тут не змінено.");
    }
}
