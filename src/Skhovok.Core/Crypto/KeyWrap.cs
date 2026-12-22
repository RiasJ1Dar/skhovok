using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace Skhovok.Core.Crypto;

/// <summary>Параметри Argon2id. Зберігаються у відкритому вигляді в конфігурації сховища.</summary>
public sealed record Argon2Settings(int MemoryKiB, int Iterations, int Parallelism, byte[] Salt)
{
    public static Argon2Settings CreateDefault() => new(256 * 1024, 4, 4, Primitives.Random(32));

    public byte[] DeriveKey(string password)
    {
        var p = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
            .WithVersion(Argon2Parameters.Version13)
            .WithSalt(Salt)
            .WithMemoryAsKB(MemoryKiB)
            .WithIterations(Iterations)
            .WithParallelism(Parallelism)
            .Build();
        var g = new Argon2BytesGenerator();
        g.Init(p);
        var key = new byte[Primitives.KeySize];
        // Нормалізація: однаковий пароль, набраний на різних клавіатурах, дає однакові байти.
        g.GenerateBytes(Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC)), key);
        return key;
    }
}

/// <summary>
/// Майстер-ключ сховища (512 біт, випадковий) ніколи не виводиться з пароля напряму.
/// Він зберігається двічі «загорнутим»: під ключем із пароля (Argon2id) і під ключем відновлення.
/// Зміна пароля перегортає лише цю обгортку — дані не перешифровуються.
/// </summary>
public static class KeyWrap
{
    private static readonly byte[] PasswordAad = "wrap/password"u8.ToArray();
    private static readonly byte[] RecoveryAad = "wrap/recovery"u8.ToArray();

    public static byte[] WrapWithPassword(byte[] master, byte[] kek) => new Sealer(kek).Seal(BlobKind.MasterKey, PasswordAad, master);
    public static byte[] UnwrapWithPassword(byte[] wrapped, byte[] kek) => new Sealer(kek).Open(BlobKind.MasterKey, PasswordAad, wrapped);

    public static byte[] WrapWithRecovery(byte[] master, byte[] recoveryKey) => new Sealer(recoveryKey).Seal(BlobKind.MasterKey, RecoveryAad, master);
    public static byte[] UnwrapWithRecovery(byte[] wrapped, byte[] recoveryKey) => new Sealer(recoveryKey).Open(BlobKind.MasterKey, RecoveryAad, wrapped);
}

/// <summary>
/// Ключ відновлення для друку: 40 випадкових байтів (320 біт) у Crockford Base32,
/// групи по 4 символи. Без 0/O, 1/I/L, U — менше помилок при переписуванні.
/// </summary>
public static class RecoveryCode
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const int Bytes = 40;

    // Ключ переписують з паперу, часто з українською розкладкою: кирилична «А» на вигляд та сама, а символ інший.
    private const string LookAlike = "АВСЕНКМРТХУЗОІ";
    private const string LookAlikeAs = "ABCEHKMPTXY301";

    public static (string Code, byte[] Key) Create()
    {
        var raw = Primitives.Random(Bytes);
        return (Format(raw), ToKey(raw));
    }

    public static byte[] Parse(string code)
    {
        var clean = new StringBuilder();
        foreach (var ch in code.ToUpperInvariant())
        {
            if (char.IsWhiteSpace(ch) || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.DashPunctuation) continue;
            var twin = LookAlike.IndexOf(ch);
            var c = twin >= 0 ? LookAlikeAs[twin] : ch switch { 'O' => '0', 'I' or 'L' => '1', _ => ch };
            if (Alphabet.IndexOf(c) < 0) throw new FormatException($"Недопустимий символ у ключі відновлення: «{ch}».");
            clean.Append(c);
        }
        if (clean.Length != Bytes * 8 / 5) throw new FormatException($"Ключ відновлення має містити {Bytes * 8 / 5} символів, а введено {clean.Length}.");
        var raw = new byte[Bytes];
        int buffer = 0, bits = 0, o = 0;
        foreach (var c in clean.ToString())
        {
            buffer = (buffer << 5) | Alphabet.IndexOf(c);
            bits += 5;
            if (bits >= 8) { raw[o++] = (byte)(buffer >> (bits - 8)); bits -= 8; }
        }
        return ToKey(raw);
    }

    private static string Format(byte[] raw)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0, n = 0;
        foreach (var b in raw)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                if (n > 0 && n % 4 == 0) sb.Append('-');
                sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
                n++;
            }
        }
        return sb.ToString();
    }

    // Код уже високоентропійний (320 біт) — повільний Argon2 не потрібен, досить розширити до 512 біт.
    private static byte[] ToKey(byte[] raw) =>
        Primitives.Derive(System.Security.Cryptography.HMACSHA512.HashData(raw, "skhovok/recovery"u8), "recovery-key", 64);
}
