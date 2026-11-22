using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Skhovok.Core.Hashing;

// Перенесено без змін логіки з HASH_Counter (HashCore: Exlibris.cs, Extended64.cs),
// щоб Сховок рахував EXLIBRIS сам. Збіг з HashCli.exe перевіряє тест CryptoChecks (якщо HashCli є на ПК).

public sealed record ExlibrisMetadata(uint DosTime, uint Attributes, string NameBytesHex, int CodePage);

/// <summary>
/// EXLIBRIS — контрольна сума програми «Екслібрис»: вміст файлу + метадані (ім'я в кодовій сторінці ANSI,
/// DOS-дата/час зміни, атрибути). Тому перейменування, зміна дати чи атрибута змінює КС, навіть коли вміст той самий.
/// Формат результату: «XXXX-XXXX». Файли понад 2 ГіБ оригінальний алгоритм не підтримує.
/// </summary>
public static class Exlibris
{
    public const string Id = "EXLIBRIS";
    private static readonly Extended64 Split = Extended64.Bits(0x9e353f7ced916873, -64);
    private static readonly Extended64 Weight = Extended64.Bits(0xf1a9fbe76c8b4396, -66);
    private static readonly Extended64 Angle = Extended64.Bits(0xc90fdaa22168c235, -69);
    private static readonly Extended64 Step = Extended64.Bits(0x8f08461f9f01b867, -69);
    private const string Alphabet = "0123456789ABCDEFGHKLMNPRSTUVWXYZ";
    private static readonly int[] ByteBuckets = Enumerable.Range(0, 256).Select(i => checked((int)((Extended64.From(i) * Angle) / Step).RoundInteger())).ToArray();

    [DllImport("kernel32.dll")] private static extern uint GetACP();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool FileTimeToLocalFileTime(ref long utc, out long local);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool FileTimeToDosDateTime(ref long local, out ushort date, out ushort time);

    public static ExlibrisMetadata Capture(string path)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        int codePage = OperatingSystem.IsWindows() ? (int)GetACP() : 1251;
        var encoding = Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        uint packed;
        if (OperatingSystem.IsWindows())
        {
            long utc = File.GetLastWriteTimeUtc(path).ToFileTimeUtc();
            if (!FileTimeToLocalFileTime(ref utc, out long local) || !FileTimeToDosDateTime(ref local, out ushort date, out ushort time))
                throw new IOException("Екслібрис: неможливо отримати DOS дату/час.");
            packed = ((uint)date << 16) | time;
        }
        else
        {
            // FileTimeToDosDateTime округлює вгору до наступного двосекундного кроку.
            var t = File.GetLastWriteTime(path); long tick = TimeSpan.FromSeconds(2).Ticks;
            t = new DateTime(checked((t.Ticks + tick - 1) / tick * tick));
            if (t.Year < 1980 || t.Year > 2107) throw new IOException("Екслібрис: дата поза діапазоном DOS 1980–2107.");
            packed = (uint)(((t.Year - 1980) << 25) | (t.Month << 21) | (t.Day << 16) | (t.Hour << 11) | (t.Minute << 5) | (t.Second / 2));
        }
        byte[] name;
        try { name = encoding.GetBytes(Path.GetFileName(path)); }
        catch (EncoderFallbackException) { throw new IOException($"Екслібрис: ім'я файлу не записується в кодовій сторінці {codePage}."); }
        return new(packed, (uint)File.GetAttributes(path), Convert.ToHexString(name), codePage);
    }

    /// <summary>КС файлу; файл, змінений під час читання, — помилка.</summary>
    public static string ComputeFile(string path, CancellationToken ct = default)
    {
        var meta = Capture(path);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Compute(fs, meta, ct);
    }

    public static string Compute(Stream stream, ExlibrisMetadata metadata, CancellationToken cancellationToken = default)
    {
        if (!stream.CanSeek || stream.Position != 0) throw new ArgumentException("Екслібрис потребує seekable stream з позицією 0.");
        if (stream.Length > int.MaxValue) throw new NotSupportedException("Екслібрис: розмір понад 2 ГіБ не підтримується оригінальним алгоритмом.");
        int n = (int)stream.Length, cut = checked((int)(Extended64.From(n) * Split).RoundInteger());
        int meta = unchecked((int)(metadata.DosTime + metadata.Attributes + (uint)n));
        foreach (byte b in Convert.FromHexString(metadata.NameBytesHex)) meta = unchecked(meta + b);
        var buckets = Enumerable.Repeat(Extended64.From(0), 360).ToArray();
        // Ваги позицій повторюються для однакових байтів; порядок підсумовування — як в оригіналі.
        byte[] buffer = new byte[65535]; int count, pos = 0;
        while ((count = stream.Read(buffer)) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int j = 0; j < count; j++)
            {
                int i = ++pos;
                var w = (Extended64.From(i <= cut ? i : n - i + 1) * Weight) / Extended64.From(i <= cut ? cut : n - cut + 1);
                buckets[ByteBuckets[buffer[j]]] += w;
            }
        }
        if (pos != n) throw new IOException("Розмір файла змінився під час читання.");
        var sum = Extended64.From(0);
        for (int j = 0; j < 360; j++) sum += Extended64.From(2 * j + 1) * buckets[j];
        var value = Extended64.From(meta) + sum;
        string digits = value.Scientific15().Substring(7, 10);
        ulong packed = Convert.ToUInt64(digits, 16);
        var output = new StringBuilder(9);
        for (int shift = 35; shift >= 0; shift -= 5) output.Append(Alphabet[(int)(packed >> shift) & 31]);
        return output.ToString().Insert(4, "-");
    }
}

/// <summary>Скінченне x87 Extended: 64 значущі біти, округлення до найближчого парного. double ламає сумісність.</summary>
internal readonly record struct Extended64(BigInteger M, int E)
{
    public static Extended64 From(long n) => Normalize(n, 0);
    public static Extended64 Bits(ulong m, int e) => new(new BigInteger(m), e);

    private static BigInteger Rounded(BigInteger n, BigInteger d)
    {
        var q = BigInteger.DivRem(n, d, out var r);
        int c = (r * 2).CompareTo(d);
        return q + (c > 0 || c == 0 && !q.IsEven ? 1 : 0);
    }

    private static Extended64 Normalize(BigInteger n, int e)
    {
        if (n.IsZero) return new(0, 0);
        int sign = n.Sign; n = BigInteger.Abs(n);
        int shift = (int)n.GetBitLength() - 64;
        if (shift > 0) { n = Rounded(n, BigInteger.One << shift); e += shift; }
        if (n.GetBitLength() > 64) { n >>= 1; e++; }
        return new(n * sign, e);
    }

    public static Extended64 operator +(Extended64 a, Extended64 b)
    { int e = Math.Min(a.E, b.E); return Normalize((a.M << (a.E - e)) + (b.M << (b.E - e)), e); }

    public static Extended64 operator *(Extended64 a, Extended64 b) => Normalize(a.M * b.M, a.E + b.E);

    public static Extended64 operator /(Extended64 a, Extended64 b)
    {
        if (b.M.IsZero) throw new DivideByZeroException();
        if (a.M.IsZero) return From(0);
        var n = BigInteger.Abs(a.M); var d = BigInteger.Abs(b.M);
        int k = (int)n.GetBitLength() - (int)d.GetBitLength();
        if (k >= 0 ? n < (d << k) : (n << -k) < d) k--;
        int shift = 63 - k;
        if (shift >= 0) n <<= shift; else d <<= -shift;
        return Normalize(Rounded(n, d) * a.M.Sign * b.M.Sign, a.E - b.E - shift);
    }

    public long RoundInteger()
    {
        var n = BigInteger.Abs(M);
        return checked((long)(E >= 0 ? n << E : Rounded(n, BigInteger.One << -E)) * M.Sign);
    }

    /// <summary>Формат Delphi RTL «%.14E» з його правилом перенесення в упакованому BCD.</summary>
    public string Scientific15()
    {
        if (M.IsZero) return " 0.00000000000000E+0000";
        var scaled = new Extended64(BigInteger.Abs(M), E); int power = 0;
        while (true)
        {
            int binaryExponent = scaled.E + (int)scaled.M.GetBitLength() - 1;
            int p = (binaryExponent * 0x4d10) >> 16;
            if (p == 0) break;
            var ten = Normalize(BigInteger.Pow(10, Math.Abs(p)), 0);
            scaled = p > 0 ? scaled / ten : scaled * ten; power += p;
        }
        long bcd = (scaled * From(100000000000000000)).RoundInteger();
        bool carry = bcd >= 1000000000000000000;
        if (carry) bcd -= 1000000000000000000;
        char[] digits = ((carry ? "1" : "0") + bcd.ToString("D18", CultureInfo.InvariantCulture)).ToCharArray();
        if (digits[16] >= '5')
            for (int i = 15; i >= 0; i--) { if (++digits[i] <= '9') break; digits[i] = '0'; }
        bool leading = digits[0] != '0';
        if (leading) power++;
        string s = new string(digits, leading ? 0 : 1, 15);
        return (M.Sign < 0 ? "-" : " ") + s[0] + "." + s[1..] + "E" + (power < 0 ? "-" : "+") + Math.Abs(power).ToString("D4", CultureInfo.InvariantCulture);
    }
}
