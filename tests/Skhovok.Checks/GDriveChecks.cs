using System.Security.Cryptography;
using Skhovok.Core.Backup;
using Skhovok.Core.Crypto;
using Skhovok.Core.Maintenance;
using Skhovok.Core.Repo;
using Skhovok.Core.Restore;
using Skhovok.Core.Settings;
using Skhovok.Core.Storage;

namespace Skhovok.Checks;

/// <summary>Сховище в Google Drive через API — на імітації сервера (FakeDrive), без мережі й облікового запису.</summary>
public static class GDriveChecks
{
    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Google Drive API: запис, читання, діапазон, перелік, теки, перезапис, видалення", Basics);
        yield return ("Google Drive API: великий файл частинами, обрив посеред — докачка; 503 і 401 — повтор", Resilience);
        yield return ("Google Drive API: сервер зберіг не те — запис провалюється (MD5 Google)", CorruptUploadDetected);
        yield return ("Google Drive API: бекап → відновлення; підміну в хмарі ловить швидка перевірка за MD5 сервера", RepositoryOnDrive);
        yield return ("Google Drive API: одночасні записи — кожна тека створюється раз, усі файли на місці", ConcurrentWrites);
        yield return ("Google Drive API: файл перезаписав інший процес — читання бере свіжий розмір, а не з кешу", StaleListing);
        yield return ("Google Drive API: вікно відкрите, бекап за розкладом дописав знімок — бекап і чистка у вікні його бачать", TwoProcesses);
    }

    static void StaleListing()
    {
        var d = new FakeDrive();
        using var window = Open(d);
        window.WriteAll("SHA256SUMS", new byte[100]);
        using (var scheduled = Open(d)) scheduled.WriteAll("SHA256SUMS", new byte[317], overwrite: true);
        Assert.Equal(317, window.ReadAll("SHA256SUMS").Length, "застарілий розмір у переліку не ламає читання");
        Assert.Equal(317L, window.Size("SHA256SUMS"), "і перелік оновився");
        using (var scheduled = Open(d)) scheduled.WriteAll("SHA256SUMS", new byte[400], overwrite: true);
        d.CorruptDownloads = true;
        var ex = Assert.Throws<IOException>(() => window.ReadAll("SHA256SUMS"), "вміст не збігається з MD5 сервера — помилка, а не тиша");
        Assert.True(ex.Message.Contains("MD5"), "у помилці — MD5: " + ex.Message);
    }

    static void TwoProcesses()
    {
        var root = Path.Combine(Path.GetTempPath(), "skhovok-gd2-" + Guid.NewGuid().ToString("N")[..8]);
        var data = Path.Combine(root, "дані");
        Directory.CreateDirectory(data);
        File.WriteAllBytes(Path.Combine(data, "перший.bin"), RandomNumberGenerator.GetBytes(3 * 1024 * 1024));
        var d = new FakeDrive();
        const string pw = "довгий пароль для перевірки";
        try
        {
            var argon = new Argon2Settings(8 * 1024, 1, 1, Primitives.Random(32));
            var src = new SourceSetting { Name = "Дані", Path = data };
            using (var first = Repository.Create(Open(d), pw, argon).Repo)
                new BackupEngine(first, FileCache.InMemory(), new BackupProgress()).Run([src]);

            using var window = Repository.OpenWithPassword(Open(d), pw); // вікно відкрили й не закривали
            string scheduledSnap;
            File.WriteAllBytes(Path.Combine(data, "другий.bin"), RandomNumberGenerator.GetBytes(3 * 1024 * 1024));
            Thread.Sleep(1100); // імена знімків — з точністю до секунди
            using (var scheduled = Repository.OpenWithPassword(Open(d), pw)) // окремий процес «backup --scheduled»
                scheduledSnap = new BackupEngine(scheduled, FileCache.InMemory(), new BackupProgress()).Run([src]).Name;

            window.ReloadIndex(); // так починається бекап у вікні — тут 08.12.2026 падало на SHA256SUMS
            Assert.True(Snapshot.List(window).Contains(scheduledSnap), "вікно бачить знімок, зроблений за розкладом");
            var pr = new PruneEngine(window, new BackupProgress()).Run(new RetentionPolicy { KeepLast = 1, KeepDaily = 0, KeepWeekly = 0, KeepMonthly = 0 });
            Assert.Equal(1, pr.SnapshotsRemoved, "чистка у вікні прибрала старий знімок, а не свіжий");

            using var check = Repository.OpenWithPassword(Open(d), pw);
            Assert.True(new CheckEngine(check, new BackupProgress()).Run(full: true).Ok, "після чистки сховище ціле");
            var r = new RestoreEngine(check, new BackupProgress()).Run(Snapshot.Load(check, scheduledSnap), Path.Combine(root, "out"));
            Assert.True(r.Ok && r.Files == 2, "знімок за розкладом відновлюється повністю");
        }
        finally { Directory.Delete(root, true); }
    }

    static void ConcurrentWrites()
    {
        var d = new FakeDrive();
        using var s = Open(d);
        // 48 файлів у 4 нових теках з 6 потоків — гонка за створення тек (packs, packs/0x).
        var files = Enumerable.Range(0, 48).Select(i => ($"packs/0{i % 4}/pack-{i:D2}.pack", RandomNumberGenerator.GetBytes(2000 + i))).ToList();
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 6 }, f => s.WriteAll(f.Item1, f.Item2));
        Assert.Equal(6, d.FoldersCreated, "теки: Skhovok, packs і 4 підтеки — кожна рівно раз");
        Assert.Equal(48, d.FileCount, "усі файли в хмарі");
        using var fresh = Open(d); // «інший ПК» — бачить те саме з сервера
        foreach (var (path, data) in files)
            Assert.True(fresh.ReadAll(path).AsSpan().SequenceEqual(data), "файл читається байт у байт: " + path);
        Assert.Equal(48, fresh.List("packs", recursive: true).Count, "перелік із сервера — 48");
    }

    static GoogleDriveStorage Open(FakeDrive d, IAccessTokenSource? t = null) =>
        new(t ?? new FakeTokens(), "Skhovok", FakeDrive.Base, d) { RetryBase = TimeSpan.FromMilliseconds(1) };

    static void Basics()
    {
        var d = new FakeDrive { PageSize = 3 }; // маленькі сторінки — перевіряється пагінація
        using var s = Open(d);
        var a = RandomNumberGenerator.GetBytes(1000);
        s.WriteAll("packs/ab/ab01.pack", a);
        s.WriteAll("packs/ab/ab02.pack", RandomNumberGenerator.GetBytes(10));
        s.WriteAll("packs/cd/cd01.pack", RandomNumberGenerator.GetBytes(10));
        s.WriteAll("skhovok.config", "{}"u8);
        Assert.Equal(4, d.FoldersCreated, "теки: Skhovok, packs, ab, cd — по одній");
        Assert.True(s.ReadAll("packs/ab/ab01.pack").AsSpan().SequenceEqual(a), "читання цілого файлу");
        Assert.True(s.ReadRange("packs/ab/ab01.pack", 100, 50).AsSpan().SequenceEqual(a.AsSpan(100, 50)), "діапазон");
        Assert.Equal(1000L, s.Size("packs/ab/ab01.pack"), "розмір");
        Assert.Throws<IOException>(() => s.WriteAll("skhovok.config", "{}"u8), "без overwrite наявний файл не перезаписується");
        s.WriteAll("skhovok.config", "{\"a\":1}"u8, overwrite: true);

        using var again = Open(d); // «інший ПК»: усе видно з сервера
        Assert.Equal("ab/ab01.pack,ab/ab02.pack,cd/cd01.pack", string.Join(",", again.List("packs", recursive: true)), "рекурсивний перелік");
        Assert.Equal("skhovok.config", string.Join(",", again.List("")), "перелік кореня без тек");
        Assert.Equal("{\"a\":1}", System.Text.Encoding.UTF8.GetString(again.ReadAll("skhovok.config")), "перезаписаний вміст");
        Assert.Equal(Convert.ToHexString(MD5.HashData(a)), again.RemoteMd5("packs/ab/ab01.pack"), "MD5 сервера доступний без завантаження");
        again.Delete("packs/ab/ab02.pack");
        Assert.True(!again.Exists("packs/ab/ab02.pack") && d.FileCount == 3, "видалено");
        Assert.Equal(0, d.FoldersCreated - 4, "повторне відкриття не створює тек");
    }

    static void Resilience()
    {
        var d = new FakeDrive();
        var t = new FakeTokens();
        using var s = Open(d, t);
        var big = RandomNumberGenerator.GetBytes(20 * 1024 * 1024 + 123); // > 5 МіБ — resumable, 3 шматки по 8 МіБ
        d.Fail503OnChunk = 1;  // другий шматок обривається — має докачатися з місця, а не з нуля
        s.WriteAll("packs/ee/big.pack", big);
        Assert.True(d.ResumableChunks >= 3 && d.ResumableChunks <= 5, "шматків: " + d.ResumableChunks);
        Assert.True(s.ReadAll("packs/ee/big.pack").AsSpan().SequenceEqual(big), "великий файл цілий");

        d.Fail503 = 2;
        Assert.Equal(20L * 1024 * 1024 + 123, Open(d).Size("packs/ee/big.pack"), "503 двічі — повтор і успіх");
        d.Expire401Once = true;
        s.WriteAll("x.bin", [1, 2, 3]);
        Assert.Equal(1, t.Refreshes, "401 — токен оновлено один раз");
        d.Fail503 = 100;
        Assert.Throws<IOException>(() => s.ReadAll("x.bin"), "стійка відмова сервера — помилка, а не тиша");
    }

    static void CorruptUploadDetected()
    {
        var d = new FakeDrive();
        using var s = Open(d);
        d.CorruptUploads = true;
        var ex = Assert.Throws<IOException>(() => s.WriteAll("packs/aa/bad.pack", RandomNumberGenerator.GetBytes(1000)), "зіпсоване при завантаженні");
        Assert.True(ex.Message.Contains("MD5"), "у помилці — MD5: " + ex.Message);
        Assert.True(!s.Exists("packs/aa/bad.pack") && d.FileCount == 0, "хибну копію прибрано з хмари");
    }

    static void RepositoryOnDrive()
    {
        var root = Path.Combine(Path.GetTempPath(), "skhovok-gd-" + Guid.NewGuid().ToString("N")[..8]);
        var data = Path.Combine(root, "дані");
        Directory.CreateDirectory(Path.Combine(data, "Тека-1"));
        File.WriteAllBytes(Path.Combine(data, "Тека-1", "звіт.pdf"), RandomNumberGenerator.GetBytes(9 * 1024 * 1024)); // кілька блоків
        File.WriteAllText(Path.Combine(data, "акт.txt"), "тест");
        var d = new FakeDrive();
        try
        {
            var argon = new Argon2Settings(8 * 1024, 1, 1, Primitives.Random(32));
            var src = new SourceSetting { Name = "Дані", Path = data };
            string snapName;
            using (var repo = Repository.Create(Open(d), "довгий пароль для перевірки", argon).Repo)
            {
                var snap = new BackupEngine(repo, FileCache.InMemory(), new BackupProgress()).Run([src]);
                Assert.True(snap.IsComplete, "бекап у Google Drive без помилок");
                snapName = snap.Name;
            }
            using (var repo = Repository.OpenWithPassword(Open(d), "довгий пароль для перевірки"))
            {
                var r = new RestoreEngine(repo, new BackupProgress()).Run(Snapshot.Load(repo, snapName), Path.Combine(root, "out"));
                Assert.True(r.Ok && r.Files == 2, "відновлення з Google Drive");
                Assert.True(File.ReadAllBytes(Path.Combine(root, "out", "Дані", "Тека-1", "звіт.pdf")).AsSpan()
                    .SequenceEqual(File.ReadAllBytes(Path.Combine(data, "Тека-1", "звіт.pdf"))), "байт у байт");
                var quick = new CheckEngine(repo, new BackupProgress()).Run(full: false);
                Assert.True(quick.Ok && quick.CloudVerified == repo.Checksums.Sums.Count, $"швидка перевірка звіряє MD5 сервера кожного файлу ({quick.CloudVerified})");
                Assert.True(new CheckEngine(repo, new BackupProgress()).Run(full: true).Ok, "повна перевірка через API");
            }
            d.Tamper(FirstPackName(d)); // «пошкодження на боці Google»
            using (var repo = Repository.OpenWithPassword(Open(d), "довгий пароль для перевірки"))
            {
                var quick = new CheckEngine(repo, new BackupProgress()).Run(full: false);
                Assert.True(quick.Problems.Any(p => p.Contains("MD5 сервера")), "підміну в хмарі видно без завантаження: " + string.Join(" | ", quick.Problems));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    static string FirstPackName(FakeDrive d)
    {
        using var s = Open(d);
        return Path.GetFileName(s.List("packs", recursive: true).First());
    }
}
