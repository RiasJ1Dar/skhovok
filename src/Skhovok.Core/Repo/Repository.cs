using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Skhovok.Core.Chunking;
using Skhovok.Core.Crypto;
using Skhovok.Core.Storage;

namespace Skhovok.Core.Repo;

/// <summary>
/// Відкрите (розблоковане) сховище. Тримає майстер-ключ і похідні ключі, індекс блоків,
/// уміє читати й писати зашифровані об'єкти.
/// </summary>
public sealed class Repository : IDisposable
{
    public IStorage Storage { get; }
    public RepoConfig Config { get; }
    internal Sealer Sealer { get; }
    internal Chunker Chunker { get; }
    private readonly byte[] _master;
    private readonly byte[] _idKey;

    /// <summary>Усі відомі блоки: id → де лежить. Заповнюється з індексних файлів.</summary>
    public ConcurrentDictionary<ChunkId, BlobLocation> Index { get; } = new();

    /// <summary>Чиї вже прочитані знімки (див. <see cref="Origins"/>).</summary>
    internal ConcurrentDictionary<string, Origin> KnownOrigins { get; } = new(StringComparer.Ordinal);

    /// <summary>Те саме сховище, що й <see cref="Storage"/>, з обліком SHA-256/MD5 кожного записаного файлу.</summary>
    public ChecksummedStorage Checksums { get; }

    private Repository(IStorage storage, RepoConfig config, byte[] master)
    {
        Checksums = ChecksummedStorage.Wrap(storage);
        Storage = Checksums;
        Config = config;
        _master = master;
        Sealer = new Sealer(master);
        _idKey = Primitives.Derive(master, "chunk-id", 32);
        Chunker = new Chunker(Primitives.Derive(master, "chunker", 64));
    }

    /// <summary>Майстер-ключ — лише для збереження під DPAPI «пам'ятати на цьому ПК».</summary>
    public byte[] ExportMasterKey() => (byte[])_master.Clone();

    public ChunkId ComputeChunkId(ReadOnlySpan<byte> data) => new(HMACSHA256.HashData(_idKey, data));

    // ───────────── створення й відкриття ─────────────

    public static bool IsRepository(IStorage storage) => storage.Exists(RepoPaths.Config);

    /// <summary>Нове сховище. Повертає ключ відновлення — його треба показати людині ОДИН раз і попросити записати.</summary>
    public static (Repository Repo, string RecoveryCode) Create(IStorage storage, string password, Argon2Settings? argon = null)
    {
        if (IsRepository(storage)) throw new InvalidOperationException("У цій теці вже є сховище: " + storage.Description);
        storage = ChecksummedStorage.Wrap(storage); // суми — з першого ж файлу
        ValidatePassword(password);
        argon ??= Argon2Settings.CreateDefault();
        var master = Primitives.Random(Primitives.KeySize);
        var (code, recoveryKey) = RecoveryCode.Create();
        var config = new RepoConfig
        {
            RepoId = RepoPaths.NewId(),
            CreatedUtc = DateTime.UtcNow,
            Argon2 = RepoConfig.Argon2Json.From(argon),
            PasswordWrapped = Convert.ToBase64String(KeyWrap.WrapWithPassword(master, argon.DeriveKey(password))),
            RecoveryWrapped = Convert.ToBase64String(KeyWrap.WrapWithRecovery(master, recoveryKey)),
            KeyCheck = KeyCheckOf(master),
        };
        storage.WriteAll(RepoPaths.Config, config.Serialize());
        storage.WriteAll("ВІДНОВЛЕННЯ.txt", Encoding.UTF8.GetBytes(RecoveryReadme));
        var repo = new Repository(storage, config, master);
        repo.Checksums.Flush();
        return (repo, code);
    }

    public static RepoConfig ReadConfig(IStorage storage)
    {
        if (!IsRepository(storage)) throw new FileNotFoundException("У теці немає сховища (skhovok.config): " + storage.Description);
        return RepoConfig.Parse(storage.ReadAll(RepoPaths.Config));
    }

    public static Repository OpenWithPassword(IStorage storage, string password)
    {
        var cfg = ReadConfig(storage);
        var kek = cfg.Argon2.ToSettings().DeriveKey(password);
        try { return Load(storage, cfg, KeyWrap.UnwrapWithPassword(Convert.FromBase64String(cfg.PasswordWrapped), kek)); }
        catch (TamperedException) { throw new WrongPasswordException("Неправильний пароль (або файл skhovok.config пошкоджено)."); }
    }

    public static Repository OpenWithRecoveryCode(IStorage storage, string code)
    {
        var cfg = ReadConfig(storage);
        var key = RecoveryCode.Parse(code);
        try { return Load(storage, cfg, KeyWrap.UnwrapWithRecovery(Convert.FromBase64String(cfg.RecoveryWrapped), key)); }
        catch (TamperedException) { throw new WrongPasswordException("Ключ відновлення не підходить до цього сховища."); }
    }

    /// <summary>Відкрити збереженим майстер-ключем (автоматичний бекап за розкладом).</summary>
    public static Repository OpenWithMasterKey(IStorage storage, byte[] master)
    {
        var cfg = ReadConfig(storage);
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(cfg.KeyCheck), Convert.FromBase64String(KeyCheckOf(master))))
            throw new WrongPasswordException("Збережений на цьому ПК ключ не підходить до сховища — введіть пароль заново.");
        return Load(storage, cfg, master);
    }

    /// <summary>Контрольне значення ключа: однобічна функція, сам ключ із нього не відновити.</summary>
    private static string KeyCheckOf(byte[] master) => Convert.ToBase64String(Primitives.Derive(master, "key-check", 32));

    private static Repository Load(IStorage storage, RepoConfig cfg, byte[] master)
    {
        var repo = new Repository(storage, cfg, master);
        repo.ReloadIndex();
        return repo;
    }

    public void ChangePassword(string newPassword)
    {
        ValidatePassword(newPassword);
        var argon = Argon2Settings.CreateDefault();
        Config.Argon2 = RepoConfig.Argon2Json.From(argon);
        Config.PasswordWrapped = Convert.ToBase64String(KeyWrap.WrapWithPassword(_master, argon.DeriveKey(newPassword)));
        // Заміна атомарна: тимчасовий файл → перейменування поверх старого.
        Storage.WriteAll(RepoPaths.Config, Config.Serialize(), overwrite: true);
        Checksums.Flush();
    }

    public static void ValidatePassword(string password)
    {
        if (password.Length < 12)
            throw new ArgumentException("Пароль має бути не коротший за 12 символів. Краще — фраза з кількох слів.");
    }

    // ───────────── індекс ─────────────

    /// <summary>Індексні файли, які увійшли в <see cref="Index"/> при останньому завантаженні.</summary>
    public IReadOnlyList<string> LoadedIndexFiles { get; private set; } = [];

    public void ReloadIndex()
    {
        for (int attempt = 1; ; attempt++)
        {
            Index.Clear();
            Checksums.Reload();
            var files = Storage.List(RepoPaths.Index).Where(f => f.EndsWith(".idx")).ToList();
            string? reading = null;
            try
            {
                foreach (var file in files)
                {
                    var id = Path.GetFileNameWithoutExtension(reading = file);
                    foreach (var (cid, loc) in IndexFile.Read(this, id)) Index[cid] = loc;
                }
            }
            // Чистка на іншому ПК саме замінила старі індексні файли новим: читаємо все заново, а не падаємо.
            catch (IOException) when (attempt < 6 && IsGone($"{RepoPaths.Index}/{reading}")) { continue; }
            LoadedIndexFiles = files;
            return;
        }
    }

    /// <summary>Файл, який щойно був у переліку, прибрав інший ПК (а не збій мережі чи диска).</summary>
    internal bool IsGone(string path)
    {
        Storage.Refresh();
        return !Storage.Exists(path);
    }

    // ───────────── зашифровані об'єкти ─────────────

    public byte[] SealObject(BlobKind kind, string name, byte[] plain) =>
        Sealer.Seal(kind, Encoding.UTF8.GetBytes(name), Compression.Pack(plain, System.IO.Compression.CompressionLevel.Optimal));

    public byte[] OpenObject(BlobKind kind, string name, byte[] sealedData) =>
        Compression.Unpack(Sealer.Open(kind, Encoding.UTF8.GetBytes(name), sealedData));

    /// <summary>Прочитати один блок: зашифровані байти з пакета → перевірка MAC → розшифрування → розпакування → перевірка id.</summary>
    public byte[] ReadChunk(ChunkId id, PackCache? cache = null)
    {
        if (!Index.TryGetValue(id, out var loc)) throw new KeyNotFoundException($"Блоку {id} немає в індексі сховища.");
        return ReadChunkFromPack(id, loc, cache);
    }

    /// <summary>Прочитати блок за явно вказаним місцем (перепакування, перевірка заголовків).</summary>
    public byte[] ReadChunkFromPack(ChunkId id, BlobLocation loc, PackCache? cache = null)
    {
        var sealedData = cache is not null
            ? cache.Read(loc)
            : Storage.ReadRange(RepoPaths.Pack(loc.PackId), loc.Offset, loc.Length);
        var data = Compression.Unpack(Sealer.Open(BlobKind.Chunk, id.ToBytes(), sealedData), loc.RawLength);
        if (ComputeChunkId(data) != id) throw new TamperedException($"Вміст блоку {id} не відповідає його ідентифікатору.");
        return data;
    }

    /// <summary>Суми зберігаються після кожного знімка і чистки; тут — на випадок перерваної операції.</summary>
    public void Dispose()
    {
        try { Checksums.Flush(); }
        finally { CryptographicOperations.ZeroMemory(_master); }
    }

    private const string RecoveryReadme = """
        СХОВОК — зашифровані резервні копії
        ===================================

        У цій теці лежать ЗАШИФРОВАНІ резервні копії. Без пароля або ключа відновлення
        їх не прочитає ніхто — ні Google, ні автор програми.

        Як відновити на новому комп'ютері:
          1. Запустіть program\Skhovok.exe з цієї ж теки (або свіжу збірку з GitHub).
          2. «У мене вже є копії» → Google Drive або ЦЯ тека.
          3. Введіть пароль. Якщо пароль втрачено — позначте «Не пам'ятаю пароль» і введіть
             ключ відновлення з паперу (64 символи групами по 4).
          4. Сторінка «Відновити» → оберіть дату → файл або «Відновити все за цю дату…».

        Що в теках:
          skhovok.config  — параметри і загорнутий (зашифрований) ключ. НЕ видаляти.
          packs\          — зашифровані пакети з даними файлів.
          index\          — зашифрований покажчик: який блок у якому пакеті.
          snapshots\      — зашифровані знімки (версії): які файли були на дату.
          settings\       — зашифровані налаштування програми (які теки зберігати).

        Шифрування: каскад ДСТУ 7624 «Калина-512/512» → AES-256, автентичність HMAC-SHA512,
        цілісність файлів — хеш ДСТУ 7564 «Купина-512», пароль — Argon2id.
        """;
}

public sealed class WrongPasswordException(string message) : Exception(message);
