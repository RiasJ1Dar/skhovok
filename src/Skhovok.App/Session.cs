using System.Security.Cryptography;
using System.Text.Json;
using Skhovok.Core.Backup;
using Skhovok.Core.Maintenance;
using Skhovok.Core.Repo;
using Skhovok.Core.Restore;
using Skhovok.Core.Settings;
using Skhovok.Core.Storage;

namespace Skhovok.App;

/// <summary>Що пам'ятає програма на ЦЬОМУ ПК (%LOCALAPPDATA%\Skhovok). У хмару не йде.</summary>
public sealed class LocalState
{
    public string RepoPath { get; set; } = "";
    public bool RememberKey { get; set; } = true;
    public DateTime? LastRunUtc { get; set; }
    public string LastRunKind { get; set; } = "";
    public bool LastRunOk { get; set; }
    public string LastRunSummary { get; set; } = "";
    /// <summary>Коли востаннє ДОВЕДЕНО до кінця повну перевірку — окремо для кожного сховища (ключ — RepoId).</summary>
    public Dictionary<string, DateTime> LastFullCheckUtc { get; set; } = [];
    public DateTime? LastFullCheck(string repoId) => LastFullCheckUtc.TryGetValue(repoId, out var t) ? t : null;
    /// <summary>
    /// Коли востаннє бекап дійшов до знімка — для кожного місця сховища (ключ — RepoPath).
    /// За ключем-шляхом, а не RepoId: «чи прострочено» перевіряється ДО відкриття сховища, без мережі.
    /// </summary>
    public Dictionary<string, DateTime> LastBackupOkUtc { get; set; } = [];
    public DateTime? LastBackupOk() => LastBackupOkUtc.TryGetValue(RepoPath, out var t) ? t : null;

    /// <summary>SKHOVOK_HOME — для перевірок: ізольований стан, справжні налаштування користувача не зачіпаються.</summary>
    public static readonly string Dir = Environment.GetEnvironmentVariable("SKHOVOK_HOME") is { Length: > 0 } home
        ? home
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Skhovok");
    static string StatePath => Path.Combine(Dir, "local.json");
    static string SettingsPath => Path.Combine(Dir, "settings.json");
    public static string LogDir => Path.Combine(Dir, "logs");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static LocalState Load()
    {
        try { return File.Exists(StatePath) ? JsonSerializer.Deserialize<LocalState>(File.ReadAllBytes(StatePath)) ?? new() : new(); }
        catch (JsonException ex) { Log.Write("local.json пошкоджено, створено новий: " + ex.Message); return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllBytes(StatePath, JsonSerializer.SerializeToUtf8Bytes(this, Json));
    }

    public static AppSettings? LoadSettings()
    {
        if (!File.Exists(SettingsPath)) return null;
        try { return AppSettings.Parse(File.ReadAllBytes(SettingsPath)); }
        catch (JsonException ex) { Log.Write("settings.json пошкоджено: " + ex.Message); return null; }
    }

    public static void SaveSettings(AppSettings s)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllBytes(SettingsPath, s.Serialize());
    }

    // ── Майстер-ключ під DPAPI: розшифрувати може лише цей користувач Windows на цьому ПК ──

    static string KeyPath(string repoId) => Path.Combine(Dir, repoId, "key.dpapi");
    static readonly byte[] Entropy = "Skhovok master key v1"u8.ToArray();

    public static void StoreKey(string repoId, byte[] master)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(KeyPath(repoId))!);
        File.WriteAllBytes(KeyPath(repoId), ProtectedData.Protect(master, Entropy, DataProtectionScope.CurrentUser));
    }

    public static byte[]? TryLoadKey(string repoId)
    {
        var p = KeyPath(repoId);
        if (!File.Exists(p)) return null;
        try { return ProtectedData.Unprotect(File.ReadAllBytes(p), Entropy, DataProtectionScope.CurrentUser); }
        catch (CryptographicException ex) { Log.Write("Збережений ключ не розшифровується (інший користувач/ПК?): " + ex.Message); return null; }
    }

    public static void ForgetKey(string repoId)
    {
        var p = KeyPath(repoId);
        if (File.Exists(p)) File.Delete(p);
    }

    public static string CachePath(string repoId) => Path.Combine(Dir, repoId, "files.cache");
}

/// <summary>Журнал у %LOCALAPPDATA%\Skhovok\logs\РРРР-ММ.log — щоб помилки автоматичних запусків не губились.</summary>
public static class Log
{
    static readonly object Lock = new();
    public static string CurrentFile => Path.Combine(LocalState.LogDir, $"{DateTime.Now:yyyy-MM}.log");
    public static void Write(string message)
    {
        lock (Lock)
        {
            Directory.CreateDirectory(LocalState.LogDir);
            File.AppendAllText(CurrentFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
        }
    }
}

/// <summary>Відкрите сховище + налаштування. Усі операції — тут, і GUI, і режим командного рядка кличуть їх однаково.</summary>
public sealed class Session : IDisposable
{
    public LocalState Local { get; }
    public AppSettings Settings { get; private set; }
    public Repository Repo { get; }
    private readonly Mutex _mutex;

    private Session(LocalState local, AppSettings settings, Repository repo)
    {
        Local = local;
        Settings = settings;
        Repo = repo;
        // Один ПК — одна операція зі сховищем одночасно (GUI і запуск за розкладом не заважають одне одному).
        _mutex = new Mutex(false, @"Local\Skhovok-" + repo.Config.RepoId);
    }

    public static Session Start(LocalState local, Repository repo, bool rememberKey)
    {
        // Storage — обгортка з обліком сум; місце сховища — у вкладеному сховищі.
        local.RepoPath = StorageLocation.Of(repo.Checksums.Inner);
        local.RememberKey = rememberKey;
        if (rememberKey) LocalState.StoreKey(repo.Config.RepoId, repo.ExportMasterKey());
        else LocalState.ForgetKey(repo.Config.RepoId);
        local.Save();
        var settings = LocalState.LoadSettings() ?? LoadSettingsFromRepo(repo) ?? AppSettings.CreateDefault(Path.Combine(LocalState.Dir, "default-sources.json"));
        LocalState.SaveSettings(settings);
        return new Session(local, settings, repo);
    }

    /// <summary>Автоматичне відкриття збереженим ключем. null — якщо ключа немає (треба пароль).</summary>
    public static Session? TryResume(LocalState local)
    {
        if (string.IsNullOrEmpty(local.RepoPath)) return null;
        var storage = StorageLocation.Open(local.RepoPath);
        if (!Repository.IsRepository(storage)) return null;
        var cfg = Repository.ReadConfig(storage);
        var key = LocalState.TryLoadKey(cfg.RepoId);
        if (key is null) return null;
        try { return Start(local, Repository.OpenWithMasterKey(storage, key), rememberKey: true); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public void UpdateSettings(AppSettings s)
    {
        Settings = s;
        LocalState.SaveSettings(s);
    }

    /// <summary>Налаштування зберігаються і в сховищі (зашифровано) — на новому ПК список тек підтягнеться сам.</summary>
    void SaveSettingsToRepo()
    {
        var name = RepoPaths.NewTimedName(DateTime.UtcNow);
        Repo.Storage.WriteAll(RepoPaths.SettingsFile(name), Repo.SealObject(Core.Crypto.BlobKind.Settings, name, Settings.Serialize()));
        var all = Repo.Storage.List(RepoPaths.Settings).Where(f => f.EndsWith(".set")).Order(StringComparer.Ordinal).ToList();
        foreach (var old in all.Take(Math.Max(0, all.Count - 5))) Repo.Storage.Delete($"{RepoPaths.Settings}/{old}");
    }

    static AppSettings? LoadSettingsFromRepo(Repository repo)
    {
        var last = repo.Storage.List(RepoPaths.Settings).Where(f => f.EndsWith(".set")).Order(StringComparer.Ordinal).LastOrDefault();
        if (last is null) return null;
        var name = last[..^4];
        return AppSettings.Parse(repo.OpenObject(Core.Crypto.BlobKind.Settings, name, repo.Storage.ReadAll(RepoPaths.SettingsFile(name))));
    }

    /// <summary>Поклади поруч з даними саму програму: після загибелі ПК її не треба шукати.</summary>
    void CopyProgramToRepo(BackupProgress p)
    {
        var exe = Environment.ProcessPath;
        if (exe is null || !exe.EndsWith("Skhovok.exe", StringComparison.OrdinalIgnoreCase)) return;
        var rel = $"{RepoPaths.Program}/Skhovok.exe";
        var bytes = File.ReadAllBytes(exe);
        // Звірка за записаним SHA256SUMS — без завантаження 50 МБ із хмари при кожному бекапі.
        if (Repo.Storage.Exists(rel) && Repo.Storage.Size(rel) == bytes.Length &&
            Repo.Checksums.Sums.TryGetValue(rel, out var rec) && rec.Sha256 == Convert.ToHexString(SHA256.HashData(bytes))) return;
        Repo.Storage.WriteAll(rel, bytes, overwrite: true);
        p.Info("Копію програми покладено в сховище: program\\Skhovok.exe");
    }

    T Exclusive<T>(string what, Func<T> action)
    {
        bool taken;
        try { taken = _mutex.WaitOne(TimeSpan.FromSeconds(2)); }
        catch (AbandonedMutexException) { taken = true; }
        if (!taken) throw new InvalidOperationException($"Зараз уже йде інша операція зі сховищем (можливо, бекап за розкладом). «{what}» — пізніше.");
        try { return action(); }
        finally { _mutex.ReleaseMutex(); }
    }

    /// <summary>Повну перевірку доведено до кінця (знайдені проблеми — у журналі; повторювати щодня не треба).</summary>
    void MarkFullCheck()
    {
        Local.LastFullCheckUtc[Repo.Config.RepoId] = DateTime.UtcNow;
        Local.Save();
    }

    void Remember(string kind, bool ok, string summary)
    {
        Local.LastRunUtc = DateTime.UtcNow;
        Local.LastRunKind = kind;
        Local.LastRunOk = ok;
        Local.LastRunSummary = summary;
        Local.Save();
        Log.Write($"{kind}: {(ok ? "OK" : "ПОМИЛКА")} — {summary}");
    }

    public Snapshot Backup(BackupProgress p, CancellationToken ct, bool scheduled = false)
    {
        return Exclusive("Бекап", () =>
        {
            try
            {
                Repo.ReloadIndex(); // інший ПК міг дописати своє
                var cache = FileCache.Load(LocalState.CachePath(Repo.Config.RepoId));
                var verify = scheduled && Settings.Schedule.VerifyHashes;
                var snap = new BackupEngine(Repo, cache, p) { VerifyHashes = verify }.Run(Settings.Sources, Settings.Threads, ct);
                Local.LastBackupOkUtc[Local.RepoPath] = snap.TimeUtc; // знімок є — прострочки немає (помилки окремих файлів — у журналі)
                Local.Save();
                SaveSettingsToRepo();
                try { CopyProgramToRepo(p); }
                catch (IOException ex) { p.Info("Не вдалося скопіювати програму в сховище: " + ex.Message); Log.Write("Копія програми: " + ex.Message); }
                Repo.Checksums.Flush(); // налаштування і копія програми — теж у SHA256SUMS
                var summary = $"знімок {snap.Name}: файлів {snap.FileCount:N0}, нових {Format.Bytes(snap.NewBytes)}, помилок {snap.Errors.Count}";
                if (verify) summary += $"; хеші звірено, змінено без зміни дати: {Interlocked.Read(ref p.SilentChanges):N0}";
                var ok = snap.IsComplete;
                if (scheduled)
                {
                    var pr = new PruneEngine(Repo, p).Run(Settings.Retention, allowRepack: false, ct: ct);
                    p.Info($"Автоматична чистка: видалено знімків {pr.SnapshotsRemoved}, пакетів {pr.PacksRemoved}.");
                    // Після кожного бекапу за розкладом — швидка перевірка: чи все записане справді лежить у сховищі.
                    // Раз на Schedule.FullCheckDays днів — повна: SHA-256 кожного файлу і розшифровка кожного блоку.
                    var full = Settings.Schedule.FullCheckDue(Local.LastFullCheck(Repo.Config.RepoId), DateTime.UtcNow);
                    var chk = new CheckEngine(Repo, p).Run(full, ct);
                    if (full) MarkFullCheck();
                    var what = full ? "повна перевірка" : "швидка перевірка";
                    summary += chk.Ok ? $"; {what} OK" : $"; {what.ToUpperInvariant()}: проблем {chk.Problems.Count}";
                    foreach (var pr2 in chk.Problems.Take(50)) Log.Write("   перевірка: " + pr2);
                    ok &= chk.Ok;
                }
                Remember(scheduled ? "Бекап за розкладом" : "Бекап", ok, summary);
                foreach (var e in snap.Errors.Take(200)) Log.Write($"   помилка: {e.Path}: {e.Message}");
                return snap;
            }
            catch (OperationCanceledException) { Remember("Бекап", false, "скасовано"); throw; }
            catch (Exception ex) { Remember(scheduled ? "Бекап за розкладом" : "Бекап", false, ex.Message); throw; }
        });
    }

    public RestoreResult Restore(Snapshot snap, string target, string filter, ExistingFileMode mode, BackupProgress p, CancellationToken ct) =>
        Exclusive("Відновлення", () =>
        {
            var r = new RestoreEngine(Repo, p).Run(snap, target, filter, mode, 0, ct);
            Remember("Відновлення", r.Ok, $"{snap.Name} → {target}: файлів {r.Files:N0}, пропущено {r.Skipped:N0}, помилок {r.Errors.Count}");
            return r;
        });

    public CheckResult Check(bool full, BackupProgress p, CancellationToken ct) =>
        Exclusive("Перевірка", () =>
        {
            Repo.ReloadIndex();
            var r = new CheckEngine(Repo, p).Run(full, ct);
            if (full) MarkFullCheck();
            Remember(full ? "Повна перевірка" : "Швидка перевірка", r.Ok,
                $"пакетів {r.Packs}, блоків {r.Chunks:N0}" + (full ? $", файлів звірено за SHA-256 {r.FilesHashed:N0}" : "") + $", проблем {r.Problems.Count}");
            foreach (var pr in r.Problems.Take(200)) Log.Write("   " + pr);
            return r;
        });

    /// <summary>Додати в SHA256SUMS/MD5SUMS суми файлів, яких там ще немає (читає їх зі сховища).</summary>
    public int RecordSums(BackupProgress p, CancellationToken ct) =>
        Exclusive("Запис сум", () =>
        {
            p.Phase = "Запис сум наявних файлів";
            var n = Repo.Checksums.RecordExisting(f => p.CurrentFile = f, ct);
            Repo.Checksums.Flush();
            Remember("Запис сум", true, $"додано файлів: {n}");
            return n;
        });

    public PruneResult Prune(BackupProgress p, CancellationToken ct) =>
        Exclusive("Чистка", () =>
        {
            var r = new PruneEngine(Repo, p).Run(Settings.Retention, ct: ct);
            Remember("Чистка", true, $"видалено знімків {r.SnapshotsRemoved}, пакетів {r.PacksRemoved}, перепаковано {r.PacksRepacked}, звільнено {Format.Bytes(r.BytesFreed)}");
            return r;
        });

    public void Dispose()
    {
        Repo.Dispose();
        _mutex.Dispose();
    }
}
