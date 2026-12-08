using System.Security.Cryptography;
using System.Text;

namespace Skhovok.Core.Storage;

/// <summary>
/// Обгортка сховища, що запам'ятовує SHA-256 і MD5 кожного записаного файлу — порахованих з пам'яті
/// В МОМЕНТ ЗАПИСУ, ще до того, як файл торкнеться Google Drive. Суми лежать у корені сховища у
/// стандартних файлах <c>SHA256SUMS</c> і <c>MD5SUMS</c> (формат sha256sum/md5sum) — їх можна перевірити
/// будь-якою програмою, без Сховку і без пароля. Хешуються лише зашифровані байти, тож нічого не розкривають.
/// MD5 — для звірки з контрольною сумою, яку Google Drive сам рахує на сервері для кожного файлу.
/// </summary>
public sealed class ChecksummedStorage : IStorage
{
    public const string Sha256Sums = "SHA256SUMS";
    public const string Md5Sums = "MD5SUMS";

    private readonly IStorage _inner;
    private readonly Dictionary<string, (string Sha256, string Md5)> _sums = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private bool _dirty;

    private ChecksummedStorage(IStorage inner)
    {
        _inner = inner;
        if (!inner.Exists(Sha256Sums)) return;
        var md5 = inner.Exists(Md5Sums) ? Parse(inner.ReadAll(Md5Sums)) : [];
        foreach (var (path, sha) in Parse(inner.ReadAll(Sha256Sums)))
            _sums[path] = (sha, md5.GetValueOrDefault(path, ""));
    }

    public static ChecksummedStorage Wrap(IStorage s) => s as ChecksummedStorage ?? new ChecksummedStorage(s);

    public IStorage Inner => _inner;

    /// <summary>Чи веде цей файл облік сум (тимчасові блокування і самі файли сум — ні).</summary>
    public static bool IsTracked(string path) =>
        path is not (Sha256Sums or Md5Sums) && !path.StartsWith("locks/", StringComparison.Ordinal);

    /// <summary>Знімок записаних сум: шлях → (SHA-256, MD5), шістнадцяткові великими літерами.</summary>
    public IReadOnlyDictionary<string, (string Sha256, string Md5)> Sums
    {
        get { lock (_lock) return new Dictionary<string, (string, string)>(_sums, StringComparer.Ordinal); }
    }

    public string Description => _inner.Description;
    public bool Exists(string path) => _inner.Exists(path);
    public long Size(string path) => _inner.Size(path);
    public DateTime ModifiedUtc(string path) => _inner.ModifiedUtc(path);
    public byte[] ReadAll(string path) => _inner.ReadAll(path);
    public byte[] ReadRange(string path, long offset, int length) => _inner.ReadRange(path, offset, length);
    public IReadOnlyList<string> List(string dir, bool recursive = false) => _inner.List(dir, recursive);
    public void Refresh() => _inner.Refresh();

    public void WriteAll(string path, ReadOnlySpan<byte> data, bool overwrite = false)
    {
        var sha = Convert.ToHexString(SHA256.HashData(data));
        var md5 = Convert.ToHexString(MD5.HashData(data));
        _inner.WriteAll(path, data, overwrite);
        if (!IsTracked(path)) return;
        lock (_lock) { _sums[path] = (sha, md5); _dirty = true; }
    }

    public void Delete(string path)
    {
        _inner.Delete(path);
        lock (_lock) { if (_sums.Remove(path)) _dirty = true; }
    }

    /// <summary>
    /// Підтягнути суми, які дописав інший ПК, і прибрати записи файлів, яких уже немає.
    /// Свої незбережені записи мають перевагу. Викликається разом із перечитуванням індексу.
    /// </summary>
    public void Reload()
    {
        // Спершу свіжий перелік: інакше розмір SHA256SUMS береться з кешу, а вміст — уже дописаний
        // бекапом за розкладом (08.12.2026: «завантажено 15678 байтів, а Google Drive каже 15461»).
        _inner.Refresh();
        var present = new HashSet<string>(_inner.List("", recursive: true), StringComparer.Ordinal);
        var disk = _inner.Exists(Sha256Sums) ? Parse(_inner.ReadAll(Sha256Sums)) : [];
        var md5 = _inner.Exists(Md5Sums) ? Parse(_inner.ReadAll(Md5Sums)) : [];
        lock (_lock)
        {
            foreach (var (path, sha) in disk)
                if (!_sums.ContainsKey(path)) { _sums[path] = (sha, md5.GetValueOrDefault(path, "")); _dirty = true; }
            foreach (var gone in _sums.Keys.Where(k => !present.Contains(k)).ToList()) { _sums.Remove(gone); _dirty = true; }
            if (_sums.Count == disk.Count && _sums.All(kv => disk.TryGetValue(kv.Key, out var s) && s == kv.Value.Sha256)) _dirty = false;
        }
    }

    /// <summary>Записати суми наявних файлів, яких ще немає в обліку (сховище, створене до появи SHA256SUMS).</summary>
    public int RecordExisting(Action<string>? onFile = null, CancellationToken ct = default)
    {
        int n = 0;
        foreach (var path in _inner.List("", recursive: true).Where(IsTracked))
        {
            ct.ThrowIfCancellationRequested();
            lock (_lock) if (_sums.ContainsKey(path)) continue;
            onFile?.Invoke(path);
            var data = _inner.ReadAll(path);
            lock (_lock) { _sums[path] = (Convert.ToHexString(SHA256.HashData(data)), Convert.ToHexString(MD5.HashData(data))); _dirty = true; }
            n++;
        }
        return n;
    }

    /// <summary>Зберегти SHA256SUMS і MD5SUMS, якщо були зміни. Запис атомарний (через тимчасовий файл).</summary>
    public void Flush()
    {
        string sha, md5;
        lock (_lock)
        {
            if (!_dirty) return;
            var ordered = _sums.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
            sha = string.Concat(ordered.Select(kv => $"{kv.Value.Sha256.ToLowerInvariant()} *{kv.Key}\n"));
            md5 = string.Concat(ordered.Where(kv => kv.Value.Md5.Length > 0).Select(kv => $"{kv.Value.Md5.ToLowerInvariant()} *{kv.Key}\n"));
            _dirty = false;
        }
        try
        {
            _inner.WriteAll(Md5Sums, Encoding.UTF8.GetBytes(md5), overwrite: true);
            _inner.WriteAll(Sha256Sums, Encoding.UTF8.GetBytes(sha), overwrite: true);
        }
        catch
        {
            lock (_lock) _dirty = true; // не вдалося — спробуємо наступного разу, а помилку віддаємо вище
            throw;
        }
    }

    private static Dictionary<string, string> Parse(byte[] text)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in Encoding.UTF8.GetString(text).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            int sp = line.IndexOf(' ');
            if (sp <= 0 || sp + 2 > line.Length) throw new InvalidDataException("Пошкоджений рядок у файлі сум сховища: " + line);
            d[line[(sp + 2)..]] = line[..sp].ToUpperInvariant();
        }
        return d;
    }
}
