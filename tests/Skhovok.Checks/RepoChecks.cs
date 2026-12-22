using System.Security.Cryptography;
using Skhovok.Core.Backup;
using Skhovok.Core.Crypto;
using Skhovok.Core.Hashing;
using Skhovok.Core.Maintenance;
using Skhovok.Core.Repo;
using Skhovok.Core.Restore;
using Skhovok.Core.Settings;
using Skhovok.Core.Storage;

namespace Skhovok.Checks;

public static class RepoChecks
{
    // Легкий Argon2 у тестах — щоб перевірки йшли секунди. Робочі параметри перевірено окремо (--bench-argon).
    static readonly Argon2Settings FastArgon = new(8 * 1024, 1, 1, Primitives.Random(32));
    const string Password = "дуже-довгий тестовий пароль";

    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Сховище: створення, пароль, ключ відновлення, хибний пароль", OpenAndKeys);
        yield return ("Бекап → відновлення: байт у байт, порожні файли і теки, кирилиця", RoundTrip);
        yield return ("Інкремент: незмінене не читається і не заливається вдруге", Incremental);
        yield return ("Великий файл: зміна в середині заливає лише кілька блоків", LargeFileDedup);
        yield return ("Винятки профілю «Код» і власні шаблони", ExclusionsWork);
        yield return ("Початкові теки — з локального файлу: лише наявні, %змінні% розкриваються", DefaultSourcesFile);
        yield return ("Розклад: повна перевірка раз на N днів, 0 — ніколи", FullCheckSchedule);
        yield return ("Недоступне джерело — помилка у знімку, не тиша", MissingSourceReported);
        yield return ("Окремий файл як джерело: бекап, інкремент, відновлення, звірка з бекапом", FileSource);
        yield return ("Перевірка: повна знаходить зіпсований пакет", CheckFindsCorruption);
        yield return ("Повна перевірка: кожен файл усіх версій за Купиною-512, пакет завантажується раз", FullCheckVerifiesEveryFile);
        yield return ("SHA256SUMS/MD5SUMS: усі файли сховища, стандартний формат, зміна і пропажа помічаються", StorageSums);
        yield return ("Відновлення зіпсованого блоку — помилка, а не тихо криві дані", RestoreDetectsCorruption);
        yield return ("Відбудова: знімок відкривається на «новому ПК» лише з паролем", NewMachine);
        yield return ("Політика версій: які знімки лишаються", RetentionSelection);
        yield return ("Чистка: видаляє старе, решта відновлюється", PruneKeepsData);
        yield return ("Зміна пароля: старий не підходить, новий підходить, дані цілі", ChangePassword);
        yield return ("Забутий пароль: вхід ключем, відновлення байт у байт, новий пароль без старого, ключ діє й далі", ForgottenPassword);
        yield return ("У сховищі немає відкритих імен файлів і вмісту", NoPlaintextLeaks);
    }

    // ───────────── допоміжне ─────────────

    sealed class Sandbox : IDisposable
    {
        public readonly string Root = Path.Combine(Path.GetTempPath(), "skhovok-checks", Guid.NewGuid().ToString("N")[..8]);
        public string Data => Path.Combine(Root, "дані");
        public string Store => Path.Combine(Root, "сховище");
        public string Out => Path.Combine(Root, "відновлено");
        public Sandbox() { Directory.CreateDirectory(Data); }
        public void Dispose() { try { Directory.Delete(Root, true); } catch (IOException) { } }

        public string Write(string rel, byte[] data)
        {
            var p = Path.Combine(Data, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(p, data);
            return p;
        }

        public SourceSetting Source(SourceProfile profile = SourceProfile.Documents) =>
            new() { Name = "Тест джерело", Path = Data, Profile = profile };

        public Repository NewRepo(out string recovery)
        {
            var (repo, code) = Repository.Create(new FolderStorage(Store), Password, FastArgon);
            recovery = code;
            return repo;
        }
    }

    static Snapshot Backup(Repository repo, SourceSetting src, FileCache? cache = null, BackupProgress? p = null) =>
        new BackupEngine(repo, cache ?? FileCache.InMemory(), p ?? new BackupProgress()).Run([src]);

    static void AssertTreesEqual(string expectedDir, string actualDir)
    {
        var a = Directory.EnumerateFileSystemEntries(expectedDir, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(expectedDir, p)).Order().ToList();
        var b = Directory.EnumerateFileSystemEntries(actualDir, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(actualDir, p)).Order().ToList();
        Assert.Equal(string.Join("|", a), string.Join("|", b), "перелік файлів і тек");
        foreach (var rel in a.Where(r => File.Exists(Path.Combine(expectedDir, r))))
        {
            var x = File.ReadAllBytes(Path.Combine(expectedDir, rel));
            var y = File.ReadAllBytes(Path.Combine(actualDir, rel));
            Assert.True(x.AsSpan().SequenceEqual(y), "вміст " + rel);
            Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(expectedDir, rel)), File.GetLastWriteTimeUtc(Path.Combine(actualDir, rel)), "час зміни " + rel);
        }
    }

    static void MakeTree(Sandbox sb)
    {
        sb.Write("акт №1.txt", "Текст українською, ґ є ї і."u8.ToArray());
        sb.Write("порожній.bin", []);
        sb.Write("Тека-1/звіт.pdf", RandomNumberGenerator.GetBytes(300_000));
        sb.Write("Тека-1/вкладена/глибоко/файл.docx", RandomNumberGenerator.GetBytes(5_000));
        sb.Write("стискається.log", System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("рядок журналу 12345\n", 50_000))));
        sb.Write("великий.zip", RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 123));
        Directory.CreateDirectory(Path.Combine(sb.Data, "порожня тека"));
    }

    // ───────────── перевірки ─────────────

    static void OpenAndKeys()
    {
        using var sb = new Sandbox();
        using (sb.NewRepo(out var code))
        {
            var st = new FolderStorage(sb.Store);
            using (Repository.OpenWithPassword(st, Password)) { }
            using (Repository.OpenWithRecoveryCode(st, code)) { }
            Assert.Throws<WrongPasswordException>(() => Repository.OpenWithPassword(st, "інший-довгий-пароль"), "хибний пароль");
            var (other, _) = RecoveryCode.Create();
            Assert.Throws<WrongPasswordException>(() => Repository.OpenWithRecoveryCode(st, other), "чужий ключ відновлення");
            Assert.Throws<InvalidOperationException>(() => Repository.Create(st, Password, FastArgon), "друге сховище в тій самій теці");
            Assert.Throws<ArgumentException>(() => Repository.Create(new FolderStorage(Path.Combine(sb.Root, "x")), "короткий", FastArgon), "закороткий пароль");
            Assert.True(File.Exists(Path.Combine(sb.Store, "ВІДНОВЛЕННЯ.txt")), "інструкція відновлення поруч");
        }
    }

    static void ForgottenPassword()
    {
        using var sb = new Sandbox();
        MakeTree(sb);
        string code, snap;
        using (var repo = sb.NewRepo(out code)) snap = Backup(repo, sb.Source()).Name;

        // «Новий ПК»: лише тека сховища і ключ з паперу.
        var st = new FolderStorage(sb.Store);
        const string fresh = "новий пароль після відновлення";
        using (var repo = Repository.OpenWithRecoveryCode(st, code.ToLowerInvariant().Replace('-', ' ')))
        {
            Assert.True(new RestoreEngine(repo, new BackupProgress()).Run(Snapshot.Load(repo, snap), sb.Out).Ok, "відновлення за ключем");
            AssertTreesEqual(sb.Data, Path.Combine(sb.Out, "Тест джерело"));
            repo.ChangePassword(fresh);
        }
        Assert.Throws<WrongPasswordException>(() => Repository.OpenWithPassword(st, Password), "забутий пароль більше не діє");
        using (var repo = Repository.OpenWithPassword(st, fresh)) Snapshot.Load(repo, snap);
        // Паперовий ключ після зміни пароля той самий — інакше надрукований аркуш мовчки став би непотрібним.
        using (var repo = Repository.OpenWithRecoveryCode(st, code)) Snapshot.Load(repo, snap);
        var typo = (code[0] == '7' ? '8' : '7') + code[1..];
        Assert.Throws<WrongPasswordException>(() => Repository.OpenWithRecoveryCode(st, typo), "ключ з однією хибною літерою");
    }

    static void RoundTrip()
    {
        using var sb = new Sandbox();
        MakeTree(sb);
        using var repo = sb.NewRepo(out _);
        var snap = Backup(repo, sb.Source());
        Assert.True(snap.IsComplete, "без помилок: " + string.Join("; ", snap.Errors.Select(e => e.Message)));
        Assert.Equal(6, snap.FileCount, "файлів у знімку");

        var loaded = Snapshot.Load(repo, snap.Name);
        var res = new RestoreEngine(repo, new BackupProgress()).Run(loaded, sb.Out);
        Assert.True(res.Ok, "відновлення без помилок");
        AssertTreesEqual(sb.Data, Path.Combine(sb.Out, "Тест джерело"));

        // Купина-512 у знімку = незалежна Купина-512 файлу.
        var pdf = loaded.Entries.Single(e => e.Path.EndsWith("звіт.pdf"));
        Assert.True(pdf.Kupyna512.AsSpan().SequenceEqual(Primitives.Kupyna512(File.ReadAllBytes(Path.Combine(sb.Data, "Тека-1", "звіт.pdf")))), "хеш файлу в знімку");

        // «Звірити з бекапом»: файл на диску знаходиться в знімку за своїм шляхом, чужий — ні.
        var pdfOnDisk = Path.Combine(sb.Data, "Тека-1", "звіт.pdf");
        Assert.True(Skhovok.Core.Hashing.FileHasher.FindInSnapshot(loaded, pdfOnDisk) is { } hit && hit.Path == pdf.Path, "файл знайдено в знімку за шляхом на диску");
        Assert.True(Skhovok.Core.Hashing.FileHasher.FindInSnapshot(loaded, Path.Combine(sb.Root, "чужий.txt")) is null, "файл поза джерелами не знаходиться");

        // Повторне відновлення в ту саму теку: наявне не перезаписується.
        var again = new RestoreEngine(repo, new BackupProgress()).Run(loaded, sb.Out);
        Assert.Equal(6, again.Skipped, "наявні файли пропущено");
    }

    static void Incremental()
    {
        using var sb = new Sandbox();
        MakeTree(sb);
        using var repo = sb.NewRepo(out _);
        var cache = FileCache.InMemory();
        var first = Backup(repo, sb.Source(), cache);
        Assert.True(first.UploadedBytes > 3_000_000, "перший бекап заливає дані");

        var p2 = new BackupProgress();
        var second = Backup(repo, sb.Source(), cache, p2);
        Assert.Equal(0L, second.UploadedBytes, "без змін — нічого не заливається");
        Assert.Equal(6L, p2.FromCache, "усі файли з кешу, без читання");

        sb.Write("новий.txt", "новий файл"u8.ToArray());
        File.Delete(Path.Combine(sb.Data, "акт №1.txt"));
        var third = Backup(repo, sb.Source(), cache);
        Assert.True(third.UploadedBytes is > 0 and < 100_000, $"залито лише новий файл ({third.UploadedBytes} байтів)");
        Assert.True(third.Entries.Any(e => e.Path.EndsWith("новий.txt")), "новий файл у знімку");
        Assert.True(!third.Entries.Any(e => e.Path.EndsWith("акт №1.txt")), "видалений файл зник з нового знімка");

        // А в старому знімку видалений файл лишився — і відновлюється.
        var res = new RestoreEngine(repo, new BackupProgress()).Run(Snapshot.Load(repo, first.Name), sb.Out, "Тест джерело/акт №1.txt");
        Assert.True(res.Ok && File.Exists(Path.Combine(sb.Out, "Тест джерело", "акт №1.txt")), "видалений файл відновлено зі старої версії");
    }

    static void LargeFileDedup()
    {
        using var sb = new Sandbox();
        var data = RandomNumberGenerator.GetBytes(40 * 1024 * 1024);
        var path = sb.Write("велике.bin", data);
        using var repo = sb.NewRepo(out _);
        Backup(repo, sb.Source());
        // Вставка 1000 байтів посередині: блоки до і після вставки мають лишитися тими самими.
        var changed = data[..(20 * 1024 * 1024)].Concat(RandomNumberGenerator.GetBytes(1000)).Concat(data[(20 * 1024 * 1024)..]).ToArray();
        File.WriteAllBytes(path, changed);
        var snap = Backup(repo, sb.Source(), FileCache.InMemory());
        Assert.True(snap.NewBytes < 20 * 1024 * 1024, $"після вставки в середину нових даних {Format.Bytes(snap.NewBytes)} з 40 МіБ");
        var res = new RestoreEngine(repo, new BackupProgress()).Run(Snapshot.Load(repo, snap.Name), sb.Out);
        Assert.True(res.Ok && File.ReadAllBytes(Path.Combine(sb.Out, "Тест джерело", "велике.bin")).AsSpan().SequenceEqual(changed), "змінений файл відновлюється точно");
    }

    static void ExclusionsWork()
    {
        using var sb = new Sandbox();
        sb.Write("src/main.rs", "fn main(){}"u8.ToArray());
        sb.Write("target/debug/app.exe", RandomNumberGenerator.GetBytes(1000));
        sb.Write("web/node_modules/x/index.js", "x"u8.ToArray());
        sb.Write("vendor/winapi-x86/lib.rs", "x"u8.ToArray());
        sb.Write("vendor/serde/lib.rs", "x"u8.ToArray());
        sb.Write("notes.tmp", "x"u8.ToArray());
        using var repo = sb.NewRepo(out _);
        var src = sb.Source(SourceProfile.Code);
        src.ExtraExcludes = ["vendor/winapi*", "*.tmp"];
        var paths = Backup(repo, src).Entries.Select(e => e.Path).ToHashSet();
        Assert.True(paths.Contains("Тест джерело/src/main.rs"), "код лишився");
        Assert.True(paths.Contains("Тест джерело/vendor/serde/lib.rs"), "vendor/serde лишився");
        Assert.True(!paths.Any(p => p.Contains("/target")), "target виключено");
        Assert.True(!paths.Any(p => p.Contains("node_modules")), "node_modules виключено на будь-якій глибині");
        Assert.True(!paths.Any(p => p.Contains("winapi")), "шаблон зі шляхом");
        Assert.True(!paths.Any(p => p.EndsWith(".tmp")), "шаблон імені");

        // «*.lock»: в агента — замки (пропускаються), у коді — Cargo.lock / yarn.lock (зберігаються обов'язково).
        var agent = Exclusions.For(new SourceSetting { Profile = SourceProfile.Agent });
        var code = Exclusions.For(new SourceSetting { Profile = SourceProfile.Code });
        foreach (var (rel, name) in new[] { (".sqlite-maintenance.lock", ".sqlite-maintenance.lock"),
                                            ("thread-writer-locks/01a1.lock", "01a1.lock"), ("auth.json.lock", "auth.json.lock") })
            Assert.True(agent.IsExcluded(rel, name), $"агент: «{rel}» пропускається");
        Assert.True(!agent.IsExcluded("sessions/2026/rollout.jsonl", "rollout.jsonl"), "агент: розмови лишаються");
        Assert.True(!agent.IsExcluded("memories/locks.md", "locks.md"), "агент: «locks.md» — не замок, лишається");
        foreach (var name in new[] { "Cargo.lock", "yarn.lock", "poetry.lock", "composer.lock", "flake.lock" })
            Assert.True(!code.IsExcluded(name, name), $"код: «{name}» зберігається");
    }

    static void MissingSourceReported()
    {
        using var sb = new Sandbox();
        sb.Write("a.txt", "a"u8.ToArray());
        using var repo = sb.NewRepo(out _);
        var missing = new SourceSetting { Name = "Нема", Path = Path.Combine(sb.Root, "не-існує") };
        var snap = new BackupEngine(repo, FileCache.InMemory(), new BackupProgress()).Run([sb.Source(), missing]);
        Assert.True(!snap.IsComplete, "знімок позначено неповним");
        Assert.True(snap.Errors.Any(e => e.Path == "Нема"), "помилка називає джерело");
        Assert.Equal(1, snap.FileCount, "наявне джерело збережено");
    }

    static void FileSource()
    {
        using var sb = new Sandbox();
        var file = sb.Write("звіт за рік.docx", RandomNumberGenerator.GetBytes(70_000));
        sb.Write("сусід.txt", "не має потрапити"u8.ToArray()); // поруч у тій самій теці — не джерело
        using var repo = sb.NewRepo(out _);
        var src = new SourceSetting { Name = "Звіт", Path = file };
        var cache = FileCache.InMemory();
        var snap = Backup(repo, src, cache);
        Assert.True(snap.IsComplete, "знімок повний");
        Assert.Equal(1, snap.FileCount, "у знімку рівно один файл");
        Assert.True(snap.Entries.Any(e => e.Type == EntryType.File && e.Path == "Звіт/звіт за рік.docx"), "файл лежить у теці з назвою джерела");
        Assert.True(FileHasher.FindInSnapshot(snap, file) is not null, "«Звірити з бекапом» знаходить файл-джерело");

        var p = new BackupProgress();
        Backup(repo, src, cache, p);
        Assert.Equal(1L, p.FromCache, "незмінений файл удруге не читається");

        var loaded = Snapshot.Load(repo, Snapshot.List(repo).First());
        var res = new RestoreEngine(repo, new BackupProgress()).Run(loaded, sb.Out);
        Assert.True(res.Ok, "відновлення без помилок");
        var back = Path.Combine(sb.Out, "Звіт", "звіт за рік.docx");
        Assert.True(File.ReadAllBytes(back).AsSpan().SequenceEqual(File.ReadAllBytes(file)), "байт у байт");
        Assert.Equal(1, Directory.GetFiles(sb.Out, "*", SearchOption.AllDirectories).Length, "сусідній файл не відновлено — його й не зберігали");
    }

    static string FirstPackPath(Sandbox sb) =>
        Directory.EnumerateFiles(Path.Combine(sb.Store, "packs"), "*.pack", SearchOption.AllDirectories).First();

    static void StorageSums()
    {
        using var sb = new Sandbox();
        MakeTree(sb);
        var sumsFile = Path.Combine(sb.Store, ChecksummedStorage.Sha256Sums);
        string pack;
        using (var repo = sb.NewRepo(out _))
        {
            Assert.True(File.Exists(sumsFile), "SHA256SUMS з'являється одразу при створенні сховища");
            Backup(repo, sb.Source());
            // Кожен файл сховища (крім самих сум) — у SHA256SUMS, і суми правильні.
            var onDisk = new FolderStorage(sb.Store).List("", recursive: true).Where(ChecksummedStorage.IsTracked).ToHashSet();
            Assert.Equal(onDisk.Count, repo.Checksums.Sums.Count, "кількість записів = кількість файлів сховища");
            foreach (var f in onDisk)
            {
                var (sha, md5) = repo.Checksums.Sums[f];
                var bytes = File.ReadAllBytes(Path.Combine(sb.Store, f));
                Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), sha, "SHA-256 " + f);
                Assert.Equal(Convert.ToHexString(MD5.HashData(bytes)), md5, "MD5 " + f);
            }
            pack = FirstPackPath(sb);
        }
        // Стандартний формат: той самий файл перевіряє звичайна перевірка файлів сум (як sha256sum -c).
        Assert.True(Skhovok.Core.Hashing.ChecksumFile.Verify(sumsFile).All(r => r.IsOk), "SHA256SUMS проходить як звичайний файл сум");
        Assert.True(Skhovok.Core.Hashing.ChecksumFile.Verify(Path.Combine(sb.Store, ChecksummedStorage.Md5Sums)).All(r => r.IsOk), "MD5SUMS теж");

        using (var repo = Repository.OpenWithPassword(new FolderStorage(sb.Store), Password))
        {
            var ok = new CheckEngine(repo, new BackupProgress()).Run(full: true);
            Assert.True(ok.Ok && ok.FilesHashed == repo.Checksums.Sums.Count, "повна перевірка звіряє SHA-256 кожного файлу");

            // Зіпсований байт у пакеті: повна перевірка називає саме розбіжність SHA-256.
            var bytes = File.ReadAllBytes(pack);
            bytes[^100] ^= 0x01;
            File.WriteAllBytes(pack, bytes);
            var bad = new CheckEngine(repo, new BackupProgress()).Run(full: true);
            Assert.True(bad.Problems.Any(p => p.Contains("SHA-256") && p.Contains(Path.GetFileName(pack))), "розбіжність SHA-256 названо: " + string.Join(" | ", bad.Problems));

            // Зниклий файл: помічає вже швидка перевірка.
            var snapFile = Directory.GetFiles(Path.Combine(sb.Store, RepoPaths.Snapshots)).First();
            File.Move(snapFile, snapFile + ".moved");
            var quick = new CheckEngine(repo, new BackupProgress()).Run(full: false);
            Assert.True(quick.Problems.Any(p => p.Contains(Path.GetFileName(snapFile)) && p.Contains("немає")), "зниклий файл помічено швидкою перевіркою");
        }
    }

    static void FullCheckSchedule()
    {
        var now = new DateTime(2026, 11, 22, 21, 5, 0, DateTimeKind.Utc);
        var week = new ScheduleSetting { FullCheckDays = 7 };
        Assert.Equal(7, new ScheduleSetting().FullCheckDays, "за замовчуванням — раз на тиждень");
        Assert.True(week.FullCheckDue(null, now), "ще не було — робити одразу");
        Assert.True(!week.FullCheckDue(now.AddDays(-1), now), "день тому — рано");
        Assert.True(!week.FullCheckDue(now.AddDays(-6), now), "6 днів — рано");
        Assert.True(week.FullCheckDue(now.AddDays(-7), now), "рівно тиждень — пора");
        // Бекап о 21:00, а минулого тижня перевірка скінчилась о 21:50 — не відкладати ще на добу.
        Assert.True(week.FullCheckDue(now.AddDays(-7).AddMinutes(45), now), "тиждень без 45 хв — теж пора");
        Assert.True(!new ScheduleSetting { FullCheckDays = 0 }.FullCheckDue(null, now), "0 — ніколи");
        var round = AppSettings.Parse(new AppSettings { Schedule = new ScheduleSetting { FullCheckDays = 3 } }.Serialize());
        Assert.Equal(3, round.Schedule.FullCheckDays, "зберігається в налаштуваннях");
        Assert.Equal(7, AppSettings.Parse("{\"Schedule\":{\"Enabled\":true}}"u8.ToArray()).Schedule.FullCheckDays, "старі налаштування — 7");
    }

    static void DefaultSourcesFile()
    {
        using var sb = new Sandbox();
        Assert.Equal(0, AppSettings.CreateDefault(null).Sources.Count, "без файлу — порожньо (у коді тек немає)");
        Assert.Equal(0, AppSettings.CreateDefault(Path.Combine(sb.Root, "немає.json")).Sources.Count, "файлу немає — порожньо");
        var json = Path.Combine(sb.Root, "default-sources.json");
        var rel = Path.GetRelativePath(Path.GetTempPath(), sb.Data);
        File.WriteAllText(json, "[{\"Name\":\"Дані\",\"Path\":\"%TEMP%/" + rel.Replace('\\', '/') + "\",\"Profile\":\"Code\",\"ExtraExcludes\":[\"*.db-shm\"]}," +
                                "{\"Name\":\"Нема\",\"Path\":\"" + sb.Root.Replace('\\', '/') + "/немає-такої\"}]");
        var s = AppSettings.CreateDefault(json);
        Assert.Equal(1, s.Sources.Count, "лише наявна тека");
        Assert.True(Directory.Exists(s.Sources[0].Path) && s.Sources[0].Profile == SourceProfile.Code && s.Sources[0].ExtraExcludes.Contains("*.db-shm"), "шлях, профіль і винятки прочитано");
    }

    static void CheckFindsCorruption()
    {
        using var sb = new Sandbox();
        MakeTree(sb);
        using var repo = sb.NewRepo(out _);
        Backup(repo, sb.Source());
        Assert.True(new CheckEngine(repo, new BackupProgress()).Run(full: true).Ok, "чисте сховище проходить повну перевірку");
        var pack = FirstPackPath(sb);
        var bytes = File.ReadAllBytes(pack);
        bytes[200] ^= 0xFF;
        File.WriteAllBytes(pack, bytes);
        Assert.True(new CheckEngine(repo, new BackupProgress()).Run(full: false).Ok, "швидка перевірка вмісту не читає (очікувано)");
        Assert.True(!new CheckEngine(repo, new BackupProgress()).Run(full: true).Ok, "повна перевірка знаходить зіпсований байт");
        File.Delete(pack);
        Assert.True(!new CheckEngine(repo, new BackupProgress()).Run(full: false).Ok, "швидка перевірка знаходить зниклий пакет");
    }

    /// <summary>Сховище, що рахує завантаження кожного файлу (повна перевірка має брати пакет один раз).</summary>
    sealed class CountingStorage(IStorage inner) : IStorage
    {
        public readonly Dictionary<string, int> Reads = new(StringComparer.Ordinal);
        public string Description => inner.Description;
        public bool Exists(string path) => inner.Exists(path);
        public long Size(string path) => inner.Size(path);
        public DateTime ModifiedUtc(string path) => inner.ModifiedUtc(path);
        public byte[] ReadAll(string path) { Reads[path] = Reads.GetValueOrDefault(path) + 1; return inner.ReadAll(path); }
        public byte[] ReadRange(string path, long offset, int length) { Reads[path] = Reads.GetValueOrDefault(path) + 1; return inner.ReadRange(path, offset, length); }
        public void WriteAll(string path, ReadOnlySpan<byte> data, bool overwrite = false) => inner.WriteAll(path, data, overwrite);
        public void Delete(string path) => inner.Delete(path);
        public IReadOnlyList<string> List(string dir, bool recursive = false) => inner.List(dir, recursive);
    }

    static void FullCheckVerifiesEveryFile()
    {
        using var sb = new Sandbox();
        MakeTree(sb);
        var counting = new CountingStorage(new FolderStorage(sb.Store));
        var (repo, _) = Repository.Create(counting, Password, FastArgon);
        using (repo)
        {
            Backup(repo, sb.Source());
            sb.Write("Тека-1/звіт.pdf", RandomNumberGenerator.GetBytes(310_000)); // друга версія з іншим вмістом
            Backup(repo, sb.Source());

            counting.Reads.Clear();
            var ok = new CheckEngine(repo, new BackupProgress()).Run(full: true);
            Assert.True(ok.Ok, "чисте сховище: " + string.Join(" | ", ok.Problems));
            // 6 файлів першої версії + новий вміст звіту в другій; незмінені файли другої версії не звіряються вдруге.
            Assert.Equal(7, ok.FilesVerified, "кожен різний файл усіх версій звірено за Купиною-512");
            Assert.True(ok.BytesVerified > 3 * 1024 * 1024, $"обсяг звіреного: {ok.BytesVerified}");
            var packReads = counting.Reads.Where(kv => kv.Key.StartsWith(RepoPaths.Packs + "/", StringComparison.Ordinal)).ToList();
            Assert.True(packReads.Count == ok.Packs && packReads.All(kv => kv.Value == 1),
                "кожен пакет завантажено рівно раз: " + string.Join(", ", packReads.Select(kv => $"{kv.Key}={kv.Value}")));
            Assert.Equal(ok.Packs, ok.PackDownloads, "лічильник завантажень");

            // Знімок підписаний ключем, тож підробити його може лише власник ключа — але перевірка має звіряти,
            // а не вірити: хибна Купина і хибний розмір у записі знімка ловляться, хоч блоки цілі.
            var name = Snapshot.List(repo)[^1];
            var snap = Snapshot.Load(repo, name);
            SnapshotEntry Forge(SnapshotEntry e, bool kupyna) => new()
            {
                Type = e.Type, Path = e.Path, Size = kupyna ? e.Size : e.Size + 1, ModifiedUtc = e.ModifiedUtc, CreatedUtc = e.CreatedUtc,
                Attributes = e.Attributes, Chunks = e.Chunks,
                Kupyna512 = kupyna ? e.Kupyna512.Select((b, i) => i == 0 ? (byte)(b ^ 1) : b).ToArray() : e.Kupyna512,
            };
            snap.Entries = snap.Entries.Select(e => e.Path.EndsWith("великий.zip") ? Forge(e, kupyna: true)
                                                  : e.Path.EndsWith("акт №1.txt") ? Forge(e, kupyna: false) : e).ToList();
            repo.Storage.Delete(RepoPaths.Snapshot(name));
            snap.Save(repo);
            var bad = new CheckEngine(repo, new BackupProgress()).Run(full: true);
            Assert.True(bad.Problems.Any(p => p.Contains("великий.zip") && p.Contains("Купина-512")), "хибну Купину знайдено: " + string.Join(" | ", bad.Problems));
            Assert.True(bad.Problems.Any(p => p.Contains("акт №1.txt") && p.Contains("байтів")), "хибний розмір знайдено: " + string.Join(" | ", bad.Problems));
            Assert.True(new CheckEngine(repo, new BackupProgress()).Run(full: false).Ok, "швидка перевірка вмісту не складає (очікувано)");
        }
    }

    static void RestoreDetectsCorruption()
    {
        using var sb = new Sandbox();
        sb.Write("один.bin", RandomNumberGenerator.GetBytes(100_000));
        using var repo = sb.NewRepo(out _);
        var snap = Backup(repo, sb.Source());
        var pack = FirstPackPath(sb);
        var bytes = File.ReadAllBytes(pack);
        bytes[100] ^= 0x01;
        File.WriteAllBytes(pack, bytes);
        var res = new RestoreEngine(repo, new BackupProgress()).Run(Snapshot.Load(repo, snap.Name), sb.Out);
        Assert.True(!res.Ok, "відновлення повідомляє про помилку");
        Assert.True(!File.Exists(Path.Combine(sb.Out, "Тест джерело", "один.bin")), "зіпсований файл не з'являється на диску");
    }

    static void NewMachine()
    {
        using var sb = new Sandbox();
        MakeTree(sb);
        string name;
        using (var repo = sb.NewRepo(out _)) name = Backup(repo, sb.Source()).Name;
        // «Новий ПК»: немає ні кешу, ні збереженого ключа — тільки тека сховища і пароль.
        using var fresh = Repository.OpenWithPassword(new FolderStorage(sb.Store), Password);
        Assert.Equal(name, Snapshot.List(fresh).Single(), "знімок видно");
        var res = new RestoreEngine(fresh, new BackupProgress()).Run(Snapshot.Load(fresh, name), sb.Out);
        Assert.True(res.Ok, "відновлено");
        AssertTreesEqual(sb.Data, Path.Combine(sb.Out, "Тест джерело"));
    }

    static void RetentionSelection()
    {
        // 60 знімків: по одному щодня о 12:00 за 60 днів до 01.03.2026.
        var names = Enumerable.Range(0, 60).Select(i => new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc).AddDays(-i))
            .Select(t => $"{t:yyyyMMdd-HHmmss}-0000000{(char)('a' + 0)}").ToList();
        var keep = Retention.SelectToKeep(names, new RetentionPolicy { KeepLast = 3, KeepDaily = 7, KeepWeekly = 4, KeepMonthly = 6 });
        Assert.True(keep.Contains(names[0]), "найновіший лишається");
        Assert.True(keep.Count is >= 7 and <= 3 + 7 + 4 + 6, $"кількість у межах політики ({keep.Count})");
        Assert.True(keep.Contains(names.Last()) || keep.Count(n => n.StartsWith("202601")) >= 1, "є знімок за січень");
    }

    static void PruneKeepsData()
    {
        using var sb = new Sandbox();
        MakeTree(sb);
        using var repo = sb.NewRepo(out _);
        var cache = FileCache.InMemory();
        var names = new List<string>();
        for (int i = 0; i < 4; i++)
        {
            sb.Write($"версія-{i}.bin", RandomNumberGenerator.GetBytes(2_000_000));
            if (i > 0) File.Delete(Path.Combine(sb.Data, $"версія-{i - 1}.bin"));
            names.Add(Backup(repo, sb.Source(), cache).Name);
            Thread.Sleep(1100); // імена знімків — з точністю до секунди
        }
        var r = new PruneEngine(repo, new BackupProgress()).Run(new RetentionPolicy { KeepLast = 1, KeepDaily = 0, KeepWeekly = 0, KeepMonthly = 0 });
        Assert.Equal(3, r.SnapshotsRemoved, "лишився один знімок");
        Assert.True(r.PacksRemoved + r.PacksRepacked > 0, "щось прибрано");
        Assert.True(new CheckEngine(repo, new BackupProgress()).Run(full: true).Ok, "після чистки сховище ціле");
        var res = new RestoreEngine(repo, new BackupProgress()).Run(Snapshot.Load(repo, names[^1]), sb.Out);
        Assert.True(res.Ok, "останній знімок відновлюється");
        AssertTreesEqual(sb.Data, Path.Combine(sb.Out, "Тест джерело"));
    }

    static void ChangePassword()
    {
        using var sb = new Sandbox();
        sb.Write("a.txt", "дані"u8.ToArray());
        using (var repo = sb.NewRepo(out _))
        {
            Backup(repo, sb.Source());
            repo.ChangePassword("новий довгий пароль 2026");
        }
        var st = new FolderStorage(sb.Store);
        Assert.Throws<WrongPasswordException>(() => Repository.OpenWithPassword(st, Password), "старий пароль більше не підходить");
        using var reopened = Repository.OpenWithPassword(st, "новий довгий пароль 2026");
        Assert.True(new RestoreEngine(reopened, new BackupProgress()).Run(Snapshot.Load(reopened, Snapshot.List(reopened)[0]), sb.Out).Ok, "дані доступні з новим паролем");
    }

    static void NoPlaintextLeaks()
    {
        using var sb = new Sandbox();
        var marker = "СЕКРЕТНИЙ-МАРКЕР-0451";
        sb.Write($"{marker}.txt", System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(marker + " ", 1000))));
        using var repo = sb.NewRepo(out _);
        Backup(repo, sb.Source());
        var needleUtf8 = System.Text.Encoding.UTF8.GetBytes(marker);
        var needleUtf16 = System.Text.Encoding.Unicode.GetBytes(marker);
        foreach (var f in Directory.EnumerateFiles(sb.Store, "*", SearchOption.AllDirectories))
        {
            Assert.True(!f.Contains(marker), "ім'я файлу не потрапляє в імена файлів сховища");
            var b = File.ReadAllBytes(f);
            Assert.True(b.AsSpan().IndexOf(needleUtf8) < 0 && b.AsSpan().IndexOf(needleUtf16) < 0, "маркер не знайдено у відкритому вигляді в " + Path.GetFileName(f));
        }
    }
}
