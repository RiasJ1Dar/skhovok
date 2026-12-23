using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Skhovok.Core.Backup;
using Skhovok.Core.Maintenance;
using Skhovok.Core.Repo;
using Skhovok.Core.Restore;
using Skhovok.Core.Settings;
using Skhovok.Core.Storage;

namespace Skhovok.App;

/// <summary>
/// <c>Skhovok.exe selftest [--local] [--size МБ] [--copy-from ТЕКА]… [--keep]</c> — наскрізна перевірка всього
/// шляху користувача на СПРАВЖНЬОМУ сховищі: окрема тека «Skhovok-selftest» у Google Drive (або тимчасова
/// тека з <c>--local</c>).
/// <para>
/// Дані: згенеровані (кирилиця, вкладені теки, порожні файл і тека, дублікат, великі файли на кілька пакетів)
/// або, з <c>--copy-from</c>, КОПІЇ справжніх тек. Оригінали лише читаються — у тимчасову теку самоперевірки,
/// без *.exe/*.dll (антивірус при читанні може знищити «підозрілий» оригінал); усе далі — тільки з копіями.
/// </para>
/// <para>
/// Кроки: створення сховища → бекап → швидка і повна перевірка → зміни (у т.ч. «тиха», без зміни дати) →
/// бекап зі звіркою хешів → втрата локальних даних → «новий ПК» з паролем → відновлення останньої і
/// попередньої версії та одного файлу → ключ відновлення → чистка → підміна байта в хмарі помічена.
/// Кожне відновлення звіряється НЕЗАЛЕЖНО: SHA-256 кожного файлу.
/// </para>
/// Наприкінці тека в Google Drive іде в кошик (повернути можна 30 днів), тимчасові файли видаляються;
/// <c>--keep</c> лишає все. При провалі теж лишає — для розбору. Код виходу: 0 — усе OK, 1 — є провали.
/// </summary>
internal static class SelfTestCommand
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    public const string DriveFolder = "Skhovok-selftest";
    const string GeneratedName = "Тест";
    static readonly string[] NeverCopy = [".exe", ".dll"];

    sealed class Report
    {
        public int Fails;
        readonly Stopwatch _total = Stopwatch.StartNew();
        public void Step(string title) => Console.WriteLine($"{Environment.NewLine}── {title}  [{_total.Elapsed:hh\\:mm\\:ss}]");
        public void Info(string s) => Console.WriteLine("      " + s);
        public void Check(bool ok, string what)
        {
            Console.WriteLine((ok ? "OK    " : "FAIL  ") + what);
            if (!ok) Fails++;
        }
    }

    public static int Run(string[] args)
    {
        AttachConsole(-1);
        Console.OutputEncoding = Encoding.UTF8;
        bool local = args.Contains("--local"), keep = args.Contains("--keep");
        int sizeMb = 140;
        var si = Array.IndexOf(args, "--size");
        if (si >= 0 && si + 1 < args.Length && int.TryParse(args[si + 1], out var s) && s >= 10) sizeMb = s;
        var copyFrom = args.Select((a, i) => (a, i)).Where(x => x.a == "--copy-from" && x.i + 1 < args.Length)
                           .Select(x => args[x.i + 1]).ToList();

        var work = Path.Combine(Path.GetTempPath(), $"skhovok-selftest-{DateTime.Now:yyyyMMdd-HHmmss}");
        var r = new Report();
        try
        {
            RunAll(r, work, local, sizeMb, copyFrom, keep);
        }
        catch (Exception ex)
        {
            r.Check(false, "збій: " + ex.Message);
            Console.WriteLine(ex);
            Log.Write("selftest: збій — " + ex);
        }
        if (!keep && r.Fails == 0)
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
        else Console.WriteLine($"{Environment.NewLine}Тимчасові файли лишено для розбору: {work}");

        Console.WriteLine(r.Fails == 0 ? $"{Environment.NewLine}САМОПЕРЕВІРКА ПРОЙДЕНА." : $"{Environment.NewLine}ПРОВАЛІВ: {r.Fails}.");
        var what = copyFrom.Count > 0 ? $"копії {copyFrom.Count} тек" : $"{sizeMb} МБ згенерованих";
        Log.Write($"selftest ({(local ? "локальна тека" : "Google Drive")}, {what}): " + (r.Fails == 0 ? "OK" : $"провалів {r.Fails}"));
        return r.Fails == 0 ? 0 : 1;
    }

    static IStorage OpenStorage(bool local, string work) =>
        local ? new FolderStorage(Path.Combine(work, "сховище")) : StorageLocation.Open(GoogleDriveStorage.Scheme + DriveFolder);

    static void RunAll(Report r, string work, bool local, int sizeMb, List<string> copyFrom, bool keep)
    {
        var data = Path.Combine(work, "дані");
        var sw = Stopwatch.StartNew();
        var password = "selftest-" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        bool generated = copyFrom.Count == 0;

        // ── 0. Підготовка ───────────────────────────────────────
        r.Step("Підготовка");
        var storage = OpenStorage(local, work);
        r.Info("Сховище: " + storage.Description);
        if (storage.List("", recursive: true).Count > 0)
        {
            if (storage is not GoogleDriveStorage old) throw new InvalidOperationException("Тестова тека не порожня.");
            old.TrashWholeStorage(); // залишок попереднього прогону — у кошик
            r.Info("Залишок попередньої самоперевірки перенесено в кошик.");
            (storage as IDisposable)?.Dispose();
            storage = OpenStorage(local, work);
        }
        long total, dupSize = 0;
        if (generated)
        {
            (total, dupSize) = Generate(Path.Combine(data, GeneratedName), sizeMb);
            r.Info($"Згенеровано {Format.Bytes(total)} тестових даних.");
        }
        else
        {
            total = 0;
            foreach (var src0 in copyFrom)
            {
                sw.Restart();
                var (files, bytes, skipped) = CopyTree(src0, Path.Combine(data, Path.GetFileName(Path.TrimEndingDirectorySeparator(src0))));
                total += bytes;
                r.Info($"Копія «{src0}»: файлів {files}, {Format.Bytes(bytes)}, пропущено (*.exe/*.dll або зайняті): {skipped} ({sw.Elapsed.TotalSeconds:F0} с). Оригінал лише прочитано.");
            }
        }
        var manifest1 = Manifest(data);
        var sources = Directory.GetDirectories(data).Order(StringComparer.Ordinal)
            .Select(d => new SourceSetting { Name = Path.GetFileName(d), Path = d, Profile = SourceProfile.Documents }).ToList();
        r.Info($"Джерел: {sources.Count}, файлів {manifest1.Count}, {Format.Bytes(total)}. Далі — лише з копіями.");

        // ── 1. Створення сховища ────────────────────────────────
        r.Step("Створення сховища (Argon2id з робочими параметрами)");
        sw.Restart();
        var (repo, recovery) = Repository.Create(storage, password);
        r.Check(Repository.IsRepository(repo.Checksums.Inner), $"сховище створено за {sw.Elapsed.TotalSeconds:F1} с");

        // ── 2. Перший бекап ─────────────────────────────────────
        r.Step("Бекап №1");
        var cache = FileCache.InMemory();
        var p1 = new BackupProgress();
        sw.Restart();
        var s1 = new BackupEngine(repo, cache, p1).Run(sources);
        var secs = Math.Max(0.001, sw.Elapsed.TotalSeconds);
        r.Check(s1.IsComplete && s1.FileCount == manifest1.Count, $"знімок {s1.Name}: файлів {s1.FileCount}/{manifest1.Count}, помилок {s1.Errors.Count}");
        foreach (var e in s1.Errors.Take(5)) r.Info($"помилка: {e.Path}: {e.Message}");
        r.Info($"Прочитано {Format.Bytes(total)}, нових даних {Format.Bytes(s1.NewBytes)}, вивантажено {Format.Bytes(s1.UploadedBytes)} " +
               $"за {secs:F1} с — {s1.UploadedBytes / secs / 1e6:F1} МБ/с (з шифруванням і стисненням).");
        r.Check(s1.NewBytes <= total - dupSize + 64 * 1024, "однакове не залито вдруге (нових даних не більше, ніж файлів)");

        // ── 3. Перевірки ────────────────────────────────────────
        r.Step("Перевірка цілісності сховища");
        var quick = new CheckEngine(repo, new BackupProgress()).Run(full: false);
        r.Check(quick.Ok, $"швидка: пакетів {quick.Packs}, проблем {quick.Problems.Count}" +
                          (local ? "" : $", файлів звірено з MD5, який порахував Google: {quick.CloudVerified}"));
        if (!local) r.Check(quick.CloudVerified > 0, "MD5 Google звірено для всіх файлів сховища");
        sw.Restart();
        var full = new CheckEngine(repo, new BackupProgress()).Run(full: true);
        r.Check(full.Ok && full.FilesHashed > 0, $"повна: SHA-256 файлів сховища {full.FilesHashed}, блоків розшифровано {full.Chunks}, проблем {full.Problems.Count} ({sw.Elapsed.TotalSeconds:F1} с)");
        r.Check(full.FilesVerified > 0 && full.FilesVerified <= s1.FileCount,
                $"повна: файлів складено з блоків і звірено за Купиною-512 {full.FilesVerified} (різних за вмістом із {s1.FileCount}), {Format.Bytes(full.BytesVerified)}");
        r.Check(full.PackDownloads == full.Packs, $"повна: кожен пакет завантажено один раз ({full.PackDownloads} завантажень на {full.Packs} пакетів)");
        foreach (var pr in full.Problems.Take(5)) r.Info("проблема: " + pr);

        // ── 4. Зміни на «ПК» і бекап зі звіркою хешів ───────────
        r.Step("Зміни на ПК → бекап №2 зі звіркою хешів");
        var nonEmpty = manifest1.Keys.Where(k => new FileInfo(Full(data, k)).Length > 0).Order(StringComparer.Ordinal).ToList();
        var appended = nonEmpty[0];
        var deleted = nonEmpty[1];
        var quietKey = nonEmpty.Skip(2).Where(k => new FileInfo(Full(data, k)).Length >= 4096)
            .OrderByDescending(k => new FileInfo(Full(data, k)).Length).First();
        File.AppendAllText(Full(data, appended), "\nДописано самоперевіркою після першого бекапу.\n");
        File.WriteAllText(Path.Combine(sources[0].Path, "selftest-новий документ.txt"), "Цього файлу не було в першому бекапі.\n");
        File.Delete(Full(data, deleted));
        var quiet = Full(data, quietKey);
        var mtime = File.GetLastWriteTimeUtc(quiet);
        using (var fs = new FileStream(quiet, FileMode.Open, FileAccess.ReadWrite))
        {
            fs.Position = fs.Length / 2;
            var b = fs.ReadByte();
            fs.Position = fs.Length / 2;
            fs.WriteByte((byte)(b ^ 0x5A));
        }
        File.SetLastWriteTimeUtc(quiet, mtime); // вміст інший, а дата й розмір ті самі
        var manifest2 = Manifest(data);
        r.Info($"Дописано: {appended}; додано новий файл; видалено: {deleted}; «тихо» змінено (дата й розмір ті самі): {quietKey}.");
        var p2 = new BackupProgress();
        sw.Restart();
        var s2 = new BackupEngine(repo, cache, p2) { VerifyHashes = true }.Run(sources);
        r.Check(s2.IsComplete && s2.FileCount == manifest2.Count, $"знімок {s2.Name}: файлів {s2.FileCount}/{manifest2.Count} ({sw.Elapsed.TotalSeconds:F1} с; перечитано всі {Format.Bytes(total)})");
        r.Check(p2.SilentChanges == 1, $"звірка хешів знайшла тиху зміну: {p2.SilentChanges} (очікувано 1)");
        r.Check(s2.UploadedBytes < 40L * 1024 * 1024, $"незмінене не вивантажено вдруге: вивантажено {Format.Bytes(s2.UploadedBytes)}");

        // ── 5. Втрата ───────────────────────────────────────────
        r.Step("Втрата: локальні копії видалено, сховище відкривається як на новому ПК");
        repo.Dispose();
        (storage as IDisposable)?.Dispose();
        Directory.Delete(data, true);
        r.Check(!Directory.Exists(data), "локальних копій більше немає");
        var storage2 = OpenStorage(local, work);
        r.Check(ThrowsOnOpen(storage2, password + "x"), "хибний пароль не відкриває сховище");
        using var repo2 = Repository.OpenWithPassword(storage2, password);
        var snaps = Snapshot.List(repo2);
        r.Check(snaps.Count == 2, $"у сховищі {snaps.Count} версії (очікувано 2)");

        // ── 6. Відновлення ──────────────────────────────────────
        r.Step("Відновлення");
        var latest = Snapshot.Load(repo2, snaps[^1]);
        var prev = Snapshot.Load(repo2, snaps[^2]);
        RestoreAndCompare(r, repo2, latest, Path.Combine(work, "відновлено-останнє"), manifest2,
            "остання версія = стан перед втратою (SHA-256 кожного файлу)", checkEmptyDir: generated);
        RestoreAndCompare(r, repo2, prev, Path.Combine(work, "відновлено-попереднє"), manifest1,
            "відкат: попередня версія = стан першого бекапу (видалений файл є, тиха зміна відкочена)", checkEmptyDir: false);

        var out3 = Path.Combine(work, "відновлено-один-файл");
        var res3 = new RestoreEngine(repo2, new BackupProgress()).Run(prev, out3, deleted);
        var oneFile = Full(out3, deleted);
        r.Check(res3.Ok && res3.Files == 1 && File.Exists(oneFile) && Hash(oneFile) == manifest1[deleted],
            $"один видалений файл відновлено окремо, SHA-256 збігається: {deleted}");

        // ── 7. Ключ відновлення ─────────────────────────────────
        r.Step("Забутий пароль: ключ відновлення");
        using (var repo3 = Repository.OpenWithRecoveryCode(storage2, recovery))
            r.Check(Snapshot.List(repo3).Count == 2, "ключ відновлення відкриває сховище, обидві версії на місці");

        // ── 7а. Автоматична чистка ──────────────────────────────
        // Обидві версії — цього тижня, тож за політикою «цей + минулий тиждень» лишається лише найновіша.
        r.Step("Чистка старих версій (як після бекапу за розкладом)");
        var filesBefore = repo2.Storage.List("", recursive: true).Count;
        sw.Restart();
        var pruned = new PruneEngine(repo2, new BackupProgress()).Run(new RetentionPolicy(), allowRepack: false);
        var after = Snapshot.List(repo2);
        r.Check(pruned.SnapshotsRemoved == 1 && after.Count == 1 && after[0] == snaps[^1],
            $"видалено версій {pruned.SnapshotsRemoved}, лишилась найновіша; пакетів видалено {pruned.PacksRemoved}, файлів у сховищі {filesBefore} → {repo2.Storage.List("", recursive: true).Count} ({sw.Elapsed.TotalSeconds:F1} с)");
        var fullAfter = new CheckEngine(repo2, new BackupProgress()).Run(full: true);
        r.Check(fullAfter.Ok, $"після чистки повна перевірка чиста: проблем {fullAfter.Problems.Count}");
        RestoreAndCompare(r, repo2, Snapshot.Load(repo2, after[0]), Path.Combine(work, "відновлено-після-чистки"), manifest2,
            "після чистки остання версія відновлюється повністю", checkEmptyDir: false);

        // ── 7б. Шифрувальник ────────────────────────────────────
        // ПК «заражено»: 60% файлів (найменші — щоб не вивантажувати зайвого) переписано випадковими байтами.
        r.Step("Шифрувальник: масова зміна файлів → тривога, стара версія вціліла");
        var calm = ChangeGuard.Evaluate(prev, latest, new GuardSetting { MinFiles = 10 });
        r.Check(!calm.Suspicious, $"звичайні зміни бекапу №2 — без тривоги: {calm.Summary}");
        var infected = Path.Combine(work, "заражений-ПК");
        var resInf = new RestoreEngine(repo2, new BackupProgress()).Run(latest, infected);
        r.Check(resInf.Ok, $"стан ПК перед зараженням відтворено: файлів {resInf.Files}");
        var victims = Directory.EnumerateFiles(infected, "*", SearchOption.AllDirectories)
            .Select(f => new FileInfo(f)).Where(f => f.Length > 0).OrderBy(f => f.Length).ToList();
        victims = victims.Take(victims.Count * 6 / 10).ToList();
        foreach (var v in victims) File.WriteAllBytes(v.FullName, RandomNumberGenerator.GetBytes((int)v.Length));
        var infSources = Directory.GetDirectories(infected).Order(StringComparer.Ordinal)
            .Select(d => new SourceSetting { Name = Path.GetFileName(d), Path = d }).ToList();
        sw.Restart();
        var s3 = new BackupEngine(repo2, FileCache.InMemory(), new BackupProgress()).Run(infSources);
        var alarm = ChangeGuard.Evaluate(latest, s3, new GuardSetting { MinFiles = 10 });
        r.Check(alarm.Suspicious, $"«зашифровано» {victims.Count} файлів → тривога: {alarm.Summary} ({sw.Elapsed.TotalSeconds:F1} с)");
        // Як у бекапі за розкладом: при тривозі чистка не запускається — неушкоджена версія лишається.
        var versions = Snapshot.List(repo2);
        r.Check(versions.Contains(latest.Name) && versions.Contains(s3.Name), $"чистку пропущено: версій {versions.Count}, неушкоджена на місці");
        RestoreAndCompare(r, repo2, Snapshot.Load(repo2, latest.Name), Path.Combine(work, "відновлено-до-зараження"), manifest2,
            "відкат до версії перед зараженням: усі файли цілі", checkEmptyDir: false);
        TryDelete(infected);

        // ── 7в. Друга копія ─────────────────────────────────────
        r.Step("Друга копія сховища на іншому носії");
        var mirrorDir = Path.Combine(work, "друга-копія");
        sw.Restart();
        var mr = RepoMirror.Sync(repo2.Checksums, new FolderStorage(mirrorDir), new BackupProgress());
        var mSecs = Math.Max(0.001, sw.Elapsed.TotalSeconds);
        r.Check(mr.Copied == mr.Files && mr.Files > 0,
            $"скопійовано {mr.Copied}/{mr.Files} файлів, {Format.Bytes(mr.BytesCopied)} за {mSecs:F1} с ({mr.BytesCopied / mSecs / 1e6:F1} МБ/с), кожен звірено за SHA-256");
        r.Check(RepoMirror.Sync(repo2.Checksums, new FolderStorage(mirrorDir), new BackupProgress()).Copied == 0, "повторне оновлення без змін нічого не копіює");
        using (var mirror = Repository.OpenWithPassword(new FolderStorage(mirrorDir), password))
        {
            r.Check(Snapshot.List(mirror).SequenceEqual(Snapshot.List(repo2)), "копія відкривається тим самим паролем, версії ті самі");
            var mFull = new CheckEngine(mirror, new BackupProgress()).Run(full: true);
            r.Check(mFull.Ok, $"повна перевірка копії: SHA-256 файлів {mFull.FilesHashed}, проблем {mFull.Problems.Count}");
            RestoreAndCompare(r, mirror, Snapshot.Load(mirror, latest.Name), Path.Combine(work, "відновлено-з-копії"), manifest2,
                "відновлення з другої копії без Google Drive", checkEmptyDir: false);
        }
        TryDelete(mirrorDir);

        // ── 7г. Другий ПК ───────────────────────────────────────
        // Окреме підключення до того самого сховища — як інший комп'ютер зі своєю текою.
        r.Step("Другий ПК: його тека з'являється тут, а версії одне одному не заважають");
        var laptop = new Origin("SELFTEST-LAPTOP", "selftest");
        var there = Path.Combine(work, "другий-ПК");
        var hereDir = Path.Combine(work, "отримано-з-другого-ПК");
        for (int i = 0; i < 12; i++)
        {
            var f = Path.Combine(there, i % 3 == 0 ? "Вкладена тека" : "", $"документ {i}.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllBytes(f, RandomNumberGenerator.GetBytes(20_000 + i * 7_000));
        }
        SourceSetting[] thereSrc = [new() { Name = "Тека ноутбука", Path = there }];
        var mineBefore = Snapshot.List(repo2);
        var storageB = OpenStorage(local, work);
        using (var repoB = Repository.OpenWithPassword(storageB, password))
        {
            Snapshot BackupB() { repoB.ReloadIndex(); return new BackupEngine(repoB, FileCache.InMemory(), new BackupProgress()) { Origin = laptop }.Run(thereSrc); }
            var state = new Core.Receive.ReceiveState();
            Core.Receive.ReceiveResult Get()
            {
                repo2.ReloadIndex();
                return new Core.Receive.ReceiveEngine(repo2, new BackupProgress()).Run(Snapshot.Load(repo2, Origins.LatestOf(repo2, laptop)!), thereSrc[0].Name, hereDir, state, new GuardSetting());
            }
            bool SameTrees(params string[] except) => Manifest(there).All(kv => except.Contains(Path.GetFileName(kv.Key)) || Manifest(hereDir).TryGetValue(kv.Key, out var h) && h == kv.Value);

            sw.Restart();
            BackupB();
            var g1 = Get();
            r.Check(g1.Ok && g1.Created == 12 && SameTrees(), $"отримано {g1.Created}/12 файлів, SHA-256 кожного збігається ({sw.Elapsed.TotalSeconds:F1} с)");
            var g2 = Get();
            r.Check(g2.Ok && g2.Same == 12 && g2.Bytes == 0, "повторне отримання нічого не завантажує");

            File.WriteAllText(Path.Combine(there, "документ 1.bin"), "змінено на другому ПК");
            File.WriteAllText(Path.Combine(there, "документ 2.bin"), "змінено на другому ПК");
            File.WriteAllText(Path.Combine(hereDir, "документ 2.bin"), "змінено і тут");
            File.Delete(Path.Combine(there, "документ 4.bin"));
            BackupB();
            var g3 = Get();
            r.Check(g3.Ok && g3.Updated == 1 && g3.Beside == 1 && SameTrees("документ 2.bin"), $"оновлено {g3.Updated}, поруч зі зміненим тут — {g3.Beside}");
            r.Check(File.ReadAllText(Path.Combine(hereDir, "документ 2.bin")) == "змінено і тут" && File.Exists(Path.Combine(hereDir, "документ 4.bin")),
                "правку цього ПК не затерто, видалене там лишилося тут");

            var prB = new PruneEngine(repoB, new BackupProgress()) { Origin = laptop }.Run(new RetentionPolicy { KeepLast = 1, KeepWeekly = 0 }, allowRepack: false);
            repo2.ReloadIndex();
            r.Check(prB.SnapshotsRemoved == 1 && mineBefore.All(Snapshot.List(repo2).Contains), "чистка на другому ПК прибрала лише його стару версію");
            var both = new CheckEngine(repo2, new BackupProgress()).Run(full: true);
            r.Check(both.Ok, $"повна перевірка сховища двох ПК: проблем {both.Problems.Count}");
        }
        (storageB as IDisposable)?.Dispose();
        TryDelete(there);
        TryDelete(hereDir);

        // ── 8. Підміна в хмарі ──────────────────────────────────
        r.Step("Підміна одного байта в сховищі має бути помічена");
        var inner = repo2.Checksums.Inner;
        // Блок, на який посилається остання версія, — у найменшому з таких пакетів (менше перезаливати).
        var target = latest.Entries.Where(e => e.Type == EntryType.File && e.Chunks.Length > 0)
            .Select(e => (Entry: e, Loc: repo2.Index[e.Chunks[0]]))
            .OrderBy(x => inner.Size(RepoPaths.Pack(x.Loc.PackId))).First();
        var pack = RepoPaths.Pack(target.Loc.PackId);
        var pb = inner.ReadAll(pack);
        pb[target.Loc.Offset + 10] ^= 0x01; // усередині зашифрованого блоку → автентичність не пройде
        r.Info($"Змінено 1 байт у пакеті {target.Loc.PackId} (блок файлу {target.Entry.Path}).");
        inner.WriteAll(pack, pb, overwrite: true); // повз облік сум — як зловмисник або збій носія
        (storage2 as IDisposable)?.Dispose();
        var storage4 = OpenStorage(local, work);
        using (var repo4 = Repository.OpenWithPassword(storage4, password))
        {
            var q4 = new CheckEngine(repo4, new BackupProgress()).Run(full: false);
            if (!local) r.Check(!q4.Ok, $"швидка перевірка помітила підміну без завантаження (MD5 Google ≠ записаному): проблем {q4.Problems.Count}");
            var f4 = new CheckEngine(repo4, new BackupProgress()).Run(full: true);
            r.Check(!f4.Ok, $"повна перевірка помітила підміну: проблем {f4.Problems.Count}");
            var out4 = Path.Combine(work, "відновлено-після-підміни");
            var res4 = new RestoreEngine(repo4, new BackupProgress()).Run(Snapshot.Load(repo4, snaps[^1]), out4);
            r.Check(!res4.Ok, $"відновлення не віддає криві дані мовчки: помилок {res4.Errors.Count}");
            TryDelete(out4);
        }

        // ── 9. Прибирання ───────────────────────────────────────
        r.Step("Прибирання");
        if (storage4 is GoogleDriveStorage g)
        {
            if (keep || r.Fails > 0) r.Info($"Тека «{DriveFolder}» у Google Drive лишається для огляду.");
            else { g.TrashWholeStorage(); r.Info($"Тека «{DriveFolder}» перенесена в кошик Google Drive."); }
        }
        (storage4 as IDisposable)?.Dispose();
    }

    static string Full(string root, string key) => Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar));

    static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Відновити знімок, звірити SHA-256 кожного файлу з очікуваним і одразу прибрати — щоб не тримати гігабайти.</summary>
    static void RestoreAndCompare(Report r, Repository repo, Snapshot snap, string outDir, Dictionary<string, string> expected, string what, bool checkEmptyDir)
    {
        var sw = Stopwatch.StartNew();
        var res = new RestoreEngine(repo, new BackupProgress()).Run(snap, outDir);
        var secs = Math.Max(0.001, sw.Elapsed.TotalSeconds);
        r.Check(res.Ok, $"відновлено {snap.Name}: файлів {res.Files}, {Format.Bytes(res.Bytes)} за {secs:F1} с ({res.Bytes / secs / 1e6:F1} МБ/с), помилок {res.Errors.Count}");
        foreach (var e in res.Errors.Take(5)) r.Info($"помилка: {e.Path}: {e.Message}");
        Compare(r, Manifest(outDir), expected, what);
        if (checkEmptyDir) r.Check(Directory.Exists(Path.Combine(outDir, GeneratedName, "Порожня тека")), "порожня тека відновлена");
        if (r.Fails == 0) TryDelete(outDir);
    }

    static bool ThrowsOnOpen(IStorage st, string password)
    {
        try { using var _ = Repository.OpenWithPassword(st, password); return false; }
        catch (Exception) { return true; }
    }

    /// <summary>
    /// Копія теки: оригінал лише ЧИТАЄТЬСЯ (і файли, відкриті іншими програмами, — ReadWrite-доступ на читання),
    /// дата зміни зберігається. *.exe/*.dll не копіюються: антивірус при читанні може знищити оригінал.
    /// </summary>
    static (int Files, long Bytes, int Skipped) CopyTree(string from, string to)
    {
        var root = Path.GetFullPath(from);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Немає теки: " + root);
        int files = 0, skipped = 0;
        long bytes = 0;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var dir in Directory.EnumerateDirectories(root, "*", opts))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(root, dir)));
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(root, "*", opts))
        {
            if (NeverCopy.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) { skipped++; continue; }
            var dest = Path.Combine(to, Path.GetRelativePath(root, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            try
            {
                using (var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20))
                using (var dst = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
                {
                    src.CopyTo(dst);
                    bytes += dst.Length;
                }
                File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(file));
                files++;
            }
            catch (IOException ex)
            {
                // Файл тримає інша програма без права читання — у копію не потрапляє; кажемо вголос, не ковтаємо.
                if (File.Exists(dest)) File.Delete(dest);
                skipped++;
                Console.WriteLine($"      не скопійовано (зайнятий): {Path.GetRelativePath(root, file)} — {ex.Message}");
            }
        }
        return (files, bytes, skipped);
    }

    /// <summary>Тестове дерево. Повертає загальний розмір і розмір дубліката.</summary>
    static (long Total, long Dup) Generate(string root, int sizeMb)
    {
        void Put(string rel, byte[] bytes)
        {
            var p = Path.Combine(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(p, bytes);
        }
        void PutRandom(string rel, long size)
        {
            var p = Path.Combine(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            using var fs = File.Create(p);
            var buf = new byte[1 << 20];
            for (long left = size; left > 0; left -= buf.Length)
            {
                RandomNumberGenerator.Fill(buf);
                fs.Write(buf, 0, (int)Math.Min(buf.Length, left));
            }
        }
        var rnd = new Random(7624);
        var words = "резервна копія звіт лист тиждень сховище файл хеш Калина Купина відновлення перевірка дані".Split(' ');
        string Text(int n) => string.Join(' ', Enumerable.Range(0, n).Select(_ => words[rnd.Next(words.Length)]));

        Put("Документи/Звіт за листопад.txt", Encoding.UTF8.GetBytes(Text(800)));
        for (int i = 0; i < 40; i++) Put($"Документи/Листи/лист-{i:D2}.txt", Encoding.UTF8.GetBytes(Text(100 + rnd.Next(2000))));
        Put("Порожній файл.txt", []);
        Directory.CreateDirectory(Path.Combine(root, "Порожня тека"));
        PutRandom("Фото/знімок-1.jpg", 3L << 20);
        PutRandom("Фото/знімок-2.jpg", 2L << 20);
        File.Copy(Path.Combine(root, "Фото", "знімок-1.jpg"), Path.Combine(root, "Фото", "копія знімка-1.jpg"));
        long big = Math.Max(4, sizeMb - 8) * (1L << 20);
        PutRandom("Архіви/великий-1.bin", big * 6 / 10);
        PutRandom("Архіви/великий-2.bin", big - big * 6 / 10);
        var total = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        return (total, 3L << 20);
    }

    static string Hash(string file)
    {
        using var fs = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    /// <summary>Відносний шлях (через «/») → SHA-256 кожного файлу теки.</summary>
    static Dictionary<string, string> Manifest(string dir) =>
        Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .ToDictionary(f => Path.GetRelativePath(dir, f).Replace(Path.DirectorySeparatorChar, '/'), Hash, StringComparer.Ordinal)
            : [];

    static void Compare(Report r, Dictionary<string, string> got, Dictionary<string, string> expected, string what)
    {
        var missing = expected.Keys.Except(got.Keys).ToList();
        var extra = got.Keys.Except(expected.Keys).ToList();
        var differ = expected.Keys.Intersect(got.Keys).Where(k => got[k] != expected[k]).ToList();
        r.Check(missing.Count == 0 && extra.Count == 0 && differ.Count == 0,
            $"{what}: файлів {got.Count}/{expected.Count}, бракує {missing.Count}, зайвих {extra.Count}, інший вміст {differ.Count}");
        foreach (var m in missing.Take(3)) r.Info("бракує: " + m);
        foreach (var m in extra.Take(3)) r.Info("зайвий: " + m);
        foreach (var m in differ.Take(3)) r.Info("інший вміст: " + m);
    }
}
