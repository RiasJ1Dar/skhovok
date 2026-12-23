using System.Security.Cryptography;
using Skhovok.Core.Backup;
using Skhovok.Core.Crypto;
using Skhovok.Core.Maintenance;
using Skhovok.Core.Receive;
using Skhovok.Core.Repo;
using Skhovok.Core.Settings;
using Skhovok.Core.Storage;

namespace Skhovok.Checks;

/// <summary>Кілька ПК в одному сховищі й отримання тек одного ПК на іншому. Другий ПК — те саме сховище з іншим <see cref="Origin"/>.</summary>
public static class ReceiveChecks
{
    static readonly Argon2Settings FastArgon = new(8 * 1024, 1, 1, Primitives.Random(32));
    static readonly Origin Desk = new("СТАЦІОНАР", "Олена"), Laptop = new("НОУТБУК", "Олена");
    static readonly RetentionPolicy OnlyLast = new() { KeepLast = 1, KeepWeekly = 0 };
    static readonly GuardSetting Guard = new();

    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Кілька ПК: чистка одного не чіпає версій іншого, «остання» і «попередня» — свої", PruneKeepsOthers);
        yield return ("Кілька ПК: бекап під час чужої чистки — чистка відступає, дані цілі", PruneYieldsToBackup);
        yield return ("Кілька ПК: чистка встигла першою — бекап помічає втрату блоків і не лишає знімка з дірами", BackupNoticesPrune);
        yield return ("Кілька ПК: налаштування в сховищі — у кожного свої; новий ПК починає без чужого розкладу", SettingsPerComputer);
        yield return ("Отримання: байт у байт, повтор нічого не качає, оновлене замінюється, видалене там лишається тут", ReceiveBasics);
        yield return ("Отримання: змінене тут не затирається — чужа версія лягає поруч", ReceiveKeepsLocalEdits);
        yield return ("Отримання: файли, що вже були в теці, не затираються; без пам'яті про отримане — теж", ReceiveIntoUsedFolder);
        yield return ("Отримання: масова заміна (шифрувальник на тому ПК) зупиняється, доки не дозволить людина", ReceiveGuard);
        yield return ("Отримання: зайнятий і «лише для читання» файл, тека замість файлу, зіпсований пакет", ReceiveTrouble);
        yield return ("Отримання: куди можна й куди не можна класти; коли пора", ReceiveTargets);
        yield return ("Кілька ПК: індекс чи версію прибрав інший ПК саме під час читання — перечитуємо, а не падаємо", VanishedFilesAreTolerated);
        yield return ("Спільна тека: файл сховища на мить зайнятий іншим ПК — запис, читання й видалення чекають", BusyFileIsRetried);
    }

    sealed class Two : IDisposable
    {
        public readonly string Root = Path.Combine(Path.GetTempPath(), "skhovok-checks", Guid.NewGuid().ToString("N")[..8]);
        public string Data => Path.Combine(Root, "там");
        public string Here => Path.Combine(Root, "тут");
        public string Store => Path.Combine(Root, "сховище");
        public readonly Repository A, B;
        public readonly ReceiveState State = new();

        public Two()
        {
            Directory.CreateDirectory(Data);
            (A, _) = Repository.Create(new FolderStorage(Store), "дуже-довгий тестовий пароль", FastArgon);
            B = Repository.OpenWithMasterKey(new FolderStorage(Store), A.ExportMasterKey());
        }

        public void Dispose()
        {
            A.Dispose();
            B.Dispose();
            foreach (var f in Directory.Exists(Here) ? Directory.EnumerateFiles(Here, "*", SearchOption.AllDirectories) : [])
                File.SetAttributes(f, FileAttributes.Normal);
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }

        public void There(string rel, string text) => Put(Data, rel, System.Text.Encoding.UTF8.GetBytes(text));
        public static void Put(string root, string rel, byte[] data)
        {
            var p = Path.Combine(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(p, data);
        }
        public string Read(string rel) => File.ReadAllText(Path.Combine(Here, rel));

        public Snapshot Backup(Repository? repo = null, Origin? who = null, string? folder = null, string name = "Робота")
        {
            repo ??= A;
            repo.ReloadIndex();
            return new BackupEngine(repo, FileCache.InMemory(), new BackupProgress()) { Origin = who ?? Desk }
                .Run([new SourceSetting { Name = name, Path = folder ?? Data }]);
        }

        public ReceiveResult Receive(bool allowMass = false, GuardSetting? guard = null, ReceiveState? state = null)
        {
            B.ReloadIndex();
            var last = Origins.LatestOf(B, Desk) ?? throw new InvalidOperationException("немає версій");
            return new ReceiveEngine(B, new BackupProgress()).Run(Snapshot.Load(B, last), "Робота", Here, state ?? State, guard ?? Guard, allowMass);
        }
    }

    static byte[] Rnd(int n) => RandomNumberGenerator.GetBytes(n);

    static void PruneKeepsOthers()
    {
        using var t = new Two();
        var laptopData = Path.Combine(t.Root, "ноутбук");
        Two.Put(laptopData, "унікальне.bin", Rnd(200_000));
        var l1 = t.Backup(t.B, Laptop, laptopData);
        t.There("а.txt", "1");
        var d1 = t.Backup();
        t.There("а.txt", "2");
        var d2 = t.Backup();

        Assert.Equal(d2.Name, Origins.LatestOf(t.A, Desk)!, "остання стаціонара");
        Assert.Equal(l1.Name, Origins.LatestOf(t.A, Laptop)!, "остання ноутбука, хоч у сховищі є новіші");
        Assert.Equal(d1.Name, Origins.Previous(t.A, d2.Name)!, "попередня — того ж ПК");
        Assert.True(Origins.Previous(t.A, d1.Name) is null, "чужа версія — не попередня");
        Assert.Equal("СТАЦІОНАР|НОУТБУК", string.Join("|", Origins.All(t.A).Select(o => o.Origin.Host)), "перелік ПК");
        Assert.True(new Origin("ноутбук", "олена").Equals(Laptop), "регістр назви ПК не важить");

        new PruneEngine(t.A, new BackupProgress()) { Origin = Desk }.Run(OnlyLast);
        Assert.Equal(string.Join("|", new[] { l1.Name, d2.Name }.Order(StringComparer.Ordinal)), string.Join("|", Snapshot.List(t.A)), "прибрано лише свою стару");
        t.B.ReloadIndex();
        Assert.True(new CheckEngine(t.B, new BackupProgress()).Run(full: true).Ok, "після чистки все сховище ціле, разом із чужою версією");
    }

    static void PruneYieldsToBackup()
    {
        using var t = new Two();
        t.There("спільне.bin", "перша версія " + new string('x', 5000));
        t.Backup();
        t.There("спільне.bin", "друга");
        t.Backup();
        // Ноутбук робить бекап файлу, блоки якого є лише у версії, яку стаціонар саме чистить.
        var laptopData = Path.Combine(t.Root, "ноутбук");
        Two.Put(laptopData, "спільне.bin", System.Text.Encoding.UTF8.GetBytes("перша версія " + new string('x', 5000)));
        t.B.ReloadIndex();
        var cut = new PruneEngine(t.A, new BackupProgress()) { Origin = Desk, BeforeDelete = () => t.Backup(t.B, Laptop, laptopData) };
        cut.Run(OnlyLast);
        t.B.ReloadIndex();
        var check = new CheckEngine(t.B, new BackupProgress()).Run(full: true);
        Assert.True(check.Ok, "жодна версія не втратила блоків: " + string.Join("; ", check.Problems));
        // Наступна чистка вже без суперника і теж нічого не ламає.
        t.A.ReloadIndex();
        new PruneEngine(t.A, new BackupProgress()) { Origin = Desk }.Run(OnlyLast);
        t.B.ReloadIndex();
        Assert.True(new CheckEngine(t.B, new BackupProgress()).Run(full: true).Ok, "і після наступної чистки");
    }

    static void BackupNoticesPrune()
    {
        using var t = new Two();
        t.There("спільне.bin", "перша версія " + new string('x', 5000));
        t.Backup();
        t.There("спільне.bin", "друга");
        t.Backup();
        var laptopData = Path.Combine(t.Root, "ноутбук");
        Two.Put(laptopData, "спільне.bin", System.Text.Encoding.UTF8.GetBytes("перша версія " + new string('x', 5000)));
        t.B.ReloadIndex(); // ноутбук уже знає про старі блоки…
        new PruneEngine(t.A, new BackupProgress()) { Origin = Desk }.Run(OnlyLast); // …а стаціонар їх прибрав
        var engine = new BackupEngine(t.B, FileCache.InMemory(), new BackupProgress()) { Origin = Laptop };
        SourceSetting[] src = [new() { Name = "Робота", Path = laptopData }];
        Assert.Throws<VaultChangedException>(() => engine.Run(src), "бекап помічає, що блоків уже немає");
        Assert.True(Origins.LatestOf(t.B, Laptop) is null, "знімка з дірами не лишилось");
        engine.Run(src);
        t.B.ReloadIndex();
        Assert.True(new CheckEngine(t.B, new BackupProgress()).Run(full: true).Ok, "повторний бекап — цілий");
    }

    static void SettingsPerComputer()
    {
        using var t = new Two();
        var desk = new AppSettings { Sources = [new() { Name = "Є", Path = t.Data }, new() { Name = "Нема", Path = Path.Combine(t.Root, "немає") }] };
        desk.Schedule.Enabled = true;
        desk.Mirror = new() { Enabled = true, Path = @"E:\копія" };
        desk.Receive.Add(Laptop, "Фото", Path.Combine(t.Root, "фото"), []);
        SettingsVault.Save(t.A, desk, Desk);

        var fresh = SettingsVault.Load(t.B, Laptop)!;
        Assert.Equal("True|False", string.Join("|", fresh.Sources.Select(s => s.Enabled)), "чого тут немає — без галочки");
        Assert.True(!fresh.Schedule.Enabled && !fresh.Mirror.Enabled && fresh.Receive.Items.Count == 0, "розклад, друга копія й отримання — не чужі");

        for (int i = 0; i < 6; i++) SettingsVault.Save(t.B, new AppSettings { Threads = 7 }, Laptop);
        var back = SettingsVault.Load(t.A, Desk)!;
        Assert.Equal(2, back.Sources.Count, "свої налаштування не витіснив інший ПК");
        Assert.True(back.Schedule.Enabled && back.Mirror.Enabled && back.Receive.Items.Count == 1, "і повертаються повністю");
        Assert.Equal(7, SettingsVault.Load(t.A, Laptop)!.Threads, "ноутбук має свої");
        Assert.Equal(4, t.A.Storage.List(RepoPaths.Settings).Count, "по три останні на ПК, не більше");
        Assert.True(!t.A.Storage.List(RepoPaths.Settings).Any(f => f.Contains("НОУТБУК", StringComparison.OrdinalIgnoreCase)), "назви ПК в іменах файлів немає");
    }

    static void ReceiveBasics()
    {
        using var t = new Two();
        t.There("акт №1.txt", "перший");
        t.There("Тека/звіт.txt", "звіт 1");
        t.There("порожній.txt", "");
        Two.Put(t.Data, "Тека/великий.bin", Rnd(2_500_000));
        Directory.CreateDirectory(Path.Combine(t.Data, "порожня тека"));
        t.Backup();
        var r = t.Receive();
        Assert.True(r.Ok, "без помилок: " + string.Join("; ", r.Errors.Select(e => e.Message)));
        Assert.Equal(4, r.Created, "усі файли отримано");
        Assert.True(Directory.Exists(Path.Combine(t.Here, "порожня тека")), "порожня тека теж");
        foreach (var f in Directory.EnumerateFiles(t.Data, "*", SearchOption.AllDirectories))
        {
            var g = Path.Combine(t.Here, Path.GetRelativePath(t.Data, f));
            Assert.True(File.ReadAllBytes(f).AsSpan().SequenceEqual(File.ReadAllBytes(g)), "байт у байт: " + g);
            Assert.Equal(File.GetLastWriteTimeUtc(f), File.GetLastWriteTimeUtc(g), "дата " + g);
        }

        var again = t.Receive();
        Assert.Equal("0/0/4/0", $"{again.Created}/{again.Updated}/{again.Same}/{again.Bytes}", "повтор нічого не качає");

        t.There("Тека/звіт.txt", "звіт 2, довший");
        t.There("новий.txt", "новий");
        File.Delete(Path.Combine(t.Data, "акт №1.txt"));
        File.Delete(Path.Combine(t.Here, "порожній.txt"));
        t.Backup();
        var next = t.Receive();
        Assert.Equal("2/1", $"{next.Created}/{next.Updated}", "новий і стертий тут — створено, змінений — замінено");
        Assert.Equal("звіт 2, довший", t.Read("Тека/звіт.txt"), "нова версія");
        Assert.Equal("перший", t.Read("акт №1.txt"), "видалене там лишається тут");
        Assert.True(!Directory.EnumerateFiles(t.Here, "*.skhovok-tmp", SearchOption.AllDirectories).Any(), "тимчасових файлів не лишилось");
        t.There("чуже.txt", "x");
        t.Backup(folder: t.Data, name: "Інша назва");
        Assert.Throws<InvalidOperationException>(() => t.Receive(), "теку на тому ПК прибрали зі списку — кажемо, а не мовчимо");
    }

    static void ReceiveKeepsLocalEdits()
    {
        using var t = new Two();
        t.There("звіт.txt", "спільна основа");
        t.There("лише тут.txt", "основа");
        t.There("чіпали дату.txt", "основа");
        t.Backup();
        t.Receive();
        Two.Put(t.Here, "звіт.txt", "правка тут"u8.ToArray());
        Two.Put(t.Here, "лише тут.txt", "правка тут"u8.ToArray());
        File.SetLastWriteTimeUtc(Path.Combine(t.Here, "чіпали дату.txt"), DateTime.UtcNow);
        t.There("звіт.txt", "правка там");
        t.There("чіпали дату.txt", "нова версія");
        t.Backup();

        var r = t.Receive();
        Assert.Equal("1/1/1", $"{r.Beside}/{r.KeptLocal}/{r.Updated}", "поруч / не чіпали / замінено");
        Assert.Equal("правка тут", t.Read("звіт.txt"), "правка людини ціла");
        Assert.Equal("правка там", t.Read("звіт (з СТАЦІОНАР).txt"), "версія того ПК — поруч");
        Assert.Equal("правка тут", t.Read("лише тут.txt"), "змінене лише тут не чіпали");
        Assert.Equal("нова версія", t.Read("чіпали дату.txt"), "зміна самої дати — не правка");

        Assert.Equal(0, t.Receive().Beside, "повтор не плодить копій");
        t.There("звіт.txt", "ще одна правка там");
        t.Backup();
        t.Receive();
        Assert.Equal("ще одна правка там", t.Read("звіт (з СТАЦІОНАР).txt"), "файл поруч оновлюється, а не множиться");
        Two.Put(t.Here, "звіт (з СТАЦІОНАР).txt", "правлю і цей"u8.ToArray());
        t.There("звіт.txt", "третя");
        t.Backup();
        Assert.True(t.Receive().Ok, "обидва змінено тут — без помилки");
        Assert.Equal("правлю і цей|правка тут", t.Read("звіт (з СТАЦІОНАР).txt") + "|" + t.Read("звіт.txt"), "і обидва цілі");
        Assert.Equal(4, Directory.GetFiles(t.Here).Length, "третього файлу немає");
        Assert.Equal("Тека/.налаштування (з ПК)|а/архів.tar (з ПК).gz", ReceiveEngine.BesideKey("Тека/.налаштування", "ПК") + "|" + ReceiveEngine.BesideKey("а/архів.tar.gz", "ПК"), "назва поруч");
    }

    static void ReceiveIntoUsedFolder()
    {
        using var t = new Two();
        t.There("той самий.txt", "однаковий");
        t.There("інший.txt", "там");
        t.Backup();
        Two.Put(t.Here, "той самий.txt", "однаковий"u8.ToArray());
        Two.Put(t.Here, "інший.txt", "тут уже лежало своє"u8.ToArray());
        Two.Put(t.Here, "моє.txt", "моє"u8.ToArray());
        var r = t.Receive();
        Assert.Equal("1/1/0", $"{r.Same}/{r.Beside}/{r.Updated}", "однаковий прийнято, інший — поруч");
        Assert.Equal("тут уже лежало своє|моє", t.Read("інший.txt") + "|" + t.Read("моє.txt"), "своє ціле");

        // Пам'ять про отримане зникла (нова установка): змінених тут не відрізнити — отже, нічого не затирати.
        t.There("той самий.txt", "нова");
        t.Backup();
        var blank = t.Receive(state: new ReceiveState());
        Assert.Equal(0, blank.Updated, "без пам'яті нічого не замінюємо");
        Assert.Equal("однаковий|нова", t.Read("той самий.txt") + "|" + t.Read("той самий (з СТАЦІОНАР).txt"), "нове — поруч");

        var path = Path.Combine(t.Root, "стан", "x.json");
        t.State.Snapshot = "v";
        t.State.Save(path);
        Assert.True(ReceiveState.Load(path).Files.ContainsKey("ТОЙ САМИЙ.TXT"), "стан читається назад, регістр не важить");
        File.WriteAllText(path, "{ обірвано");
        string? said = null;
        Assert.True(ReceiveState.Load(path, m => said = m).Files.Count == 0 && said is not null, "пошкоджений стан — порожній, і про це сказано");
    }

    static void ReceiveGuard()
    {
        using var t = new Two();
        for (int i = 0; i < 60; i++) t.There($"{i}.txt", "добрий " + i);
        t.Backup();
        t.Receive();
        for (int i = 0; i < 60; i++) t.There($"{i}.txt", "ЗАШИФРОВАНО " + i);
        t.There("викуп.txt", "платіть");
        t.Backup();
        var r = t.Receive();
        Assert.True(r.Hold is not null && !r.Ok, "отримання зупинено");
        Assert.Equal("добрий 7", t.Read("7.txt"), "цілі файли на місці");
        Assert.True(!File.Exists(Path.Combine(t.Here, "викуп.txt")), "жодного файлу не записано");
        Assert.True(t.Receive(guard: new GuardSetting { Enabled = false }).Hold is null, "сторожа вимкнено — не зупиняє");
        for (int i = 0; i < 60; i++) t.There($"{i}.txt", "справді моя правка " + i);
        t.Backup();
        Assert.True(t.Receive().Hold is not null, "знову питає");
        Assert.Equal(60, t.Receive(allowMass: true).Updated, "людина дозволила — замінено");
    }

    static void ReceiveTrouble()
    {
        using var t = new Two();
        t.There("зайнятий.txt", "1");
        t.There("лише читання.txt", "1");
        t.There("тека чи файл", "1");
        File.SetAttributes(Path.Combine(t.Data, "лише читання.txt"), FileAttributes.ReadOnly);
        t.Backup();
        Directory.CreateDirectory(Path.Combine(t.Here, "тека чи файл"));
        var first = t.Receive();
        Assert.Equal(1, first.Errors.Count, "файл не лягає на місце теки");
        Assert.Equal(2, first.Created, "решта отримана");

        File.SetAttributes(Path.Combine(t.Data, "лише читання.txt"), FileAttributes.Normal);
        t.There("зайнятий.txt", "22");
        t.There("лише читання.txt", "22");
        t.Backup();
        using (new FileStream(Path.Combine(t.Here, "зайнятий.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var busy = t.Receive();
            Assert.Equal(2, busy.Errors.Count, "зайнятий файл — помилка, а не падіння");
            Assert.Equal("22", t.Read("лише читання.txt"), "«лише для читання» замінюється");
        }
        Assert.Equal("1", t.Read("зайнятий.txt"), "зайнятий лишився старим");
        t.Receive();
        Assert.Equal("22", t.Read("зайнятий.txt"), "звільнився — оновився");

        t.There("новий.txt", "дані, які зіпсує хмара");
        t.Backup();
        foreach (var pack in Directory.EnumerateFiles(t.Store, "*.pack", SearchOption.AllDirectories).OrderBy(File.GetCreationTimeUtc).TakeLast(1).ToList())
        {
            var b = File.ReadAllBytes(pack);
            for (int i = b.Length / 3; i < b.Length; i += 7) b[i] ^= 0x55;
            File.WriteAllBytes(pack, b);
        }
        var bad = t.Receive();
        Assert.True(!bad.Ok && !File.Exists(Path.Combine(t.Here, "новий.txt")), "зіпсоване не з'являється на диску");
        Assert.True(!Directory.EnumerateFiles(t.Here, "*.skhovok-tmp", SearchOption.AllDirectories).Any(), "і тимчасових файлів немає");
    }

    /// <summary>Сховище, де файл зникає рівно тоді, коли його починають читати.</summary>
    sealed class Vanishing(IStorage inner) : IStorage
    {
        public Func<string, bool>? OnRead;
        public string Description => inner.Description;
        public bool Exists(string p) => inner.Exists(p);
        public long Size(string p) => inner.Size(p);
        public DateTime ModifiedUtc(string p) => inner.ModifiedUtc(p);
        public byte[] ReadAll(string p) { if (OnRead?.Invoke(p) == true) { OnRead = null; inner.Delete(p); } return inner.ReadAll(p); }
        public byte[] ReadRange(string p, long o, int n) => inner.ReadRange(p, o, n);
        public void WriteAll(string p, ReadOnlySpan<byte> d, bool overwrite = false) => inner.WriteAll(p, d, overwrite);
        public void Delete(string p) => inner.Delete(p);
        public IReadOnlyList<string> List(string d, bool recursive = false) => inner.List(d, recursive);
    }

    static void VanishedFilesAreTolerated()
    {
        var root = Directory.CreateTempSubdirectory("skhovok-gone-").FullName;
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "дані")).FullName;
            var st = new Vanishing(new FolderStorage(Path.Combine(root, "сховище")));
            var (repo, _) = Repository.Create(st, "пароль для перевірки", FastArgon);
            using (repo)
            {
                Snapshot Backup(Origin who, string text)
                {
                    File.WriteAllText(Path.Combine(data, "файл.txt"), text);
                    return new BackupEngine(repo, FileCache.InMemory(), new BackupProgress()) { Origin = who }.Run([new() { Name = "Дані", Path = data }]);
                }
                var old = Backup(Laptop, "старе ноутбука");
                var desk = Backup(Desk, "стаціонар");
                Backup(Laptop, "нове ноутбука");

                st.OnRead = p => p.StartsWith("index/", StringComparison.Ordinal);
                repo.ReloadIndex();
                Assert.True(st.OnRead is null && repo.LoadedIndexFiles.Count == 2, "індекс перечитано без зниклого файлу");

                repo.KnownOrigins.Clear();
                st.OnRead = p => p.Contains(old.Name, StringComparison.Ordinal);
                new PruneEngine(repo, new BackupProgress()) { Origin = Desk }.Run(OnlyLast, allowRepack: false);
                Assert.True(st.OnRead is null && Snapshot.List(repo).Contains(desk.Name), "зникла чужа версія не заважає чистці й не займає місця своєї");
                Assert.Equal(1, Origins.All(repo).Count(x => x.Origin.Equals(Laptop)), "інші версії ноутбука видно");
            }
        }
        finally { Directory.Delete(root, true); }
    }

    static void BusyFileIsRetried()
    {
        var dir = Directory.CreateTempSubdirectory("skhovok-busy-").FullName;
        try
        {
            var st = new FolderStorage(dir);
            var file = Path.Combine(dir, "SHA256SUMS");
            st.WriteAll("SHA256SUMS", "старе"u8);
            // Інший ПК читає (share) або антивірус тримає виключно (None) — і за пів секунди відпускає.
            void Busy(FileShare share, Action act)
            {
                var held = new FileStream(file, FileMode.Open, FileAccess.Read, share);
                var free = Task.Run(() => { Thread.Sleep(500); held.Dispose(); });
                try { act(); } finally { free.Wait(); }
            }
            Busy(FileShare.Read, () => st.WriteAll("SHA256SUMS", "нове"u8, overwrite: true));
            Assert.Equal("нове", File.ReadAllText(file), "заміна дочекалась");
            Busy(FileShare.None, () => Assert.Equal("нове", System.Text.Encoding.UTF8.GetString(st.ReadAll("SHA256SUMS")), "читання дочекалось"));
            Busy(FileShare.Read, () => st.Delete("SHA256SUMS"));
            Assert.True(!File.Exists(file), "видалення дочекалось");

            // Наявний файл без дозволу на заміну — помилка одразу, без очікування, і без сміття.
            st.WriteAll("пакет", "а"u8);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.Throws<IOException>(() => st.WriteAll("пакет", "б"u8), "наявне не замінюється мовчки");
            Assert.True(sw.ElapsedMilliseconds < 1000, "«уже існує» не повторюємо");
            Assert.Equal(1, Directory.GetFiles(dir).Length, "тимчасових файлів не лишилось");
        }
        finally { Directory.Delete(dir, true); }
    }

    static void ReceiveTargets()
    {
        var r = new ReceiveSetting();
        var service = @"C:\Users\Я\AppData\Local\Skhovok";
        void Bad(string path, string why) => Assert.Throws<ArgumentException>(() => r.Add(Desk, "Нова", path, [service, @"C:\Windows"]), why);
        r.Add(Desk, "Робота", @"D:\Отримане\Робота\", [service]);
        Assert.Equal(@"D:\Отримане\Робота", r.Items[0].Path, "шлях нормалізовано");
        Bad(@"D:\", "цілий диск");
        Bad("Робота", "відносний шлях");
        Bad(@"C:\Users\Я", "тека, в якій лежить ключ");
        Bad(service + @"\logs", "усередині службової");
        Bad(@"C:\Windows\Temp", "Windows");
        Bad(@"D:\Отримане", "навколо іншої отримуваної");
        Bad(@"D:\Отримане\Робота\Ще", "усередині іншої");
        Assert.Throws<ArgumentException>(() => r.Add(Desk, "Робота", @"D:\Деінде", []), "та сама тека двічі");
        r.Add(Laptop, "Робота", @"D:\Отримане\Робота 2", []);

        var now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(r.Due(null, now) && r.Due(now.AddHours(-2).AddMinutes(3), now) && !r.Due(now.AddHours(-1), now), "кожні 2 години, із запасом на неточність задачі");
        r.EveryHours = 0;
        Assert.True(!r.Due(null, now), "0 — лише кнопкою");
        r.EveryHours = 24;
        foreach (var i in r.Items) i.Enabled = false;
        Assert.True(!r.Due(null, now), "нема чого отримувати");
        var copy = AppSettings.Parse(new AppSettings { Receive = r }.Serialize()).Receive;
        Assert.Equal("24|НОУТБУК", $"{copy.EveryHours}|{copy.Items[1].Origin.Host}", "зберігається в налаштуваннях");
    }
}
