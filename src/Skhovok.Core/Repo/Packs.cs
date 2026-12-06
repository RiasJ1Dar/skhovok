using System.Buffers.Binary;
using System.Text;
using Skhovok.Core.Crypto;

namespace Skhovok.Core.Repo;

/// <summary>
/// Пакет = багато зашифрованих блоків підряд + зашифрований заголовок у кінці:
/// <c>блоб₁ … блобₙ | заголовок (зашифрований) | довжина заголовка (4) | "SKPE"</c>.
/// Заголовок перелічує блоки пакета, тож індекс можна відбудувати з самих пакетів,
/// навіть якщо всі індексні файли втрачено.
/// Дрібні файли не йдуть на Drive поштучно (десятки тисяч файлів заливались би годинами) —
/// вони збираються в пакети по ~64 МіБ.
/// </summary>
public sealed class PackWriter
{
    public const int TargetSize = 64 * 1024 * 1024;
    /// <summary>
    /// Скільки пакетів вивантажується одночасно. Поки пакет іде в хмару, решта потоків шифрує наступний;
    /// кілька з'єднань ховають затримку між частинами resumable upload. Пам'ять — до (N+1)×64 МіБ.
    /// </summary>
    public const int DefaultParallelUploads = 3;
    private static readonly byte[] EndMagic = "SKPE"u8.ToArray();

    private readonly Repository _repo;
    private readonly object _lock = new();
    private readonly int _parallel;
    private readonly SemaphoreSlim _slots;
    private MemoryStream _buf = new();
    private List<(ChunkId Id, long Offset, int Length, int Raw)> _entries = [];
    /// <summary>Усі блоки, додані цим запуском (і ще в буфері, і вже записані).</summary>
    private readonly HashSet<ChunkId> _pending = [];
    private readonly List<(ChunkId, BlobLocation)> _written = [];
    /// <summary>Буфер повний і чекає вільного місця на вивантаження — решта потоків не нарощує його далі.</summary>
    private bool _flushing;
    private Exception? _failure;

    public long PacksWritten { get; private set; }
    public long BytesWritten { get; private set; }
    public event Action<long>? PackUploaded;

    private readonly int _targetSize = TargetSize;

    public PackWriter(Repository repo, int parallelUploads = DefaultParallelUploads)
    {
        _repo = repo;
        _parallel = Math.Max(1, parallelUploads);
        _slots = new SemaphoreSlim(_parallel, _parallel);
    }

    /// <summary>Для перевірок: маленькі пакети, щоб паралельне вивантаження проявилось без сотень мегабайтів.</summary>
    internal PackWriter(Repository repo, int parallelUploads, int targetSize) : this(repo, parallelUploads) => _targetSize = targetSize;

    private sealed record SealedPack(string Id, byte[] Buffer, int Length, List<(ChunkId, BlobLocation)> Blobs);

    /// <summary>Чи блок уже є в сховищі або в пакетах цього запуску (тоді шифрувати його вдруге не треба).</summary>
    public bool Contains(ChunkId id)
    {
        if (_repo.Index.ContainsKey(id)) return true;
        lock (_lock) return _pending.Contains(id);
    }

    /// <summary>
    /// Додати блок. Стиснення і шифрування — поза замком (паралельно), дописування в буфер — під замком,
    /// вивантаження повного пакета — знову поза замком, тим потоком, що його заповнив.
    /// Збій вивантаження (після всіх повторів сховища) — <see cref="PackUploadException"/>: це не помилка
    /// окремого файлу, а неможливість писати в сховище взагалі.
    /// </summary>
    public bool Add(ChunkId id, ReadOnlySpan<byte> raw)
    {
        ThrowIfFailed();
        lock (_lock)
        {
            if (_repo.Index.ContainsKey(id) || !_pending.Add(id)) return false;
        }
        byte[] sealedData;
        try
        {
            sealedData = _repo.Sealer.Seal(BlobKind.Chunk, id.ToBytes(), Compression.Pack(raw));
        }
        catch
        {
            lock (_lock) _pending.Remove(id);
            throw;
        }
        bool flush;
        lock (_lock)
        {
            // Повний буфер уже чекає місця на вивантаження — чекаємо й ми, інакше пам'ять росте без меж.
            while (_flushing && _failure is null) Monitor.Wait(_lock);
            if (_failure is not null) throw new PackUploadException(_failure);
            _entries.Add((id, _buf.Position, sealedData.Length, raw.Length));
            _buf.Write(sealedData);
            flush = _buf.Length >= _targetSize;
            if (flush) _flushing = true;
        }
        if (flush)
        {
            _slots.Wait();
            SealedPack pack;
            lock (_lock)
            {
                pack = SealLocked();
                _flushing = false;
                Monitor.PulseAll(_lock);
            }
            Upload(pack);
            ThrowIfFailed();
        }
        return true;
    }

    /// <summary>Записати незавершений пакет і дочекатися всіх вивантажень. Повертає всі блоки, записані цим екземпляром (для індексу).</summary>
    public IReadOnlyList<(ChunkId Id, BlobLocation Location)> Finish()
    {
        _slots.Wait();
        SealedPack? last = null;
        lock (_lock)
        {
            if (_entries.Count > 0 && _failure is null) last = SealLocked();
        }
        if (last is not null) Upload(last);
        else _slots.Release();
        var written = Drain();
        ThrowIfFailed();
        return written;
    }

    /// <summary>
    /// Дочекатися вивантажень, що ще йдуть, і повернути все, що встигло записатись, — і після збою теж:
    /// залите треба проіндексувати, щоб наступний запуск не заливав його вдруге.
    /// </summary>
    public IReadOnlyList<(ChunkId Id, BlobLocation Location)> Drain()
    {
        for (int i = 0; i < _parallel; i++) _slots.Wait();
        _slots.Release(_parallel);
        lock (_lock) return _written.ToList();
    }

    private void ThrowIfFailed()
    {
        var f = Volatile.Read(ref _failure);
        if (f is not null) throw new PackUploadException(f);
    }

    /// <summary>Вивантажити запечатаний пакет. Викликається з зайнятим місцем у <see cref="_slots"/> і звільняє його.</summary>
    private void Upload(SealedPack pack)
    {
        try
        {
            if (Volatile.Read(ref _failure) is not null) return;
            _repo.Storage.WriteAll(RepoPaths.Pack(pack.Id), pack.Buffer.AsSpan(0, pack.Length));
            lock (_lock)
            {
                PacksWritten++;
                BytesWritten += pack.Length;
                _written.AddRange(pack.Blobs);
            }
            PackUploaded?.Invoke(pack.Length);
        }
        catch (Exception ex)
        {
            // Не ковтаємо: перший збій запам'ятовується, і далі кожен Add/Finish кидає PackUploadException.
            lock (_lock)
            {
                _failure ??= ex;
                Monitor.PulseAll(_lock);
            }
        }
        finally { _slots.Release(); }
    }

    private SealedPack SealLocked()
    {
        var packId = RepoPaths.NewId();
        var header = new MemoryStream();
        using (var w = new BinaryWriter(header, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("SKP1"u8);
            w.Write(_entries.Count);
            foreach (var e in _entries)
            {
                e.Id.Write(w);
                w.Write(e.Offset);
                w.Write(e.Length);
                w.Write(e.Raw);
            }
        }
        var sealedHeader = _repo.Sealer.Seal(BlobKind.PackHeader, Encoding.ASCII.GetBytes(packId), header.ToArray());
        _buf.Write(sealedHeader);
        Span<byte> tail = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(tail, sealedHeader.Length);
        EndMagic.CopyTo(tail[4..]);
        _buf.Write(tail);

        var blobs = _entries.Select(e => (e.Id, new BlobLocation(packId, e.Offset, e.Length, e.Raw))).ToList();
        var pack = new SealedPack(packId, _buf.GetBuffer(), (int)_buf.Length, blobs);
        _buf = new MemoryStream();
        _entries = [];
        return pack;
    }

    /// <summary>Прочитати заголовок пакета (для перевірки і відбудови індексу).</summary>
    public static List<(ChunkId Id, BlobLocation Location)> ReadHeader(Repository repo, string packId)
    {
        var path = RepoPaths.Pack(packId);
        return ParseHeader(repo, packId, repo.Storage.Size(path), (off, len) => repo.Storage.ReadRange(path, off, len));
    }

    /// <summary>Заголовок із пакета, який уже в пам'яті (повна перевірка — без повторного звернення до сховища).</summary>
    public static List<(ChunkId Id, BlobLocation Location)> ReadHeader(Repository repo, string packId, byte[] pack) =>
        ParseHeader(repo, packId, pack.Length, (off, len) => pack.AsSpan((int)off, len).ToArray());

    private static List<(ChunkId Id, BlobLocation Location)> ParseHeader(Repository repo, string packId, long size, Func<long, int, byte[]> readRange)
    {
        if (size < 8) throw new TamperedException($"Пакет {packId} закороткий ({size} байтів).");
        var tail = readRange(size - 8, 8);
        if (!tail.AsSpan(4).SequenceEqual(EndMagic)) throw new TamperedException($"Пакет {packId} обрізаний: немає кінцевої мітки.");
        int headerLen = BinaryPrimitives.ReadInt32LittleEndian(tail);
        if (headerLen <= 0 || headerLen > size - 8) throw new TamperedException($"Пакет {packId}: неправильна довжина заголовка.");
        var sealedHeader = readRange(size - 8 - headerLen, headerLen);
        var header = repo.Sealer.Open(BlobKind.PackHeader, Encoding.ASCII.GetBytes(packId), sealedHeader);
        using var r = new BinaryReader(new MemoryStream(header));
        if (!r.ReadBytes(4).AsSpan().SequenceEqual("SKP1"u8)) throw new InvalidDataException("Невідомий формат заголовка пакета.");
        int n = r.ReadInt32();
        var list = new List<(ChunkId, BlobLocation)>(n);
        for (int i = 0; i < n; i++)
        {
            var id = ChunkId.Read(r);
            list.Add((id, new BlobLocation(packId, r.ReadInt64(), r.ReadInt32(), r.ReadInt32())));
        }
        return list;
    }

    public static string PackIdFromPath(string relPath) => Path.GetFileNameWithoutExtension(relPath);
}

/// <summary>
/// Пакет не записався в сховище навіть після повторів. Навмисно НЕ <see cref="IOException"/>: бекап ловить
/// IOException як помилку окремого файлу, а тут зламане саме сховище — бекап має зупинитись.
/// </summary>
public sealed class PackUploadException(Exception inner)
    : Exception("Не вдалося записати пакет у сховище: " + inner.Message, inner);

/// <summary>
/// Під час відновлення блоки одного пакета читаються підряд. Google Drive для ПК однаково
/// завантажує файл цілком, тож тримаємо кілька останніх пакетів у пам'яті.
/// </summary>
public sealed class PackCache(Repository repo, int maxPacks = 4)
{
    private readonly LinkedList<(string Id, byte[] Data)> _lru = new();
    private readonly object _lock = new();

    /// <summary>Скільки разів пакет довелося завантажити зі сховища (повторно — якщо його вже витіснено з пам'яті).</summary>
    public int Downloads { get; private set; }
    public long BytesDownloaded { get; private set; }

    /// <summary>Викликається щоразу, коли пакет щойно завантажено, — з тими самими байтами (повна перевірка рахує з них SHA-256).</summary>
    public Action<string, byte[]>? Loaded { get; init; }

    /// <summary>Пакети, що зараз у пам'яті, від останнього використаного.</summary>
    public IReadOnlyList<string> Cached { get { lock (_lock) return _lru.Select(n => n.Id).ToList(); } }

    /// <summary>Увесь пакет (із пам'яті або завантажений).</summary>
    public byte[] Pack(string packId)
    {
        lock (_lock)
        {
            var node = _lru.First;
            while (node is not null && node.Value.Id != packId) node = node.Next;
            if (node is not null)
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Data;
            }
            var pack = repo.Storage.ReadAll(RepoPaths.Pack(packId));
            Downloads++;
            BytesDownloaded += pack.Length;
            _lru.AddFirst((packId, pack));
            while (_lru.Count > maxPacks) _lru.RemoveLast();
            Loaded?.Invoke(packId, pack);
            return pack;
        }
    }

    public byte[] Read(BlobLocation loc)
    {
        var pack = Pack(loc.PackId);
        if (loc.Offset + loc.Length > pack.Length) throw new TamperedException($"Пакет {loc.PackId} коротший, ніж записано в індексі.");
        return pack.AsSpan((int)loc.Offset, loc.Length).ToArray();
    }
}

/// <summary>Індексний файл: список «блок → пакет, зсув, довжина». Кожен бекап дописує свій файл.</summary>
public static class IndexFile
{
    public static string Write(Repository repo, IReadOnlyCollection<(ChunkId Id, BlobLocation Location)> entries)
    {
        var id = RepoPaths.NewId();
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("SKI1"u8);
            w.Write(entries.Count);
            foreach (var (cid, loc) in entries)
            {
                cid.Write(w);
                w.Write(Convert.FromHexString(loc.PackId));
                w.Write(loc.Offset);
                w.Write(loc.Length);
                w.Write(loc.RawLength);
            }
        }
        repo.Storage.WriteAll(RepoPaths.IndexFile(id), repo.SealObject(BlobKind.Index, id, ms.ToArray()));
        return id;
    }

    public static List<(ChunkId, BlobLocation)> Read(Repository repo, string id)
    {
        var plain = repo.OpenObject(BlobKind.Index, id, repo.Storage.ReadAll(RepoPaths.IndexFile(id)));
        using var r = new BinaryReader(new MemoryStream(plain));
        if (!r.ReadBytes(4).AsSpan().SequenceEqual("SKI1"u8)) throw new InvalidDataException("Невідомий формат індексу " + id);
        int n = r.ReadInt32();
        var list = new List<(ChunkId, BlobLocation)>(n);
        for (int i = 0; i < n; i++)
        {
            var cid = ChunkId.Read(r);
            var pack = Convert.ToHexString(r.ReadBytes(16)).ToLowerInvariant();
            list.Add((cid, new BlobLocation(pack, r.ReadInt64(), r.ReadInt32(), r.ReadInt32())));
        }
        return list;
    }
}
