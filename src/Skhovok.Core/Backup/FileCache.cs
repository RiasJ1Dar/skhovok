using System.Collections.Concurrent;
using System.Text;
using Skhovok.Core.Repo;

namespace Skhovok.Core.Backup;

/// <summary>
/// Локальний кеш «повний шлях + розмір + час зміни → блоки і хеш».
/// Завдяки йому повторний бекап не перечитує незмінені файли: 10 ГБ незмінених даних — секунди, а не хвилини.
/// Кеш лише прискорює: якщо його втрачено, все перераховується, і результат той самий.
/// </summary>
public sealed class FileCache
{
    public sealed record Entry(long Size, long ModifiedTicks, byte[] Kupyna512, ChunkId[] Chunks);

    private readonly ConcurrentDictionary<string, Entry> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _path;

    private FileCache(string? path) => _path = path;

    public static FileCache InMemory() => new(null);

    public static FileCache Load(string path)
    {
        var c = new FileCache(path);
        if (!File.Exists(path)) return c;
        try
        {
            using var r = new BinaryReader(File.OpenRead(path), Encoding.UTF8);
            if (r.ReadInt32() != 0x31434B53) return c; // "SKC1"
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var key = r.ReadString();
                var size = r.ReadInt64();
                var mod = r.ReadInt64();
                var hash = r.ReadBytes(r.ReadByte());
                int nc = r.ReadInt32();
                var chunks = new ChunkId[nc];
                for (int j = 0; j < nc; j++) chunks[j] = ChunkId.Read(r);
                c._map[key] = new Entry(size, mod, hash, chunks);
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or InvalidDataException)
        {
            // Пошкоджений кеш — не катастрофа: почнемо з порожнього, файли буде перечитано.
            // Але мовчки не проковтуємо — запишемо, чому кеш скинуто.
            c._map.Clear();
            c.ResetReason = "Локальний кеш пошкоджено і скинуто: " + ex.Message;
        }
        return c;
    }

    /// <summary>Якщо кеш довелось скинути — чому (показується в журналі бекапу).</summary>
    public string? ResetReason { get; private set; }

    public bool TryGet(string fullPath, long size, long modifiedTicks, out Entry entry)
    {
        if (_map.TryGetValue(fullPath, out entry!) && entry.Size == size && entry.ModifiedTicks == modifiedTicks) return true;
        entry = null!;
        return false;
    }

    public void Set(string fullPath, Entry e) => _map[fullPath] = e;

    /// <summary>Лишити тільки файли останнього бекапу (видалені з диска забуваються).</summary>
    public void RetainOnly(IReadOnlySet<string> paths)
    {
        foreach (var k in _map.Keys) if (!paths.Contains(k)) _map.TryRemove(k, out _);
    }

    public void Save()
    {
        if (_path is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        using (var w = new BinaryWriter(File.Create(tmp), Encoding.UTF8))
        {
            w.Write(0x31434B53);
            var items = _map.ToArray();
            w.Write(items.Length);
            foreach (var (k, e) in items)
            {
                w.Write(k);
                w.Write(e.Size);
                w.Write(e.ModifiedTicks);
                w.Write((byte)e.Kupyna512.Length);
                w.Write(e.Kupyna512);
                w.Write(e.Chunks.Length);
                foreach (var c in e.Chunks) c.Write(w);
            }
        }
        File.Move(tmp, _path, overwrite: true);
    }
}
