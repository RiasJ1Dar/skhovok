using System.Text;
using Skhovok.Core.Crypto;

namespace Skhovok.Core.Repo;

public enum EntryType : byte { File = 1, Directory = 2 }

/// <summary>Запис знімка. Шлях — від назви джерела: «Документи/Тека-1/акт.pdf».</summary>
public sealed class SnapshotEntry
{
    public EntryType Type { get; init; }
    public string Path { get; init; } = "";
    public long Size { get; init; }
    public DateTime ModifiedUtc { get; init; }
    public DateTime CreatedUtc { get; init; }
    public FileAttributes Attributes { get; init; }
    /// <summary>Купина-512 усього файлу (порожньо для тек).</summary>
    public byte[] Kupyna512 { get; init; } = [];
    public ChunkId[] Chunks { get; init; } = [];
}

public sealed record SnapshotSource(string Name, string RootPath);
public sealed record SnapshotError(string Path, string Message);

/// <summary>Знімок — стан усіх джерел на момент бекапу. Зберігається одним зашифрованим файлом.</summary>
public sealed class Snapshot
{
    public string Name { get; set; } = "";
    public DateTime TimeUtc { get; set; }
    public string Host { get; set; } = "";
    public string User { get; set; } = "";
    public string ProgramVersion { get; set; } = "";
    public Origin Origin => new(Host, User);
    public List<SnapshotSource> Sources { get; set; } = [];
    public List<SnapshotEntry> Entries { get; set; } = [];
    /// <summary>Файли, які НЕ вдалося зберегти. Знімок з помилками позначається неповним — помилки не ховаються.</summary>
    public List<SnapshotError> Errors { get; set; } = [];
    public long TotalBytes { get; set; }
    public long NewBytes { get; set; }
    public long UploadedBytes { get; set; }

    public bool IsComplete => Errors.Count == 0;
    public int FileCount => Entries.Count(e => e.Type == EntryType.File);

    private static ReadOnlySpan<byte> Magic => "SNP1"u8;

    public byte[] Serialize()
    {
        var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        w.Write(TimeUtc.Ticks);
        w.Write(Host); w.Write(User); w.Write(ProgramVersion);
        w.Write(TotalBytes); w.Write(NewBytes); w.Write(UploadedBytes);
        w.Write(Sources.Count);
        foreach (var s in Sources) { w.Write(s.Name); w.Write(s.RootPath); }
        w.Write(Entries.Count);
        foreach (var e in Entries)
        {
            w.Write((byte)e.Type);
            w.Write(e.Path);
            w.Write(e.Size);
            w.Write(e.ModifiedUtc.Ticks);
            w.Write(e.CreatedUtc.Ticks);
            w.Write((int)e.Attributes);
            w.Write((byte)e.Kupyna512.Length);
            w.Write(e.Kupyna512);
            w.Write(e.Chunks.Length);
            foreach (var c in e.Chunks) c.Write(w);
        }
        w.Write(Errors.Count);
        foreach (var er in Errors) { w.Write(er.Path); w.Write(er.Message); }
        w.Flush();
        return ms.ToArray();
    }

    public static Snapshot Deserialize(string name, byte[] data)
    {
        using var r = new BinaryReader(new MemoryStream(data), Encoding.UTF8);
        if (!r.ReadBytes(4).AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("Невідомий формат знімка " + name);
        var s = new Snapshot
        {
            Name = name,
            TimeUtc = new DateTime(r.ReadInt64(), DateTimeKind.Utc),
            Host = r.ReadString(), User = r.ReadString(), ProgramVersion = r.ReadString(),
            TotalBytes = r.ReadInt64(), NewBytes = r.ReadInt64(), UploadedBytes = r.ReadInt64(),
        };
        int ns = r.ReadInt32();
        for (int i = 0; i < ns; i++) s.Sources.Add(new SnapshotSource(r.ReadString(), r.ReadString()));
        int ne = r.ReadInt32();
        s.Entries.Capacity = ne;
        for (int i = 0; i < ne; i++)
        {
            var type = (EntryType)r.ReadByte();
            var path = r.ReadString();
            var size = r.ReadInt64();
            var mod = new DateTime(r.ReadInt64(), DateTimeKind.Utc);
            var cre = new DateTime(r.ReadInt64(), DateTimeKind.Utc);
            var attrs = (FileAttributes)r.ReadInt32();
            var hash = r.ReadBytes(r.ReadByte());
            int nc = r.ReadInt32();
            var chunks = new ChunkId[nc];
            for (int j = 0; j < nc; j++) chunks[j] = ChunkId.Read(r);
            s.Entries.Add(new SnapshotEntry { Type = type, Path = path, Size = size, ModifiedUtc = mod, CreatedUtc = cre, Attributes = attrs, Kupyna512 = hash, Chunks = chunks });
        }
        int nerr = r.ReadInt32();
        for (int i = 0; i < nerr; i++) s.Errors.Add(new SnapshotError(r.ReadString(), r.ReadString()));
        return s;
    }

    // ───────────── у сховищі ─────────────

    /// <summary>Знімок пишеться останнім у бекапі — одразу за ним зберігаються суми всіх нових файлів.</summary>
    public void Save(Repository repo)
    {
        repo.Storage.WriteAll(RepoPaths.Snapshot(Name), repo.SealObject(BlobKind.Snapshot, Name, Serialize()));
        repo.Checksums.Flush();
    }

    public static Snapshot Load(Repository repo, string name)
    {
        var s = Deserialize(name, repo.OpenObject(BlobKind.Snapshot, name, repo.Storage.ReadAll(RepoPaths.Snapshot(name))));
        repo.KnownOrigins[name] = s.Origin;
        return s;
    }

    /// <summary>Імена знімків, від найстарішого до найновішого (ім'я починається з дати).</summary>
    public static List<string> List(Repository repo) =>
        repo.Storage.List(RepoPaths.Snapshots).Where(f => f.EndsWith(".snap")).Select(f => f[..^5]).Order(StringComparer.Ordinal).ToList();

    public static DateTime TimeFromName(string name) =>
        DateTime.ParseExact(name[..15], "yyyyMMdd-HHmmss", null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
}
