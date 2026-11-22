using System.IO.Compression;

namespace Skhovok.Core.Repo;

/// <summary>
/// Стиснення перед шифруванням (після шифрування дані не стискаються).
/// Перший байт — прапорець: 0 = як є, 1 = Brotli. Вже стиснуті файли (zip, jpg, mp4)
/// Brotli не зменшує — тоді зберігаємо як є, щоб не витрачати час на розпакування.
/// </summary>
public static class Compression
{
    public static byte[] Pack(ReadOnlySpan<byte> raw, CompressionLevel level = CompressionLevel.Fastest)
    {
        if (raw.Length >= 64)
        {
            using var ms = new MemoryStream(raw.Length / 2 + 64);
            ms.WriteByte(1);
            using (var br = new BrotliStream(ms, level, leaveOpen: true)) br.Write(raw);
            // Вигода менше 3 % не варта розпакування.
            if (ms.Length < raw.Length * 0.97) return ms.ToArray();
        }
        var plain = new byte[raw.Length + 1];
        raw.CopyTo(plain.AsSpan(1));
        return plain;
    }

    public static byte[] Unpack(byte[] data, int expectedRawLength = -1)
    {
        if (data.Length == 0) throw new InvalidDataException("Порожній блок — немає прапорця стиснення.");
        byte[] result;
        switch (data[0])
        {
            case 0:
                result = data.AsSpan(1).ToArray();
                break;
            case 1:
                using (var input = new MemoryStream(data, 1, data.Length - 1))
                using (var br = new BrotliStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream(expectedRawLength > 0 ? expectedRawLength : data.Length * 3))
                {
                    br.CopyTo(output);
                    result = output.ToArray();
                }
                break;
            default:
                throw new InvalidDataException($"Невідомий спосіб стиснення: {data[0]}.");
        }
        if (expectedRawLength >= 0 && result.Length != expectedRawLength)
            throw new InvalidDataException($"Після розпакування {result.Length} байтів, очікувалось {expectedRawLength}.");
        return result;
    }
}
