using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Digests;
using Skhovok.Core.Repo;

namespace Skhovok.Core.Hashing;

/// <summary>Алгоритм хешування, доступний для перевірки файлів.</summary>
/// <param name="Create">null — не звичайний дайджест (EXLIBRIS: рахується окремим проходом разом із метаданими).</param>
public sealed record HashAlgorithmInfo(string Id, string Title, Func<IDigest>? Create);

public sealed record HashResult(string AlgorithmId, string Hex);

/// <summary>Результат порівняння очікуваного хешу з обчисленим.</summary>
public enum HashMatch { Match, MatchReversed, Mismatch }

/// <summary>
/// Самостійне обчислення хешів файлу — без зовнішніх програм. Набір і назви алгоритмів ті самі,
/// що в HASH_Counter (KUPINA-256/384/512, GOST-UA, GOST-TEST), плюс SHA-256/512 для звірки з
/// хешами з інтернету. Усі обрані алгоритми рахуються за ОДИН прохід по файлу.
/// </summary>
public static class FileHasher
{
    // S-блоки ДСТУ ГОСТ 34.311: український (ДКСЗІ) і тестовий з тексту стандарту.
    internal const string UaSbox ="A9D6EB45F13C708280C4967B231F5EADF658EBA4C037291D38D96BF025CA4E17F8E9720DC615B43A28975F0BC1DEA36438B564EA2C179FD0123E6DB8FAC57904";
    internal const string TestSbox ="4A92D80E6B1C7F53EB4C6DFA23810759581DA342EFC7609B7DA1089FE46CB2536C715FD84A9E03B24BA0721D36859CFEDB413F590AE7682C1FD057A4923E6B8C";

    static byte[] Sbox(string hex) => hex.Select(c => Convert.ToByte(c.ToString(), 16)).ToArray();

    /// <summary>Спершу звичайні хеш-суми (найчастіше їх і треба звіряти), далі українські стандарти.</summary>
    public static readonly IReadOnlyList<HashAlgorithmInfo> All =
    [
        new("MD5", "MD5 — лише для звірки цілості, не для захисту від підробки", () => new MD5Digest()),
        new("SHA-1", "SHA-1 — лише для звірки цілості, не для захисту від підробки", () => new Sha1Digest()),
        new("SHA-256", "SHA-256 (SHA-2)", () => new Sha256Digest()),
        new("SHA-384", "SHA-384 (SHA-2)", () => new Sha384Digest()),
        new("SHA-512", "SHA-512 (SHA-2)", () => new Sha512Digest()),
        new("SHA3-256", "SHA3-256 (FIPS 202)", () => new Sha3Digest(256)),
        new("SHA3-512", "SHA3-512 (FIPS 202)", () => new Sha3Digest(512)),
        new("KUPINA-256", "Купина-256 (ДСТУ 7564)", () => new Dstu7564Digest(256)),
        new("KUPINA-384", "Купина-384 (ДСТУ 7564)", () => new Dstu7564Digest(384)),
        new("KUPINA-512", "Купина-512 (ДСТУ 7564)", () => new Dstu7564Digest(512)),
        new("GOST-UA", "ДСТУ ГОСТ 34.311, S-блок ДКСЗІ", () => new Gost3411Digest(Sbox(UaSbox))),
        new("GOST-TEST", "ДСТУ ГОСТ 34.311, тестовий S-блок", () => new Gost3411Digest(Sbox(TestSbox))),
        new(Exlibris.Id, "Екслібрис: вміст + ім'я, дата, атрибути файлу (XXXX-XXXX), до 2 ГіБ", null),
    ];

    /// <summary>Що позначено за замовчуванням: найпоширеніші звичайні + Купина, якою Сховок підписує файли в бекапі.</summary>
    public static readonly string[] DefaultIds = ["MD5", "SHA-256", "KUPINA-512"];

    // Інші поширені написання: «sha256», «SHA256», «sha3_256», «KUPYNA-512».
    static string Canon(string id) => id.Trim().ToUpperInvariant().Replace('_', '-').Replace("KUPYNA", "KUPINA") switch
    {
        "SHA1" => "SHA-1", "SHA256" => "SHA-256", "SHA384" => "SHA-384", "SHA512" => "SHA-512",
        "SHA3256" or "SHA-3-256" => "SHA3-256", "SHA3512" or "SHA-3-512" => "SHA3-512",
        "KUPINA256" => "KUPINA-256", "KUPINA384" => "KUPINA-384", "KUPINA512" => "KUPINA-512",
        var s => s,
    };

    public static HashAlgorithmInfo Get(string id) =>
        All.FirstOrDefault(a => a.Id == Canon(id))
        ?? throw new ArgumentException($"Невідомий алгоритм «{id}». Є: {string.Join(", ", All.Select(a => a.Id))}");

    public static bool TryGet(string id, out HashAlgorithmInfo algo)
    {
        algo = All.FirstOrDefault(a => a.Id == Canon(id))!;
        return algo is not null;
    }

    /// <summary>Рахує обрані хеші файлу за один прохід. Файл, змінений під час читання, — помилка, а не тихий результат.</summary>
    public static List<HashResult> ComputeFile(string path, IReadOnlyList<string> algorithmIds,
        Action<long, long>? progress = null, CancellationToken ct = default)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Файл не знайдено: " + path, path);
        var (len, time) = (info.Length, info.LastWriteTimeUtc);
        var all = algorithmIds.Select(Get).Distinct().ToList();
        if (all.Count == 0) throw new ArgumentException("Не обрано жодного алгоритму.");
        var algos = all.Where(a => a.Create is not null).ToList();
        var digests = algos.Select(a => a.Create!()).ToArray();
        // EXLIBRIS залежить і від метаданих — їх знімаємо ДО читання вмісту, як оригінал.
        string? exlibris = all.Any(a => a.Create is null) ? Exlibris.ComputeFile(path, ct) : null;

        if (digests.Length > 0)
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20))
        {
            var buf = new byte[1 << 20];
            long done = 0;
            int n;
            while ((n = fs.Read(buf)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = buf.AsMemory(0, n);
                if (digests.Length == 1) digests[0].BlockUpdate(buf, 0, n);
                else Parallel.ForEach(digests, d => d.BlockUpdate(chunk.Span));
                done += n;
                progress?.Invoke(done, len);
            }
        }
        info.Refresh();
        if (info.Length != len || info.LastWriteTimeUtc != time)
            throw new IOException("Файл змінився під час обчислення хешу: " + path);

        var res = algos.Select((a, i) =>
        {
            var r = new byte[digests[i].GetDigestSize()];
            digests[i].DoFinal(r, 0);
            return new HashResult(a.Id, Convert.ToHexString(r));
        }).ToList();
        if (exlibris is not null) res.Add(new HashResult(Exlibris.Id, exlibris));
        // У порядку, в якому просили.
        return all.Select(a => res.First(r => r.AlgorithmId == a.Id)).ToList();
    }

    /// <summary>Очищає введений хеш від пробілів, двокрапок, дефісів і префікса 0x.</summary>
    public static string Normalize(string hex)
    {
        var s = new string(hex.Where(c => !char.IsWhiteSpace(c) && c is not ':' and not '-').ToArray());
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return s.ToUpperInvariant();
    }

    public static string ReverseBytes(string hex)
    {
        var b = Convert.FromHexString(hex);
        Array.Reverse(b);
        return Convert.ToHexString(b);
    }

    public static HashMatch Compare(string expected, HashResult actual)
    {
        var e = Normalize(expected);
        var a = Normalize(actual.Hex); // EXLIBRIS «ABCD-EFGH» = «ABCDEFGH»
        if (e == a) return HashMatch.Match;
        // Зворотний порядок байтів буває лише в ГОСТ (.hash-файли, частина програм).
        if (actual.AlgorithmId.StartsWith("GOST", StringComparison.Ordinal) && e.Length == a.Length && e == ReverseBytes(a)) return HashMatch.MatchReversed;
        return HashMatch.Mismatch;
    }

    /// <summary>Шукає серед усіх результатів той, з яким збігається введений хеш (алгоритм вгадується за значенням).</summary>
    public static (HashResult? Result, HashMatch Match) FindMatch(string expected, IEnumerable<HashResult> results)
    {
        foreach (var r in results)
        {
            var m = Compare(expected, r);
            if (m != HashMatch.Mismatch) return (r, m);
        }
        return (null, HashMatch.Mismatch);
    }

    /// <summary>
    /// Знаходить файл у знімку за його шляхом на диску: за коренем джерела, з якого його зберігали.
    /// Повертає null, якщо файл не належить жодному джерелу знімка або відсутній у ньому.
    /// </summary>
    public static SnapshotEntry? FindInSnapshot(Snapshot snap, string fullPath)
    {
        fullPath = Path.GetFullPath(fullPath);
        foreach (var src in snap.Sources)
        {
            var rootFull = Path.GetFullPath(src.RootPath).TrimEnd(Path.DirectorySeparatorChar);
            var root = rootFull + Path.DirectorySeparatorChar;
            string rel;
            if (fullPath.Equals(rootFull, StringComparison.OrdinalIgnoreCase)) rel = src.Name + "/" + Path.GetFileName(fullPath); // джерело — сам цей файл
            else if (fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)) rel = src.Name + "/" + fullPath[root.Length..].Replace(Path.DirectorySeparatorChar, '/');
            else continue;
            var e = snap.Entries.FirstOrDefault(x => x.Type == EntryType.File && x.Path.Equals(rel, StringComparison.OrdinalIgnoreCase));
            if (e is not null) return e;
        }
        return null;
    }
}
