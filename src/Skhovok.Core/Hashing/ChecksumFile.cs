using System.Text;
using System.Text.RegularExpressions;

namespace Skhovok.Core.Hashing;

public sealed record ChecksumEntry(string AlgorithmId, string Hex, string RelPath);

public enum ChecksumStatus { Ok, OkReversed, Mismatch, Missing, Error }

public sealed record ChecksumCheck(ChecksumEntry Entry, string FullPath, ChecksumStatus Status, string? Actual = null, string? Error = null)
{
    public bool IsOk => Status is ChecksumStatus.Ok or ChecksumStatus.OkReversed;
}

/// <summary>
/// Файли контрольних сум у загальноприйнятих форматах:
/// GNU (md5sum, sha256sum): <c>хеш *ім'я</c> або <c>хеш  ім'я</c>;
/// BSD (shasum --tag, certutil-подібні): <c>SHA256 (ім'я) = хеш</c>.
/// Алгоритм — за розширенням файлу (.md5, .sha256, .kupina512…), рядком BSD або, в крайньому разі, за довжиною хешу.
/// </summary>
public static class ChecksumFile
{
    /// <summary>Розширення файлу сум → алгоритм.</summary>
    public static readonly IReadOnlyDictionary<string, string> Extensions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".md5"] = "MD5", [".sha1"] = "SHA-1", [".sha256"] = "SHA-256", [".sha384"] = "SHA-384", [".sha512"] = "SHA-512",
        [".sha3-256"] = "SHA3-256", [".sha3-512"] = "SHA3-512",
        [".kupina256"] = "KUPINA-256", [".kupina384"] = "KUPINA-384", [".kupina512"] = "KUPINA-512",
        [".gost"] = "GOST-UA",
    };

    public static string ExtensionFor(string algorithmId) =>
        Extensions.FirstOrDefault(kv => kv.Value == FileHasher.Get(algorithmId).Id).Key
        ?? throw new ArgumentException("Для алгоритму " + algorithmId + " немає типового розширення файлу сум.");

    static readonly Regex Gnu = new(@"^(?<h>[0-9A-Fa-f]{32,256})\s[ *]?(?<p>.+)$", RegexOptions.CultureInvariant);
    static readonly Regex Bsd = new(@"^(?<a>[A-Za-z0-9_\-]+)\s*\((?<p>.+)\)\s*=\s*(?<h>[0-9A-Fa-f]{32,256})$", RegexOptions.CultureInvariant);

    /// <summary>Читає файл сум. Рядок, якого не вдалося розібрати, — помилка з номером рядка, а не тихий пропуск.</summary>
    public static List<ChecksumEntry> Read(string sumsFile)
    {
        if (Path.GetExtension(sumsFile).Equals(".hash", StringComparison.OrdinalIgnoreCase)) return ReadHashCounter(File.ReadAllBytes(sumsFile));
        var byExt = Extensions.TryGetValue(Path.GetExtension(sumsFile), out var a) ? a : null;
        var list = new List<ChecksumEntry>();
        var lines = File.ReadAllLines(sumsFile, Encoding.UTF8); // UTF-8 з BOM і без; ASCII теж
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (Bsd.Match(line) is { Success: true } b)
            {
                if (!FileHasher.TryGet(b.Groups["a"].Value, out var algo))
                    throw new FormatException($"Рядок {i + 1}: невідомий алгоритм «{b.Groups["a"].Value}».");
                list.Add(new(algo.Id, b.Groups["h"].Value.ToUpperInvariant(), b.Groups["p"].Value));
            }
            else if (Gnu.Match(line) is { Success: true } g)
            {
                var hex = g.Groups["h"].Value.ToUpperInvariant();
                var id = byExt ?? ByLength(hex.Length) ?? throw new FormatException($"Рядок {i + 1}: не зрозуміло, який алгоритм (довжина хешу {hex.Length}). Дайте файлу розширення .sha256, .md5 тощо.");
                list.Add(new(id, hex, g.Groups["p"].Value));
            }
            else throw new FormatException($"Рядок {i + 1} не схожий на рядок контрольної суми: «{line}»");
        }
        if (list.Count == 0) throw new FormatException("У файлі немає жодної контрольної суми.");
        return list;
    }

    /// <summary>
    /// Формат .hash програми HASH_Counter (і HC, з якою він сумісний): заголовок «*ALG=KUPINA-512» або
    /// «*ALG=GOST,DKE=&lt;S-блок&gt;», далі «шлях*хеш». Кодування — UTF-8 з BOM або Windows-1251.
    /// ГОСТ у цих файлах записано у зворотному порядку байтів — тут переводиться у стандартний.
    /// </summary>
    public static List<ChecksumEntry> ReadHashCounter(byte[] bytes)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var text = bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])
            ? Encoding.UTF8.GetString(bytes.AsSpan(3))
            : Encoding.GetEncoding(1251).GetString(bytes);
        var lines = text.Replace("\r\n", "\n").Split('\n');
        string header = lines[0], alg;
        if (header.StartsWith("*ALG=GOST,DKE=", StringComparison.Ordinal))
        {
            var m = Regex.Match(header, "^\\*ALG=GOST,DKE=([0-9A-Fa-f]{128})(?:,IV=([0-9A-Fa-f]{64}))?$");
            if (!m.Success) throw new FormatException("Невірний заголовок ГОСТ у .hash.");
            if (m.Groups[2].Success && m.Groups[2].Value.Any(c => c != '0')) throw new NotSupportedException("Файл .hash використовує нестандартний ненульовий IV ГОСТ.");
            var sbox = m.Groups[1].Value.ToUpperInvariant();
            alg = sbox == FileHasher.UaSbox ? "GOST-UA" : sbox == FileHasher.TestSbox ? "GOST-TEST" : throw new NotSupportedException("Файл .hash містить іншу таблицю ДКЕ ГОСТ.");
        }
        else if (header is "*ALG=KUPINA-256" or "*ALG=KUPINA-384" or "*ALG=KUPINA-512") alg = header[5..];
        else throw new FormatException("Невідомий заголовок .hash: «" + header + "»");
        var list = new List<ChecksumEntry>();
        for (int n = 1; n < lines.Length; n++)
        {
            var line = lines[n];
            if (line.Length == 0) continue;
            int i = line.LastIndexOf('*');
            if (i <= 0) throw new FormatException($"Рядок {n + 1}: очікується «ім'я*хеш».");
            var hex = line[(i + 1)..].Replace(" ", "").ToUpperInvariant();
            if (alg.StartsWith("GOST", StringComparison.Ordinal)) hex = FileHasher.ReverseBytes(hex);
            list.Add(new(alg, hex, line[..i]));
        }
        if (list.Count == 0) throw new FormatException("У файлі .hash немає жодної контрольної суми.");
        return list;
    }

    /// <summary>Лише однозначні випадки; 64 символи — найчастіше SHA-256.</summary>
    static string? ByLength(int hexLen) => hexLen switch { 32 => "MD5", 40 => "SHA-1", 64 => "SHA-256", 96 => "SHA-384", 128 => "SHA-512", _ => null };

    /// <summary>Перевіряє всі записи; шляхи — відносно теки файлу сум.</summary>
    public static List<ChecksumCheck> Verify(string sumsFile, Action<string>? onFile = null, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(sumsFile))!;
        var result = new List<ChecksumCheck>();
        foreach (var e in Read(sumsFile))
        {
            ct.ThrowIfCancellationRequested();
            var full = Path.GetFullPath(Path.Combine(dir, e.RelPath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar)));
            onFile?.Invoke(full);
            if (!File.Exists(full)) { result.Add(new(e, full, ChecksumStatus.Missing)); continue; }
            try
            {
                var r = FileHasher.ComputeFile(full, [e.AlgorithmId], ct: ct)[0];
                var m = FileHasher.Compare(e.Hex, r);
                result.Add(new(e, full, m switch { HashMatch.Match => ChecksumStatus.Ok, HashMatch.MatchReversed => ChecksumStatus.OkReversed, _ => ChecksumStatus.Mismatch }, r.Hex));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.Add(new(e, full, ChecksumStatus.Error, Error: ex.Message));
            }
        }
        return result;
    }

    /// <summary>
    /// Створює файл сум для всіх файлів теки (рекурсивно), у форматі GNU з «*» і шляхами через «/» —
    /// його читають і sha256sum, і Windows-програми. Сам файл сум у список не потрапляє.
    /// </summary>
    public static int Create(string folder, string algorithmId, string sumsFile, Action<string>? onFile = null,
        CancellationToken ct = default, IEnumerable<string>? alsoSkip = null)
    {
        folder = Path.GetFullPath(folder);
        var skip = new HashSet<string>((alsoSkip ?? []).Append(sumsFile).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        var target = Path.GetFullPath(sumsFile);
        var sb = new StringBuilder();
        int n = 0;
        var files = Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(f => !skip.Contains(f))
            .Order(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            onFile?.Invoke(f);
            var r = FileHasher.ComputeFile(f, [algorithmId], ct: ct)[0];
            sb.Append(r.Hex.ToLowerInvariant()).Append(" *").Append(Path.GetRelativePath(folder, f).Replace(Path.DirectorySeparatorChar, '/')).Append('\n');
            n++;
        }
        // Атомарно: спершу тимчасовий файл, потім заміна — попередній файл сум не псується при збої.
        var tmp = target + ".tmp";
        File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
        File.Move(tmp, target, overwrite: true);
        return n;
    }
}
