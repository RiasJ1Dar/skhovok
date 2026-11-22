namespace Skhovok.Core.Chunking;

/// <summary>
/// Розбиття потоку на блоки змінної довжини за вмістом (gear-хеш, як у FastCDC).
/// Вставка байта на початку файлу зсуває лише один-два блоки, решта лишаються тими самими —
/// тому в наступний бекап іде тільки змінена частина великого файлу.
/// Таблиця gear виводиться з ключа сховища: межі блоків не можна передбачити ззовні,
/// і за розмірами блоків не вгадати, які відомі файли лежать у сховищі.
/// </summary>
public sealed class Chunker
{
    public const int MinSize = 512 * 1024;
    public const int AvgBits = 21;              // середній блок ≈ 2 МіБ
    public const int MaxSize = 8 * 1024 * 1024;
    private const ulong Mask = (1UL << AvgBits) - 1;

    private readonly ulong[] _gear = new ulong[256];

    public Chunker(byte[] chunkerKey)
    {
        // 256 × 8 байтів = 2048 байтів: 32 виклики MAC-512 з різними лічильниками.
        for (int block = 0; block < 32; block++)
        {
            var bytes = System.Security.Cryptography.HMACSHA512.HashData(chunkerKey, BitConverter.GetBytes(block));
            for (int j = 0; j < 8; j++) _gear[block * 8 + j] = BitConverter.ToUInt64(bytes, j * 8);
        }
    }

    /// <summary>
    /// Читає потік і віддає блоки. Буфер блоку перевикористовується — споживач має
    /// обробити (або скопіювати) його до наступної ітерації.
    /// </summary>
    public IEnumerable<ReadOnlyMemory<byte>> Split(Stream stream, Action<ReadOnlySpan<byte>>? onRead = null)
    {
        var buf = new byte[MaxSize + 1024 * 1024];
        int filled = 0;
        bool eof = false;
        while (true)
        {
            while (!eof && filled < MaxSize)
            {
                int n = stream.Read(buf, filled, buf.Length - filled);
                if (n == 0) { eof = true; break; }
                onRead?.Invoke(buf.AsSpan(filled, n));
                filled += n;
            }
            if (filled == 0) yield break;
            int cut = FindBoundary(buf.AsSpan(0, filled), eof);
            yield return new ReadOnlyMemory<byte>(buf, 0, cut);
            Buffer.BlockCopy(buf, cut, buf, 0, filled - cut);
            filled -= cut;
        }
    }

    internal int FindBoundary(ReadOnlySpan<byte> data, bool eof)
    {
        if (data.Length <= MinSize) return data.Length; // хвіст або маленький файл — один блок
        int limit = Math.Min(data.Length, MaxSize);
        ulong fp = 0;
        // Хеш «пам'ятає» лише останні 64 байти, тож рахувати від MinSize-64 достатньо.
        for (int i = MinSize - 64; i < limit; i++)
        {
            fp = (fp << 1) + _gear[data[i]];
            if (i >= MinSize && (fp & Mask) == 0) return i + 1;
        }
        return limit; // межі не знайшлось — ріжемо на MaxSize (або це кінець файлу)
    }
}
