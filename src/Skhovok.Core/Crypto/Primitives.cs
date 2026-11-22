using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace Skhovok.Core.Crypto;

/// <summary>
/// Примітиви. Українські стандарти — з BouncyCastle 2.7.0 (звірено з тест-векторами), решта — вбудовані в .NET:
/// ДСТУ 7624:2014 «Калина» (блок 512, ключ 512, режим гамування KCTR),
/// ДСТУ 7564:2014 «Купина» (хеш 512 і MAC 512), AES-256-CBC, HMAC-SHA512, HMAC-SHA256.
/// </summary>
public static class Primitives
{
    public const int KeySize = 64;  // майстер-ключ і ключі обгортки — 512 біт

    public static byte[] Random(int n) => RandomNumberGenerator.GetBytes(n);

    /// <summary>Геш Купина-512 — той самий, що KUPINA-512 у HashCombine (Dstu7564Digest(512), сирі байти).</summary>
    public static byte[] Kupyna512(ReadOnlySpan<byte> data)
    {
        var d = new IncrementalKupyna(512);
        d.Update(data);
        return d.Final();
    }

    /// <summary>MAC за ДСТУ 7564 (режим MAC самого стандарту, не HMAC).</summary>
    public static byte[] KupynaMac512(byte[] key, ReadOnlySpan<byte> data)
    {
        if (key.Length != 64) throw new ArgumentException("Ключ MAC Купина-512 — рівно 64 байти.");
        var m = new Dstu7564Mac(512);
        m.Init(new KeyParameter(key));
        m.BlockUpdate(data);
        var r = new byte[64];
        m.DoFinal(r, 0);
        return r;
    }

    /// <summary>
    /// Похідний ключ = HMAC-SHA512(k, мітка) XOR Купина-512-MAC(k, мітка).
    /// Щоб передбачити такий ключ, треба зламати ОБИДВА алгоритми: слабкість одного не відкриває решту каскаду.
    /// </summary>
    public static byte[] Derive(byte[] key, string label, int bytes)
    {
        if (bytes is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(bytes));
        var info = Encoding.UTF8.GetBytes("skhovok/" + label);
        var a = HMACSHA512.HashData(key, info);
        var b = KupynaMac512(key, info);
        var r = new byte[bytes];
        for (int i = 0; i < bytes; i++) r[i] = (byte)(a[i] ^ b[i]);
        CryptographicOperations.ZeroMemory(a);
        CryptographicOperations.ZeroMemory(b);
        return r;
    }

    /// <summary>Калина-512/512 у режимі гамування ДСТУ 7624 (KCTR). Шифрування і розшифрування — одна операція.</summary>
    public static void KalynaCtr(byte[] key, byte[] iv, ReadOnlySpan<byte> input, Span<byte> output)
    {
        var c = new KCtrBlockCipher(new Dstu7624Engine(512));
        c.Init(true, new ParametersWithIV(new KeyParameter(key), iv));
        c.ProcessBytes(input, output);
    }
}

public sealed class IncrementalKupyna(int bits)
{
    private readonly Dstu7564Digest _d = new(bits);
    public void Update(ReadOnlySpan<byte> data) => _d.BlockUpdate(data);
    public byte[] Final()
    {
        var r = new byte[_d.GetDigestSize()];
        _d.DoFinal(r, 0);
        return r;
    }
}

/// <summary>Об'єкти різних типів не можна підмінити одне одним: тип входить у MAC.</summary>
public enum BlobKind : byte
{
    Chunk = 1,
    PackHeader = 2,
    Index = 3,
    Snapshot = 4,
    MasterKey = 5,
    Settings = 6,
}

/// <summary>
/// Каскадне шифрування з автентифікацією.
/// Відкриті дані → Калина-512/512 KCTR (ключ 512) → AES-256-CBC (ключ 256) → HMAC-SHA512 над усім (encrypt-then-MAC).
/// Формат: IV Калини (64) || IV AES (16) || шифротекст || MAC (64).
/// MAC = HMAC-SHA512(Kmac, "SKV1" || тип || довжина(aad) || aad || IV Калини || IV AES || шифротекст).
/// Три ключі незалежні, виведені з одного через <see cref="Primitives.Derive"/>.
/// </summary>
public sealed class Sealer
{
    private const int KalynaIv = 64, AesIv = 16, Tag = 64;
    private static readonly byte[] Magic = "SKV1"u8.ToArray();
    private readonly byte[] _kalyna;
    private readonly byte[] _aes;
    private readonly byte[] _mac;

    public Sealer(byte[] key)
    {
        if (key.Length != Primitives.KeySize) throw new ArgumentException("Ключ має бути 512 біт.");
        _kalyna = Primitives.Derive(key, "kalyna-512", 64);
        _aes = Primitives.Derive(key, "aes-256", 32);
        _mac = Primitives.Derive(key, "hmac-sha512", 64);
    }

    /// <summary>Накладні витрати на один об'єкт (без доповнення AES до 16 байтів).</summary>
    public const int Overhead = KalynaIv + AesIv + Tag;

    public byte[] Seal(BlobKind kind, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> plaintext)
    {
        var ivK = Primitives.Random(KalynaIv);
        var ivA = Primitives.Random(AesIv);
        var inner = new byte[plaintext.Length];
        Primitives.KalynaCtr(_kalyna, ivK, plaintext, inner);
        byte[] outer;
        using (var aes = Aes.Create())
        {
            aes.Key = _aes;
            outer = aes.EncryptCbc(inner, ivA, PaddingMode.PKCS7);
        }
        CryptographicOperations.ZeroMemory(inner);

        var result = new byte[KalynaIv + AesIv + outer.Length + Tag];
        ivK.CopyTo(result, 0);
        ivA.CopyTo(result, KalynaIv);
        outer.CopyTo(result, KalynaIv + AesIv);
        var body = result.AsSpan(0, KalynaIv + AesIv + outer.Length);
        ComputeTag(kind, aad, body).CopyTo(result.AsSpan(body.Length));
        return result;
    }

    public byte[] Open(BlobKind kind, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> sealedData)
    {
        if (sealedData.Length < Overhead + 16 || (sealedData.Length - Overhead) % 16 != 0)
            throw new TamperedException("Об'єкт пошкоджений або обрізаний (неправильна довжина).");
        var body = sealedData[..^Tag];
        // Спершу MAC, і лише потім розшифрування — змінені дані до шифрів не доходять.
        if (!CryptographicOperations.FixedTimeEquals(ComputeTag(kind, aad, body), sealedData[^Tag..]))
            throw new TamperedException("Перевірка автентичності не пройдена: неправильний ключ або дані змінено.");
        var ivK = body[..KalynaIv].ToArray();
        var ivA = body.Slice(KalynaIv, AesIv);
        byte[] inner;
        using (var aes = Aes.Create())
        {
            aes.Key = _aes;
            inner = aes.DecryptCbc(body[(KalynaIv + AesIv)..], ivA, PaddingMode.PKCS7);
        }
        var plain = new byte[inner.Length];
        Primitives.KalynaCtr(_kalyna, ivK, inner, plain);
        CryptographicOperations.ZeroMemory(inner);
        return plain;
    }

    private byte[] ComputeTag(BlobKind kind, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> body)
    {
        using var h = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA512, _mac);
        Span<byte> head = stackalloc byte[9];
        head[0] = (byte)kind;
        BitConverter.TryWriteBytes(head[1..], (long)aad.Length);
        h.AppendData(Magic);
        h.AppendData(head);
        h.AppendData(aad);
        h.AppendData(body);
        return h.GetHashAndReset();
    }
}

public sealed class TamperedException(string message) : Exception(message);
