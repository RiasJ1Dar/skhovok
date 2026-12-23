namespace Skhovok.Core.Storage;

/// <summary>
/// Куди пишуться зашифровані файли сховища. Шляхи — відносні, через «/».
/// Зараз одна реалізація — звичайна тека (Google Drive для ПК, зовнішній диск, мережева тека).
/// Прямий доступ до Google Drive API можна додати окремою реалізацією, не чіпаючи решту.
/// </summary>
public interface IStorage
{
    string Description { get; }
    bool Exists(string path);
    long Size(string path);
    DateTime ModifiedUtc(string path);
    byte[] ReadAll(string path);
    byte[] ReadRange(string path, long offset, int length);
    /// <summary>
    /// Атомарний запис: спершу тимчасовий файл, потім перейменування. Перевіряє розмір після запису.
    /// Без <paramref name="overwrite"/> наявний файл не перезаписується (помилка).
    /// </summary>
    void WriteAll(string path, ReadOnlySpan<byte> data, bool overwrite = false);
    void Delete(string path);
    /// <summary>Імена файлів (без шляху теки) у теці; рекурсивно — відносні шляхи від теки.</summary>
    IReadOnlyList<string> List(string dir, bool recursive = false);
    /// <summary>
    /// Забути закешований перелік файлів і перечитати його з місця зберігання. Потрібно на початку кожної
    /// операції: поки програма відкрита, бекап за розкладом (окремий процес) чи інший ПК дописує сховище.
    /// Теці нічого не треба — вона читає диск щоразу.
    /// </summary>
    void Refresh() { }
}

public sealed class FolderStorage : IStorage
{
    private readonly string _root;

    public FolderStorage(string root)
    {
        _root = Path.GetFullPath(root);
        Directory.CreateDirectory(_root);
    }

    public string Root => _root;
    public string Description => _root;

    private string Full(string rel)
    {
        var full = Path.GetFullPath(Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(_root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Шлях виходить за межі сховища: " + rel);
        return full;
    }

    public bool Exists(string path) => File.Exists(Full(path));
    public long Size(string path) => new FileInfo(Full(path)).Length;
    public DateTime ModifiedUtc(string path) => File.GetLastWriteTimeUtc(Full(path));
    public byte[] ReadAll(string path) => WhenFree(() => File.ReadAllBytes(Full(path)));

    /// <summary>
    /// Файл на мить може бути зайнятий: його читає інший ПК у спільній теці, антивірус або синхронізація — і Windows тоді
    /// відмовляє в заміні чи видаленні («Access to the path is denied»). Це минає за частки секунди, тож пробуємо ще.
    /// Справжня заборона доступу за кілька секунд нікуди не дінеться і піде вище як помилка.
    /// </summary>
    private static T WhenFree<T>(Func<T> action)
    {
        for (int wait = 50; ; wait *= 2)
        {
            try { return action(); }
            catch (Exception ex) when (wait <= 3200 && IsBusy(ex)) { Thread.Sleep(wait); } // разом до 6,4 с
        }
    }

    // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION; «немає файлу» чи «вже існує» — не «зайнято», їх не повторюємо.
    private static bool IsBusy(Exception ex) => ex is UnauthorizedAccessException || (ex is IOException && (ex.HResult & 0xFFFF) is 32 or 33);

    public byte[] ReadRange(string path, long offset, int length)
    {
        using var fs = WhenFree(() => new FileStream(Full(path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, FileOptions.RandomAccess));
        fs.Position = offset;
        var buf = new byte[length];
        fs.ReadExactly(buf);
        return buf;
    }

    public void WriteAll(string path, ReadOnlySpan<byte> data, bool overwrite = false)
    {
        var full = Full(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var tmp = full + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Flush(true);
            }
            WhenFree(() => { File.Move(tmp, full, overwrite); return true; });
        }
        catch
        {
            // Тимчасовий файл не лишаємо, але помилку не ковтаємо — вона йде вище.
            if (File.Exists(tmp)) File.Delete(tmp);
            throw;
        }
        var written = new FileInfo(full).Length;
        if (written != data.Length)
            throw new IOException($"Після запису розмір {path} = {written}, очікувалось {data.Length}.");
    }

    public void Delete(string path)
    {
        var full = Full(path);
        WhenFree(() => { if (File.Exists(full)) File.Delete(full); return true; });
    }

    public IReadOnlyList<string> List(string dir, bool recursive = false)
    {
        var full = Full(dir);
        if (!Directory.Exists(full)) return [];
        var opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        return Directory.EnumerateFiles(full, "*", opt)
            .Where(f => !Path.GetFileName(f).Contains(".tmp-"))
            .Select(f => Path.GetRelativePath(full, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)
            .ToList();
    }
}
