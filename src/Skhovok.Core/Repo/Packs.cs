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
    private static readonly byte[] EndMagic = "SKPE"u8.ToArray();

    private readonly Repository _repo;
    private readonly object _lock = new();
    private MemoryStream _buf = new();
    private List<(ChunkId Id, long Offset, int Length, int Raw)> _entries = [];
    /// <summary>Усі блоки, додані цим запуском (і ще в буфері, і вже записані).</summary>
    private readonly HashSet<ChunkId> _pending = [];
    private readonly List<(ChunkId, BlobLocation)> _written = [];

    public long PacksWritten { get; private set; }
    public long BytesWritten { get; private set; }
    public event Action<long>? PackUploaded;

    public PackWriter(Repository repo) => _repo = repo;

    /// <summary>Чи блок уже є в сховищі або в пакетах цього запуску (тоді шифрувати його вдруге не треба).</summary>
    public bool Contains(ChunkId id)
    {
        if (_repo.Index.ContainsKey(id)) return true;
        lock (_lock) return _pending.Contains(id);
    }

    /// <summary>Додати блок. Стиснення і шифрування — поза замком (паралельно), запис у пакет — під замком.</summary>
    public bool Add(ChunkId id, ReadOnlySpan<byte> raw)
    {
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
        lock (_lock)
        {
            _entries.Add((id, _buf.Position, sealedData.Length, raw.Length));
            _buf.Write(sealedData);
            if (_buf.Length >= TargetSize) FlushLocked();
        }
        return true;
    }

    /// <summary>Записати незавершений пакет. Повертає всі блоки, записані цим екземпляром (для індексу).</summary>
    public IReadOnlyList<(ChunkId Id, BlobLocation Location)> Finish()
    {
        lock (_lock)
        {
            if (_entries.Count > 0) FlushLocked();
            return _written.ToList();
        }
    }

    private void FlushLocked()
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

        var bytes = _buf.GetBuffer().AsSpan(0, (int)_buf.Length);
        _repo.Storage.WriteAll(RepoPaths.Pack(packId), bytes);
        PacksWritten++;
        BytesWritten += bytes.Length;
        foreach (var e in _entries)
        {
            _written.Add((e.Id, new BlobLocation(packId, e.Offset, e.Length, e.Raw)));
        }
        PackUploaded?.Invoke(bytes.Length);
        _buf = new MemoryStream();
        _entries = [];
    }

    /// <summary>Прочитати заголовок пакета (для перевірки і відбудови індексу).</summary>
    public static List<(ChunkId Id, BlobLocation Location)> ReadHeader(Repository repo, string packId)
    {
        var path = RepoPaths.Pack(packId);
        var size = repo.Storage.Size(path);
        if (size < 8) throw new TamperedException($"Пакет {packId} закороткий ({size} байтів).");
        var tail = repo.Storage.ReadRange(path, size - 8, 8);
        if (!tail.AsSpan(4).SequenceEqual(EndMagic)) throw new TamperedException($"Пакет {packId} обрізаний: немає кінцевої мітки.");
        int headerLen = BinaryPrimitives.ReadInt32LittleEndian(tail);
        if (headerLen <= 0 || headerLen > size - 8) throw new TamperedException($"Пакет {packId}: неправильна довжина заголовка.");
        var sealedHeader = repo.Storage.ReadRange(path, size - 8 - headerLen, headerLen);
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
/// Під час відновлення блоки одного пакета читаються підряд. Google Drive для ПК однаково
/// завантажує файл цілком, тож тримаємо кілька останніх пакетів у пам'яті.
/// </summary>
public sealed class PackCache(Repository repo, int maxPacks = 4)
{
    private readonly LinkedList<(string Id, byte[] Data)> _lru = new();
    private readonly object _lock = new();

    public byte[] Read(BlobLocation loc)
    {
        byte[] pack;
        lock (_lock)
        {
            var node = _lru.First;
            while (node is not null && node.Value.Id != loc.PackId) node = node.Next;
            if (node is not null)
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                pack = node.Value.Data;
            }
            else
            {
                pack = repo.Storage.ReadAll(RepoPaths.Pack(loc.PackId));
                _lru.AddFirst((loc.PackId, pack));
                while (_lru.Count > maxPacks) _lru.RemoveLast();
            }
        }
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
