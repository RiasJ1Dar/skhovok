using System.Security.Cryptography;
using Skhovok.Core.Backup;
using Skhovok.Core.Crypto;
using Skhovok.Core.Maintenance;
using Skhovok.Core.Repo;
using Skhovok.Core.Restore;
using Skhovok.Core.Settings;
using Skhovok.Core.Storage;

namespace Skhovok.Checks;

/// <summary>Порівняння версій, сторож від шифрувальників, друга копія, швидкість і пошук.</summary>
public static class GuardChecks
{
    static readonly Argon2Settings FastArgon = new(8 * 1024, 1, 1, Primitives.Random(32));
    const string Password = "дуже-довгий тестовий пароль";

    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Порівняння версій: додано, змінено (за хешем), видалено; від'єднана тека — не «видалення»", DiffCounts);
        yield return ("Сторож: звичайні зміни — тихо; «шифрування» 60% файлів — тривога", GuardEncrypt);
        yield return ("Сторож: масове перейменування в .locked — тривога; мало файлів, вимкнено чи вищий поріг — тихо", GuardRename);
        yield return ("Друга копія: файл у файл, відкривається паролем, відновлення збігається; застаріле видаляється", MirrorRoundTrip);
        yield return ("Друга копія: пошкоджений файл сховища не переноситься; чужа чи непорожня тека — відмова", MirrorRefuses);
        yield return ("Бекапи в одну секунду: новий знімок завжди найновіший, чистка лишає саме його", SameSecondBackups);
        yield return ("Швидкість за ковзним вікном, залишок часу; пошук за частиною шляху і шаблоном", RateAndSearch);
        yield return ("Нові налаштування: значення за замовчуванням, старий settings.json, перепаковка раз на 30 днів", NewSettingsDefaults);
    }

    sealed class Box : IDisposable
    {
        public readonly string Root = Path.Combine(Path.GetTempPath(), "skhovok-checks", Guid.NewGuid().ToString("N")[..8]);
        public string Data => Path.Combine(Root, "дані");
        public string Store => Path.Combine(Root, "сховище");
        public Box() { Directory.CreateDirectory(Data); }
        public void Dispose() { try { Directory.Delete(Root, true); } catch (IOException) { } }
        public SourceSetting Src => new() { Name = "Документи", Path = Data };
        public string F(int i) => Path.Combine(Data, $"док-{i:000}.txt");
        public void Files(int n, int size = 3000) { for (int i = 0; i < n; i++) File.WriteAllBytes(F(i), RandomNumberGenerator.GetBytes(size)); }
        public Repository NewRepo() { var (repo, _) = Repository.Create(new FolderStorage(Store), Password, FastArgon); return repo; }
    }

    static Snapshot Backup(Repository repo, FileCache cache, params SourceSetting[] src) =>
        new BackupEngine(repo, cache, new BackupProgress()).Run(src);

    /// <summary>Ім'я знімка точне до секунди: раніше два бекапи в одну секунду впорядковувались за випадковим суфіксом.</summary>
    static void SameSecondBackups()
    {
        using var b = new Box();
        b.Files(3);
        using var repo = b.NewRepo();
        var cache = FileCache.InMemory();
        var made = new List<string>();
        for (int i = 0; i < 4; i++)
        {
            File.WriteAllBytes(b.F(0), RandomNumberGenerator.GetBytes(100));
            made.Add(Backup(repo, cache, b.Src).Name);
        }
        Assert.Equal(string.Join("|", made), string.Join("|", Snapshot.List(repo)), "порядок знімків — порядок бекапів");
        new PruneEngine(repo, new BackupProgress()).Run(new RetentionPolicy { KeepLast = 1, KeepWeekly = 0 });
        Assert.Equal(made[^1], Snapshot.List(repo).Single(), "чистка лишила саме останній бекап");
    }

    static void DiffCounts()
    {
        using var b = new Box();
        b.Files(10);
        var other = Path.Combine(b.Root, "інше");
        Directory.CreateDirectory(other);
        for (int i = 0; i < 5; i++) File.WriteAllBytes(Path.Combine(other, $"{i}.bin"), RandomNumberGenerator.GetBytes(500));
        var src2 = new SourceSetting { Name = "Інше", Path = other };
        using var repo = b.NewRepo();
        var cache = FileCache.InMemory();
        var s1 = Backup(repo, cache, b.Src, src2);

        File.WriteAllBytes(b.F(1), RandomNumberGenerator.GetBytes(3000));
        File.WriteAllBytes(b.F(2), RandomNumberGenerator.GetBytes(100));
        File.Delete(b.F(3));
        for (int i = 20; i < 23; i++) File.WriteAllBytes(b.F(i), RandomNumberGenerator.GetBytes(10));
        var s2 = Backup(repo, cache, b.Src, src2);
        var d = SnapshotDiff.Compare(s1, s2);
        Assert.Equal(15, d.Compared, "порівнювались усі файли старішої версії");
        Assert.Equal(2, d.Changed, "змінено");
        Assert.Equal(1, d.Removed, "видалено");
        Assert.Equal(3, d.Added, "додано");
        Assert.Equal(12, d.Unchanged, "без змін");
        Assert.True(d.Changes.Single(c => c.Kind == ChangeKind.Removed).Path.EndsWith("док-003.txt"), "видалений — той самий файл");

        // Диск з другою текою від'єднано: її файли — не «видалені».
        Directory.Delete(other, true);
        var s3 = Backup(repo, cache, b.Src, src2);
        var d2 = SnapshotDiff.Compare(s2, s3);
        Assert.Equal(0, d2.Removed, "недоступна тека не рахується видаленою");
        Assert.True(!d2.Sources.Contains("Інше"), "недоступна тека не порівнюється");
        // Теку прибрали з налаштувань — теж не видалення.
        var s4 = Backup(repo, cache, b.Src);
        Assert.Equal(0, SnapshotDiff.Compare(s2, s4).Removed, "вимкнена тека не рахується видаленою");
    }

    static void GuardEncrypt()
    {
        using var b = new Box();
        b.Files(100);
        using var repo = b.NewRepo();
        var cache = FileCache.InMemory();
        var s1 = Backup(repo, cache, b.Src);
        for (int i = 0; i < 5; i++) File.WriteAllBytes(b.F(i), RandomNumberGenerator.GetBytes(3000));
        var s2 = Backup(repo, cache, b.Src);
        var calm = ChangeGuard.Evaluate(s1, s2, new GuardSetting());
        Assert.True(!calm.Suspicious, "5% змін за тиждень — звичайна робота");
        Assert.Equal(5, calm.Changed, "змінено 5");

        // «Шифрувальник»: той самий розмір, інший вміст у 60 файлах.
        for (int i = 0; i < 60; i++) File.WriteAllBytes(b.F(i), RandomNumberGenerator.GetBytes(3000));
        var s3 = Backup(repo, cache, b.Src);
        var alarm = ChangeGuard.Evaluate(s2, s3, new GuardSetting());
        Assert.True(alarm.Suspicious, "60% змінено — тривога");
        Assert.Equal(60, alarm.Changed, "змінено 60");
        Assert.Equal(20, alarm.Examples.Count, "у журнал — до 20 прикладів");
        Assert.True(alarm.Summary.Contains("60%"), "підсумок з відсотком: " + alarm.Summary);
        Assert.True(!ChangeGuard.Evaluate(null, s3, new GuardSetting()).Suspicious, "перший бекап — порівнювати нема з чим");
    }

    static void GuardRename()
    {
        using var b = new Box();
        b.Files(100);
        using var repo = b.NewRepo();
        var cache = FileCache.InMemory();
        var s1 = Backup(repo, cache, b.Src);
        for (int i = 0; i < 40; i++)
        {
            File.WriteAllBytes(b.F(i) + ".locked", RandomNumberGenerator.GetBytes(3016));
            File.Delete(b.F(i));
        }
        var s2 = Backup(repo, cache, b.Src);
        var r = ChangeGuard.Evaluate(s1, s2, new GuardSetting());
        Assert.True(r.Suspicious, "40% перейменовано в .locked — тривога");
        Assert.Equal(40, r.Removed, "зникли 40 оригіналів");
        Assert.Equal(40, r.Added, "з'явились 40 .locked");
        Assert.True(!ChangeGuard.Evaluate(s1, s2, new GuardSetting { ThresholdPercent = 50 }).Suspicious, "поріг 50% — 40% ще не тривога");
        Assert.True(!ChangeGuard.Evaluate(s1, s2, new GuardSetting { Enabled = false }).Suspicious, "вимкнений сторож мовчить");
        Assert.True(!ChangeGuard.Evaluate(s1, s2, new GuardSetting { MinFiles = 101 }).Suspicious, "менше MinFiles файлів — не тривожимось");
    }

    static void MirrorRoundTrip()
    {
        using var b = new Box();
        b.Files(30);
        File.WriteAllBytes(Path.Combine(b.Data, "великий.bin"), RandomNumberGenerator.GetBytes(2_500_000));
        var mirrorDir = Path.Combine(b.Root, "копія");
        using var repo = b.NewRepo();
        var cache = FileCache.InMemory();
        Backup(repo, cache, b.Src);

        var target = new FolderStorage(mirrorDir);
        var r1 = RepoMirror.Sync(repo.Checksums, target, new BackupProgress());
        var srcFiles = repo.Checksums.Inner.List("", recursive: true).Where(f => !f.StartsWith("locks/")).ToList();
        Assert.Equal(srcFiles.Count, r1.Copied, "перший раз копіюється все");
        Assert.Equal(string.Join("|", srcFiles), string.Join("|", target.List("", recursive: true)), "перелік файлів копії");
        foreach (var f in srcFiles)
            Assert.True(repo.Checksums.Inner.ReadAll(f).AsSpan().SequenceEqual(target.ReadAll(f)), "файл у файл: " + f);
        Assert.Equal(0, RepoMirror.Sync(repo.Checksums, target, new BackupProgress()).Copied, "без змін — нічого не копіюється");

        // Копія відкривається тим самим паролем, і відновлене з неї збігається з оригіналами.
        using (var m = Repository.OpenWithPassword(new FolderStorage(mirrorDir), Password))
        {
            var snap = Snapshot.Load(m, Snapshot.List(m)[^1]);
            var outDir = Path.Combine(b.Root, "з копії");
            var res = new RestoreEngine(m, new BackupProgress()).Run(snap, outDir);
            Assert.True(res.Ok, "відновлення з копії без помилок");
            foreach (var f in Directory.GetFiles(b.Data))
                Assert.True(File.ReadAllBytes(f).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(outDir, "Документи", Path.GetFileName(f)))), "відновлено: " + f);
            Assert.True(new CheckEngine(m, new BackupProgress()).Run(full: true).Ok, "повна перевірка копії — OK");
        }

        // Нова версія + чистка старої: застаріле з копії видаляється, але лише коли дозволено.
        for (int i = 0; i < 10; i++) File.WriteAllBytes(b.F(i), RandomNumberGenerator.GetBytes(3000));
        Backup(repo, cache, b.Src);
        new PruneEngine(repo, new BackupProgress()).Run(new RetentionPolicy { KeepLast = 1, KeepWeekly = 0 });
        Assert.Equal(1, Snapshot.List(repo).Count, "у сховищі лишилась одна версія");
        var held = RepoMirror.Sync(repo.Checksums, target, new BackupProgress(), allowDelete: false);
        Assert.Equal(0, held.Deleted, "allowDelete:false — нічого не видалено");
        Assert.Equal(2, target.List("snapshots").Count, "стара версія в копії вціліла");
        var r3 = RepoMirror.Sync(repo.Checksums, target, new BackupProgress());
        Assert.True(r3.Deleted > 0, "застаріле видалено");
        Assert.Equal(string.Join("|", repo.Checksums.Inner.List("", recursive: true).Where(f => !f.StartsWith("locks/"))),
            string.Join("|", target.List("", recursive: true)), "копія знову дорівнює сховищу");
    }

    static void MirrorRefuses()
    {
        using var b = new Box();
        b.Files(10, 20_000);
        using var repo = b.NewRepo();
        Backup(repo, FileCache.InMemory(), b.Src);

        var nonEmpty = Path.Combine(b.Root, "непорожня");
        Directory.CreateDirectory(nonEmpty);
        File.WriteAllText(Path.Combine(nonEmpty, "мій файл.txt"), "не чіпати");
        Assert.Throws<InvalidOperationException>(() => RepoMirror.Sync(repo.Checksums, new FolderStorage(nonEmpty), new BackupProgress()), "непорожня тека");
        Assert.Equal("не чіпати", File.ReadAllText(Path.Combine(nonEmpty, "мій файл.txt")), "чужий файл цілий");

        var (foreign, _) = Repository.Create(new FolderStorage(Path.Combine(b.Root, "чуже")), Password, FastArgon);
        foreign.Dispose();
        Assert.Throws<InvalidOperationException>(() => RepoMirror.Sync(repo.Checksums, new FolderStorage(Path.Combine(b.Root, "чуже")), new BackupProgress()), "інше сховище");

        // Пакет у сховищі пошкоджено (той самий розмір) — у копію він не потрапляє.
        var pack = repo.Checksums.Inner.List("packs", recursive: true).First();
        var full = Path.Combine(b.Store, "packs", pack.Replace('/', Path.DirectorySeparatorChar));
        var bytes = File.ReadAllBytes(full);
        bytes[bytes.Length / 2] ^= 0x01;
        File.WriteAllBytes(full, bytes);
        var ex = Assert.Throws<IOException>(() => RepoMirror.Sync(repo.Checksums, new FolderStorage(Path.Combine(b.Root, "копія")), new BackupProgress()), "пошкоджений пакет");
        Assert.True(ex.Message.Contains("SHA-256"), "повідомлення пояснює причину: " + ex.Message);
    }

    static void RateAndSearch()
    {
        var m = new RateMeter();
        m.Add(0, 0);
        m.Add(1, 10_000_000);
        Assert.Equal(0.0, m.PerSecond, "за 1 с ще не рахуємо");
        for (int t = 2; t <= 100; t++) m.Add(t, t * 10_000_000L);
        Assert.True(Math.Abs(m.PerSecond - 10_000_000) < 1, $"10 МБ/с, отримано {m.PerSecond}");
        for (int t = 101; t <= 130; t++) m.Add(t, 1_000_000_000L + (t - 100) * 1_000_000L);
        Assert.True(Math.Abs(m.PerSecond - 1_000_000) < 1, $"після сповільнення — швидкість за останні 20 с, отримано {m.PerSecond}");
        Assert.Equal("менше хвилини", RateMeter.Human(RateMeter.Eta(60_000_000, 10_000_000)!.Value), "6 с");
        Assert.Equal("≈ 13 хв", RateMeter.Human(TimeSpan.FromMinutes(12.2)), "хвилини вгору");
        Assert.Equal("≈ 1 год 05 хв", RateMeter.Human(TimeSpan.FromMinutes(65)), "години");
        Assert.True(RateMeter.Eta(100, 0) is null, "без швидкості — без оцінки");

        Assert.True(PathMatch.Create("звіт")("Документи/Тека/Звіт 2026.docx"), "частина назви без регістру");
        Assert.True(PathMatch.Create("*.docx")("Документи/Тека/Х.DOCX"), "шаблон імені");
        Assert.True(!PathMatch.Create("*.docx")("Документи/старе.docx/х.txt"), "шаблон імені — не теки");
        Assert.True(PathMatch.Create("акт ??.pdf")("Д/акт 12.pdf"), "? — один символ");
        Assert.True(!PathMatch.Create("акт ??.pdf")("Д/акт 123.pdf"), "? — рівно один");
        Assert.True(PathMatch.Create("Тека-1/*.pdf")("Документи/Тека-1/а.pdf"), "шаблон зі шляхом — від межі теки");
        Assert.True(!PathMatch.Create("Тека-1/*.pdf")("Документи/Не-Тека-1/а.pdf"), "межа теки, а не частина імені");
        Assert.True(PathMatch.Create(@"Тека-1\акт")("Документи/Тека-1/акт.pdf"), "зворотна риска як у Windows");
    }

    static void NewSettingsDefaults()
    {
        foreach (var s in new[] { new AppSettings(), AppSettings.Parse("{\"Schedule\":{\"Enabled\":true}}"u8.ToArray()) })
        {
            Assert.True(s.Guard.Enabled, "сторож увімкнено");
            Assert.Equal(30, s.Guard.ThresholdPercent, "поріг 30%");
            Assert.Equal(50, s.Guard.MinFiles, "від 50 файлів");
            Assert.Equal(30, s.Schedule.RepackDays, "перепаковка раз на 30 днів");
            Assert.True(s.Schedule.Notify, "сповіщення увімкнено");
            Assert.True(!s.Mirror.Enabled && s.Mirror.Path == "", "другої копії немає, доки не вибрано теку");
        }
        var round = AppSettings.Parse(new AppSettings
        {
            Guard = new GuardSetting { ThresholdPercent = 45, Enabled = false },
            Mirror = new MirrorSetting { Enabled = true, Path = @"E:\Копія Сховка" },
            Schedule = new ScheduleSetting { RepackDays = 0, Notify = false },
        }.Serialize());
        Assert.Equal(45, round.Guard.ThresholdPercent, "поріг зберігається");
        Assert.True(!round.Guard.Enabled, "вимкнення сторожа зберігається");
        Assert.Equal(@"E:\Копія Сховка", round.Mirror.Path, "шлях другої копії");
        Assert.True(!round.Schedule.Notify && round.Schedule.RepackDays == 0, "сповіщення і перепаковка зберігаються");

        var now = new DateTime(2026, 11, 22, 21, 0, 0, DateTimeKind.Utc);
        var sch = new ScheduleSetting();
        Assert.True(sch.RepackDue(null, now), "перепаковки ще не було — пора");
        Assert.True(!sch.RepackDue(now.AddDays(-29), now), "29 днів — ще ні");
        Assert.True(sch.RepackDue(now.AddDays(-30).AddHours(1), now), "щотижневий запуск о ту саму годину не з'їжджає");
        Assert.True(!new ScheduleSetting { RepackDays = 0 }.RepackDue(null, now), "0 — ніколи");
    }
}
