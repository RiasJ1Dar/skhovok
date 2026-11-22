using System.Buffers.Binary;

namespace Skhovok.Core.Repo;

/// <summary>Ідентифікатор блоку: ключований MAC Купина-256 від його відкритого вмісту (32 байти).</summary>
public readonly struct ChunkId : IEquatable<ChunkId>, IComparable<ChunkId>
{
    private readonly ulong _a, _b, _c, _d;

    public ChunkId(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 32) throw new ArgumentException("ChunkId — 32 байти.");
        _a = BinaryPrimitives.ReadUInt64BigEndian(bytes);
        _b = BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]);
        _c = BinaryPrimitives.ReadUInt64BigEndian(bytes[16..]);
        _d = BinaryPrimitives.ReadUInt64BigEndian(bytes[24..]);
    }

    public void WriteTo(Span<byte> dst)
    {
        BinaryPrimitives.WriteUInt64BigEndian(dst, _a);
        BinaryPrimitives.WriteUInt64BigEndian(dst[8..], _b);
        BinaryPrimitives.WriteUInt64BigEndian(dst[16..], _c);
        BinaryPrimitives.WriteUInt64BigEndian(dst[24..], _d);
    }

    public byte[] ToBytes() { var b = new byte[32]; WriteTo(b); return b; }
    public override string ToString() => Convert.ToHexString(ToBytes());
    public bool Equals(ChunkId o) => _a == o._a && _b == o._b && _c == o._c && _d == o._d;
    public override bool Equals(object? obj) => obj is ChunkId o && Equals(o);
    public override int GetHashCode() => HashCode.Combine(_a, _b, _c, _d);
    public int CompareTo(ChunkId o) => (_a, _b, _c, _d).CompareTo((o._a, o._b, o._c, o._d));
    public static bool operator ==(ChunkId l, ChunkId r) => l.Equals(r);
    public static bool operator !=(ChunkId l, ChunkId r) => !l.Equals(r);

    public static ChunkId Read(BinaryReader r) => new(r.ReadBytes(32));
    public void Write(BinaryWriter w) { Span<byte> b = stackalloc byte[32]; WriteTo(b); w.Write(b); }
}

/// <summary>Де лежить зашифрований блок: пакет, зсув і довжина в пакеті, розмір відкритих даних.</summary>
public readonly record struct BlobLocation(string PackId, long Offset, int Length, int RawLength);

public static class RepoPaths
{
    public const string Config = "skhovok.config";
    public const string Packs = "packs";
    public const string Index = "index";
    public const string Snapshots = "snapshots";
    public const string Settings = "settings";
    public const string Locks = "locks";
    public const string Program = "program";

    public static string Pack(string packId) => $"{Packs}/{packId[..2]}/{packId}.pack";
    public static string IndexFile(string id) => $"{Index}/{id}.idx";
    public static string Snapshot(string name) => $"{Snapshots}/{name}.snap";
    public static string SettingsFile(string name) => $"{Settings}/{name}.set";

    public static string NewId() => Convert.ToHexString(Crypto.Primitives.Random(16)).ToLowerInvariant();

    /// <summary>Ім'я з часом спереду — сортується за датою.</summary>
    public static string NewTimedName(DateTime utc) => $"{utc:yyyyMMdd-HHmmss}-{NewId()[..8]}";
}

internal static class BinaryExt
{
    public static void WriteBytes32Prefixed(this BinaryWriter w, ReadOnlySpan<byte> data) { w.Write(data.Length); w.Write(data); }
    public static byte[] ReadBytes32Prefixed(this BinaryReader r)
    {
        int n = r.ReadInt32();
        if (n < 0 || n > 1 << 30) throw new InvalidDataException("Пошкоджена довжина поля.");
        var b = r.ReadBytes(n);
        if (b.Length != n) throw new EndOfStreamException();
        return b;
    }
}
