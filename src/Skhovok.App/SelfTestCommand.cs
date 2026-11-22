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
/// <c>Skhovok.exe selftest [--local] [--size МБ] [--keep]</c> — наскрізна перевірка всього шляху користувача
/// на СПРАВЖНЬОМУ сховищі: окрема тека «Skhovok-selftest» у Google Drive (або тимчасова тека з <c>--local</c>).
/// <para>
/// Дані — лише згенеровані (оригінали не чіпаються): кирилиця, вкладені теки, порожні файл і тека, дублікат,
/// великі випадкові файли на кілька пакетів. Кроки: створення сховища → бекап → швидка і повна перевірка →
/// зміни (у т.ч. «тиха», без зміни дати) → бекап зі звіркою хешів → втрата локальних даних → «новий ПК»
/// з паролем → відновлення останньої і попередньої версії та одного файлу → ключ відновлення →
/// підміна байта в хмарі має бути помічена. Кожне відновлення звіряється НЕЗАЛЕЖНО: SHA-256 кожного файлу.
/// </para>
/// Наприкінці тека в Google Drive іде в кошик (повернути можна 30 днів), локальні тимчасові файли видаляються;
/// <c>--keep</c> лишає все. При провалі теж лишає — для розбору. Код виходу: 0 — усе OK, 1 — є провали, 2 — збій.
/// </summary>
internal static class SelfTestCommand
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    public const string DriveFolder = "Skhovok-selftest";
    const string SourceName = "Тест";

    sealed class Report
    {
        public int Fails;
        readonly Stopwatch _total = Stopwatch.StartNew();
        public void Step(string title) => Console.WriteLine($"{Environment.NewLine}── {title}  [{_total.Elapsed:mm\\:ss}]");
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

        var work = Path.Combine(Path.GetTempPath(), $"skhovok-selftest-{DateTime.Now:yyyyMMdd-HHmmss}");
        var r = new Report();
        bool cleanup = false;
        try
        {
            cleanup = RunAll(r, work, local, sizeMb, keep);
        }
        catch (Exception ex)
        {
            r.Check(false, "збій: " + ex.Message);
            Console.WriteLine(ex);
            Log.Write("selftest: збій — " + ex);
        }
        if (cleanup && !keep && r.Fails == 0)
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
        else Console.WriteLine($"{Environment.NewLine}Тимчасові файли лишено для розбору: {work}");

        Console.WriteLine(r.Fails == 0 ? $"{Environment.NewLine}САМОПЕРЕВІРКА ПРОЙДЕНА." : $"{Environment.NewLine}ПРОВАЛІВ: {r.Fails}.");
        Log.Write($"selftest ({(local ? "локальна тека" : "Google Drive")}, {sizeMb} МБ): " + (r.Fails == 0 ? "OK" : $"провалів {r.Fails}"));
        return r.Fails == 0 ? 0 : 1;
    }

    static IStorage OpenStorage(bool local, string work) =>
        local ? new FolderStorage(Path.Combine(work, "сховище")) : StorageLocation.Open(GoogleDriveStorage.Scheme + DriveFolder);

    static bool RunAll(Report r, string work, bool local, int sizeMb, bool keep)
    {
        var data = Path.Combine(work, "дані");
        var sw = Stopwatch.StartNew();
        var password = "selftest-" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));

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
        var (total, dupSize) = Generate(data, sizeMb);
        var manifest1 = Manifest(data);
        r.Info($"Згенеровано {manifest1.Count} файлів, {Format.Bytes(total)} (лише тестові дані, не оригінали).");
        var src = new SourceSetting { Name = SourceName, Path = data, Profile = SourceProfile.Documents };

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
        var s1 = new BackupEngine(repo, cache, p1).Run([src]);
        var secs = Math.Max(0.001, sw.Elapsed.TotalSeconds);
        r.Check(s1.IsComplete && s1.FileCount == manifest1.Count, $"знімок {s1.Name}: файлів {s1.FileCount}/{manifest1.Count}, помилок {s1.Errors.Count}");
        r.Info($"Вивантажено {Format.Bytes(s1.UploadedBytes)} за {secs:F1} с — {s1.UploadedBytes / secs / 1e6:F1} МБ/с (з шифруванням).");
        r.Check(s1.NewBytes <= total - dupSize + 64 * 1024, $"дублікат не залито вдруге: нових даних {Format.Bytes(s1.NewBytes)} при {Format.Bytes(total)} файлів");

        // ── 3. Перевірки ────────────────────────────────────────
        r.Step("Перевірка цілісності сховища");
        var quick = new CheckEngine(repo, new BackupProgress()).Run(full: false);
        r.Check(quick.Ok, $"швидка: пакетів {quick.Packs}, проблем {quick.Problems.Count}" +
                          (local ? "" : $", файлів звірено з MD5, який порахував Google: {quick.CloudVerified}"));
        if (!local) r.Check(quick.CloudVerified > 0, "MD5 Google звірено для всіх файлів сховища");
        sw.Restart();
        var full = new CheckEngine(repo, new BackupProgress()).Run(full: true);
        r.Check(full.Ok && full.FilesHashed > 0, $"повна: SHA-256 файлів сховища {full.FilesHashed}, блоків розшифровано {full.Chunks}, проблем {full.Problems.Count} ({sw.Elapsed.TotalSeconds:F1} с)");
        foreach (var pr in full.Problems.Take(5)) r.Info("проблема: " + pr);

        // ── 4. Зміни на «ПК» і бекап зі звіркою хешів ───────────
        r.Step("Зміни на ПК → бекап №2 зі звіркою хешів");
        File.AppendAllText(Path.Combine(data, "Документи", "Звіт за листопад.txt"), "\nДописано після першого бекапу.\n");
        File.WriteAllText(Path.Combine(data, "Документи", "Новий документ.txt"), "Цього файлу не було в першому бекапі.\n");
        File.Delete(Path.Combine(data, "Документи", "Листи", "лист-07.txt"));
        var quiet = Path.Combine(data, "Фото", "знімок-2.jpg");
        var mtime = File.GetLastWriteTimeUtc(quiet);
        var qb = File.ReadAllBytes(quiet);
        qb[qb.Length / 2] ^= 0x5A;
        File.WriteAllBytes(quiet, qb);
        File.SetLastWriteTimeUtc(quiet, mtime); // вміст інший, а дата й розмір ті самі
        var manifest2 = Manifest(data);
        r.Info("Дописано 1 файл, додано 1, видалено 1, ще 1 змінено «тихо» (дата й розмір ті самі).");
        var p2 = new BackupProgress();
        sw.Restart();
        var s2 = new BackupEngine(repo, cache, p2) { VerifyHashes = true }.Run([src]);
        r.Check(s2.IsComplete && s2.FileCount == manifest2.Count, $"знімок {s2.Name}: файлів {s2.FileCount}/{manifest2.Count} ({sw.Elapsed.TotalSeconds:F1} с)");
        r.Check(p2.SilentChanges == 1, $"звірка хешів знайшла тиху зміну: {p2.SilentChanges} (очікувано 1)");
        r.Check(s2.UploadedBytes < 12 * 1024 * 1024, $"незмінене не вивантажено вдруге: вивантажено {Format.Bytes(s2.UploadedBytes)}");

        // ── 5. Втрата ───────────────────────────────────────────
        r.Step("Втрата: локальні дані видалено, сховище відкривається як на новому ПК");
        repo.Dispose();
        (storage as IDisposable)?.Dispose();
        Directory.Delete(data, true);
        r.Check(!Directory.Exists(data), "локальної копії більше немає");
        var storage2 = OpenStorage(local, work);
        r.Check(ThrowsOnOpen(storage2, password + "x"), "хибний пароль не відкриває сховище");
        using var repo2 = Repository.OpenWithPassword(storage2, password);
        var snaps = Snapshot.List(repo2);
        r.Check(snaps.Count == 2, $"у сховищі {snaps.Count} версії (очікувано 2)");

        // ── 6. Відновлення ──────────────────────────────────────
        r.Step("Відновлення");
        var latest = Snapshot.Load(repo2, snaps[^1]);
        var prev = Snapshot.Load(repo2, snaps[^2]);
        var out1 = Path.Combine(work, "відновлено-останнє");
        sw.Restart();
        var res1 = new RestoreEngine(repo2, new BackupProgress()).Run(latest, out1);
        r.Check(res1.Ok, $"остання версія: файлів {res1.Files}, {Format.Bytes(res1.Bytes)}, помилок {res1.Errors.Count} ({sw.Elapsed.TotalSeconds:F1} с)");
        Compare(r, Manifest(Path.Combine(out1, SourceName)), manifest2, "остання версія = стан ПК перед втратою (SHA-256 кожного файлу)");
        r.Check(Directory.Exists(Path.Combine(out1, SourceName, "Порожня тека")), "порожня тека відновлена");

        var out2 = Path.Combine(work, "відновлено-попереднє");
        var res2 = new RestoreEngine(repo2, new BackupProgress()).Run(prev, out2);
        r.Check(res2.Ok, $"попередня версія: файлів {res2.Files}, помилок {res2.Errors.Count}");
        Compare(r, Manifest(Path.Combine(out2, SourceName)), manifest1, "відкат: попередня версія = стан першого бекапу (видалений файл є, тиха зміна відкочена)");

        var out3 = Path.Combine(work, "відновлено-один-файл");
        const string one = SourceName + "/Документи/Листи/лист-07.txt";
        var res3 = new RestoreEngine(repo2, new BackupProgress()).Run(prev, out3, one);
        var oneHash = Hash(Path.Combine(out3, SourceName, "Документи", "Листи", "лист-07.txt"));
        r.Check(res3.Ok && res3.Files == 1 && oneHash == manifest1["Документи/Листи/лист-07.txt"], "один видалений файл відновлено окремо, вміст збігається");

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
        var out5 = Path.Combine(work, "відновлено-після-чистки");
        var res5 = new RestoreEngine(repo2, new BackupProgress()).Run(Snapshot.Load(repo2, after[0]), out5);
        r.Check(res5.Ok, $"після чистки остання версія відновлюється: файлів {res5.Files}, помилок {res5.Errors.Count}");
        Compare(r, Manifest(Path.Combine(out5, SourceName)), manifest2, "після чистки вміст = стан ПК перед втратою");

        // ── 8. Підміна в хмарі ──────────────────────────────────
        r.Step("Підміна одного байта в сховищі має бути помічена");
        var inner = repo2.Checksums.Inner;
        var pack = inner.List(RepoPaths.Packs, recursive: true).Select(x => RepoPaths.Packs + "/" + x)
            .OrderByDescending(inner.Size).First();
        var pb = inner.ReadAll(pack);
        pb[pb.Length / 3] ^= 0x01;
        inner.WriteAll(pack, pb, overwrite: true); // повз облік сум — як зловмисник або збій носія
        (storage2 as IDisposable)?.Dispose();
        var storage4 = OpenStorage(local, work);
        using (var repo4 = Repository.OpenWithPassword(storage4, password))
        {
            var q4 = new CheckEngine(repo4, new BackupProgress()).Run(full: false);
            if (!local) r.Check(!q4.Ok, $"швидка перевірка помітила підміну без завантаження (MD5 Google ≠ записаному): проблем {q4.Problems.Count}");
            var f4 = new CheckEngine(repo4, new BackupProgress()).Run(full: true);
            r.Check(!f4.Ok, $"повна перевірка помітила підміну: проблем {f4.Problems.Count}");
            var res4 = new RestoreEngine(repo4, new BackupProgress()).Run(Snapshot.Load(repo4, snaps[^1]), Path.Combine(work, "відновлено-після-підміни"));
            r.Check(!res4.Ok, $"відновлення не віддає криві дані мовчки: помилок {res4.Errors.Count}");
        }

        // ── 9. Прибирання ───────────────────────────────────────
        r.Step("Прибирання");
        if (storage4 is GoogleDriveStorage g)
        {
            if (keep || r.Fails > 0) r.Info($"Тека «{DriveFolder}» у Google Drive лишається для огляду.");
            else { g.TrashWholeStorage(); r.Info($"Тека «{DriveFolder}» перенесена в кошик Google Drive."); }
        }
        (storage4 as IDisposable)?.Dispose();
        return true;
    }

    static bool ThrowsOnOpen(IStorage st, string password)
    {
        try { using var _ = Repository.OpenWithPassword(st, password); return false; }
        catch (Exception) { return true; }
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
