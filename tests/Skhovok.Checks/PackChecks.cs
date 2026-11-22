using Skhovok.Core.Backup;
using Skhovok.Core.Crypto;
using Skhovok.Core.Repo;
using Skhovok.Core.Settings;
using Skhovok.Core.Storage;

namespace Skhovok.Checks;

/// <summary>Паралельне вивантаження пакетів: справді одночасно, нічого не губиться, збій сховища зупиняє бекап.</summary>
public static class PackChecks
{
    static readonly Argon2Settings FastArgon = new(8 * 1024, 1, 1, Primitives.Random(32));
    const string Password = "дуже-довгий тестовий пароль";

    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Пакети вивантажуються паралельно (не більше N разом), усі блоки потім читаються", ParallelUploads);
        yield return ("Збій запису пакета — PackUploadException, залите не губиться", UploadFailureSurfaces);
        yield return ("Бекап при зламаному сховищі зупиняється, знімка немає, наступний доливає", BackupStopsOnBrokenStorage);
    }

    /// <summary>Обгортка над текою: повільний запис пакетів, лічильник одночасних записів, керований збій.</summary>
    sealed class SlowStorage(IStorage inner) : IStorage
    {
        int _now, _max, _packs;
        public int MaxConcurrent => Volatile.Read(ref _max);
        public int PacksWritten => Volatile.Read(ref _packs);
        public int DelayMs = 150;
        /// <summary>Пакет з цим порядковим номером (з 1) і всі наступні не записуються. 0 — без збою.</summary>
        public int FailFromPack;

        public string Description => inner.Description;
        public bool Exists(string path) => inner.Exists(path);
        public long Size(string path) => inner.Size(path);
        public DateTime ModifiedUtc(string path) => inner.ModifiedUtc(path);
        public byte[] ReadAll(string path) => inner.ReadAll(path);
        public byte[] ReadRange(string path, long offset, int length) => inner.ReadRange(path, offset, length);
        public void Delete(string path) => inner.Delete(path);
        public IReadOnlyList<string> List(string dir, bool recursive = false) => inner.List(dir, recursive);

        public void WriteAll(string path, ReadOnlySpan<byte> data, bool overwrite = false)
        {
            if (!path.StartsWith(RepoPaths.Packs + "/", StringComparison.Ordinal)) { inner.WriteAll(path, data, overwrite); return; }
            var n = Interlocked.Increment(ref _packs);
            if (FailFromPack > 0 && n >= FailFromPack) throw new IOException("Імітація: немає зв'язку зі сховищем.");
            var copy = data.ToArray();
            var cur = Interlocked.Increment(ref _now);
            int seen;
            while ((seen = Volatile.Read(ref _max)) < cur && Interlocked.CompareExchange(ref _max, cur, seen) != seen) { }
            try
            {
                Thread.Sleep(DelayMs);
                inner.WriteAll(path, copy, overwrite);
            }
            finally { Interlocked.Decrement(ref _now); }
        }
    }

    static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "skhovok-checks", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        return root;
    }

    static void Cleanup(string root) { try { Directory.Delete(root, true); } catch (IOException) { } }

    static List<(ChunkId Id, byte[] Data)> RandomChunks(Repository repo, int count, int size)
    {
        var list = new List<(ChunkId, byte[])>(count);
        for (int i = 0; i < count; i++)
        {
            var d = Primitives.Random(size); // випадкове не стискається — пакети справді ростуть
            list.Add((repo.ComputeChunkId(d), d));
        }
        return list;
    }

    static void ParallelUploads()
    {
        var root = NewRoot();
        try
        {
            var slow = new SlowStorage(new FolderStorage(Path.Combine(root, "сховище")));
            var (repo, _) = Repository.Create(slow, Password, FastArgon);
            using (repo)
            {
                var chunks = RandomChunks(repo, 240, 16 * 1024);
                var writer = new PackWriter(repo, parallelUploads: 3, targetSize: 256 * 1024);
                Parallel.ForEach(chunks, new ParallelOptions { MaxDegreeOfParallelism = 8 }, c => writer.Add(c.Id, c.Data));
                var written = writer.Finish();

                Assert.Equal(chunks.Count, written.Count, "кожен блок записано рівно раз");
                Assert.True(slow.PacksWritten >= 10, $"пакетів багато (≥10), є {slow.PacksWritten}");
                Assert.True(slow.MaxConcurrent >= 2, $"вивантаження перекриваються в часі (максимум разом — {slow.MaxConcurrent})");
                Assert.True(slow.MaxConcurrent <= 3, $"не більше 3 разом (було {slow.MaxConcurrent})");
                Assert.Equal((long)slow.PacksWritten, writer.PacksWritten, "лічильник пакетів збігається зі сховищем");

                var byId = written.ToDictionary(w => w.Id, w => w.Location);
                foreach (var (id, data) in chunks)
                    Assert.True(repo.ReadChunkFromPack(id, byId[id]).AsSpan().SequenceEqual(data), "блок читається з пакета байт у байт");
                foreach (var pack in written.Select(w => w.Location.PackId).Distinct())
                    Assert.Equal(written.Count(w => w.Location.PackId == pack), PackWriter.ReadHeader(repo, pack).Count, "заголовок пакета перелічує всі його блоки");
            }
        }
        finally { Cleanup(root); }
    }

    static void UploadFailureSurfaces()
    {
        var root = NewRoot();
        try
        {
            var slow = new SlowStorage(new FolderStorage(Path.Combine(root, "сховище"))) { DelayMs = 20, FailFromPack = 4 };
            var (repo, _) = Repository.Create(slow, Password, FastArgon);
            using (repo)
            {
                var chunks = RandomChunks(repo, 200, 16 * 1024);
                var writer = new PackWriter(repo, parallelUploads: 2, targetSize: 128 * 1024);
                var ae = Assert.Throws<AggregateException>(() =>
                    Parallel.ForEach(chunks, new ParallelOptions { MaxDegreeOfParallelism = 6 }, c => writer.Add(c.Id, c.Data)),
                    "збій вивантаження зупиняє цикл");
                Assert.True(ae.InnerExceptions.All(e => e is PackUploadException), "лише PackUploadException, не IOException окремого файлу");
                Assert.True(ae.InnerExceptions[0].InnerException is IOException, "причина збереглась усередині");
                Assert.Throws<PackUploadException>(() => writer.Finish(), "Finish після збою теж кидає");
                var written = writer.Drain();
                Assert.True(written.Count > 0, "те, що встигло залитись, повертається для індексу");
                var byId = written.ToDictionary(w => w.Id, w => w.Location);
                foreach (var (id, data) in chunks.Where(c => byId.ContainsKey(c.Id)))
                    Assert.True(repo.ReadChunkFromPack(id, byId[id]).AsSpan().SequenceEqual(data), "залите до збою читається");
            }
        }
        finally { Cleanup(root); }
    }

    static void BackupStopsOnBrokenStorage()
    {
        var root = NewRoot();
        try
        {
            var data = Path.Combine(root, "дані");
            Directory.CreateDirectory(data);
            for (int i = 0; i < 5; i++) File.WriteAllBytes(Path.Combine(data, $"файл-{i}.bin"), Primitives.Random(300 * 1024));
            var src = new SourceSetting { Name = "Тест джерело", Path = data };
            var store = Path.Combine(root, "сховище");

            var slow = new SlowStorage(new FolderStorage(store)) { DelayMs = 0, FailFromPack = 1 };
            var (repo, _) = Repository.Create(slow, Password, FastArgon);
            using (repo)
            {
                var p = new BackupProgress();
                var ex = Assert.Throws<PackUploadException>(() => new BackupEngine(repo, FileCache.InMemory(), p).Run([src]), "бекап кидає, а не мовчить");
                Assert.True(ex.Message.Contains("немає зв'язку"), "у повідомленні — справжня причина");
                Assert.Equal(0, Snapshot.List(repo).Count, "знімка без даних немає");
                Assert.Equal(0L, Interlocked.Read(ref p.Errors), "файли не позначено «зіпсованими» — винне сховище");

                slow.FailFromPack = 0; // зв'язок повернувся
                var snap = new BackupEngine(repo, FileCache.InMemory(), new BackupProgress()).Run([src]);
                Assert.True(snap.IsComplete, "наступний бекап проходить");
                Assert.Equal(5, snap.FileCount, "усі файли в знімку");
            }
        }
        finally { Cleanup(root); }
    }
}
