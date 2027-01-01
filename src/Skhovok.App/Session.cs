using System.Security.Cryptography;
using System.Text.Json;
using Skhovok.Core.Backup;
using Skhovok.Core.Maintenance;
using Skhovok.Core.Receive;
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
    /// <summary>Непідтверджені підозри на шифрувальник (ключ — RepoId). Поки є запис, старі версії не видаляються.</summary>
    public Dictionary<string, GuardAlert> GuardAlerts { get; set; } = [];
    /// <summary>Коли востаннє чистка перепаковувала пакети (ключ — RepoId).</summary>
    public Dictionary<string, DateTime> LastRepackUtc { get; set; } = [];
    /// <summary>Коли востаннє оновлено другу копію (ключ — RepoId).</summary>
    public Dictionary<string, DateTime> LastMirrorUtc { get; set; } = [];
    /// <summary>Коли востаннє без помилок перевірено теки з інших ПК (ключ — RepoPath: питаємо до відкриття сховища).</summary>
    public Dictionary<string, DateTime> LastReceiveUtc { get; set; } = [];
    public DateTime? LastReceive() => LastReceiveUtc.TryGetValue(RepoPath, out var t) ? t : null;
    /// <summary>Коли востаннє показано сповіщення кожного виду — щоб не сипати ними кожні 2 години.</summary>
    public Dictionary<string, DateTime> LastNotifyUtc { get; set; } = [];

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
        var s = ReadDisk() ?? new();
        s.RememberSeen();
        return s;
    }

    /// <summary>
    /// Зберегти, НЕ затираючи того, що за цей час записав інший процес (бекап за розкладом, поки вікно відкрите):
    /// під міжпроцесним замком перечитати файл, злити (пізніші відмітки перемагають) і записати атомарно.
    /// </summary>
    public void Save() => Locked(() =>
    {
        if (ReadDisk() is { } disk) MergeFrom(disk);
        Directory.CreateDirectory(Dir);
        var tmp = StatePath + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(this, Json));
        File.Move(tmp, StatePath, overwrite: true);
        RememberSeen();
    });

    /// <summary>Підтягнути з файлу те, що записав інший процес (без запису).</summary>
    public void Sync() => Locked(() =>
    {
        if (ReadDisk() is { } disk) MergeFrom(disk);
        RememberSeen();
    });

    // Які підозри ми вже бачили: прибрана людиною не має повернутися з файлу при злитті.
    private Dictionary<string, DateTime> _seenGuards = [];
    private readonly Lock _gate = new();

    void RememberSeen() => _seenGuards = GuardAlerts.ToDictionary(kv => kv.Key, kv => kv.Value.TimeUtc);

    void MergeFrom(LocalState d)
    {
        if (StateMerge.IsNewer(d.LastRunUtc, LastRunUtc))
            (LastRunUtc, LastRunKind, LastRunOk, LastRunSummary) = (d.LastRunUtc, d.LastRunKind, d.LastRunOk, d.LastRunSummary);
        StateMerge.Latest(LastFullCheckUtc, d.LastFullCheckUtc);
        StateMerge.Latest(LastBackupOkUtc, d.LastBackupOkUtc);
        StateMerge.Latest(LastRepackUtc, d.LastRepackUtc);
        StateMerge.Latest(LastMirrorUtc, d.LastMirrorUtc);
        StateMerge.Latest(LastNotifyUtc, d.LastNotifyUtc);
        StateMerge.Latest(LastReceiveUtc, d.LastReceiveUtc);
        StateMerge.Removable(GuardAlerts, d.GuardAlerts, _seenGuards, a => a.TimeUtc);
        // RepoPath і RememberKey міняє лише людина у вікні — лишаються наші.
    }

    static readonly string MutexName = @"Local\Skhovok-state-" +
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(Dir).ToUpperInvariant())))[..16];

    void Locked(Action action)
    {
        lock (_gate)
        {
            using var m = new Mutex(false, MutexName);
            bool own;
            try { own = m.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { own = true; }
            if (!own) throw new IOException("local.json понад 10 с зайнятий іншим процесом Сховку.");
            try { action(); }
            finally { m.ReleaseMutex(); }
        }
    }

    static LocalState? ReadDisk()
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return File.Exists(StatePath) ? JsonSerializer.Deserialize<LocalState>(File.ReadAllBytes(StatePath)) : null; }
            catch (JsonException ex) { Log.Write("local.json пошкоджено, береться порожній: " + ex.Message); return null; }
            catch (IOException) when (attempt < 5) { Thread.Sleep(100); } // інший процес саме підміняє файл
        }
    }

    public static AppSettings? LoadSettings()
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return File.Exists(SettingsPath) ? AppSettings.Parse(File.ReadAllBytes(SettingsPath)) : null; }
            catch (JsonException ex) { Log.Write("settings.json пошкоджено: " + ex.Message); return null; }
            catch (IOException) when (attempt < 10) { Thread.Sleep(50); } // інший процес саме підміняє файл
        }
    }

    // settings.json пишуть кілька процесів: вікно, бекап за розкладом (автопошук тек), MCP-сервер агента.
    // Тому кожен запис — під міжпроцесним замком, на СВІЖО прочитаній версії, і атомарно (тимчасовий файл + підміна):
    // інакше пізніший запис затирав би чужу зміну, а читач посеред запису бачив би обірваний JSON.
    static readonly string SettingsMutexName = @"Local\Skhovok-settings-" +
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(Dir).ToUpperInvariant())))[..16];

    /// <summary>
    /// Змінити налаштування, не затираючи чужого: під замком прочитати свіжу версію з диска, застосувати
    /// <paramref name="edit"/> і атомарно записати. Виняток з <paramref name="edit"/> — нічого не записується.
    /// <paramref name="whenMissing"/> — з чого почати, якщо файлу немає (або він пошкоджений); null — помилка.
    /// Повертає результат зміни і позначку часу запису (щоб власник вікна не прийняв свій запис за чужий).
    /// </summary>
    public static (T Result, AppSettings Settings, DateTime Stamp) EditSettings<T>(Func<AppSettings, T> edit, Func<AppSettings>? whenMissing = null)
    {
        using var m = new Mutex(false, SettingsMutexName);
        bool own;
        try { own = m.WaitOne(TimeSpan.FromSeconds(30)); }
        catch (AbandonedMutexException) { own = true; }
        if (!own) throw new IOException("settings.json понад 30 с зайнятий іншим процесом Сховку.");
        try
        {
            var s = LoadSettings() ?? whenMissing?.Invoke()
                ?? throw new InvalidOperationException("Налаштувань ще немає — людині треба один раз відкрити Сховок.");
            var result = edit(s);
            WriteSettingsAtomic(s);
            return (result, s, SettingsStamp());
        }
        finally { m.ReleaseMutex(); }
    }

    static void WriteSettingsAtomic(AppSettings s)
    {
        Directory.CreateDirectory(Dir);
        var tmp = SettingsPath + ".tmp-" + Environment.ProcessId;
        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            f.Write(s.Serialize());
            f.Flush(flushToDisk: true);
        }
        for (int attempt = 1; ; attempt++)
        {
            try { File.Move(tmp, SettingsPath, overwrite: true); return; }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 40) { Thread.Sleep(50); } // хтось саме читає
            catch { File.Delete(tmp); throw; }
        }
    }

    /// <summary>Коли settings.json змінено востаннє (його міг переписати інший процес — MCP-сервер, бекап з автопошуком).</summary>
    public static DateTime SettingsStamp() => File.Exists(SettingsPath) ? File.GetLastWriteTimeUtc(SettingsPath) : DateTime.MinValue;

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
    public static string OriginsPath(string repoId) => Path.Combine(Dir, repoId, "origins.json");
    public static string ReceiveStatePath(string repoId, ReceiveItem i) => Path.Combine(Dir, repoId, "receive",
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{i.Host}|{i.User}|{i.Path}".ToUpperInvariant() + "|" + i.Source)))[..16] + ".json");
}

/// <summary>Підозра на шифрувальник: яка версія, від якої порівнювали і що змінилось.</summary>
public sealed class GuardAlert
{
    public DateTime TimeUtc { get; set; }
    public string Snapshot { get; set; } = "";
    public string Previous { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<string> Examples { get; set; } = [];
}

/// <summary>Журнал у %LOCALAPPDATA%\Skhovok\logs\РРРР-ММ.log — щоб помилки автоматичних запусків не губились.</summary>
public static class Log
{
    static readonly object Lock = new();
    public static string CurrentFile => Path.Combine(LocalState.LogDir, $"{DateTime.Now:yyyy-MM}.log");
    /// <summary>
    /// Дописати рядок. Журнал пишуть одночасно кілька процесів (вікно, бекап за розкладом, MCP-сервер агента), тому
    /// файл відкривається на дописування зі спільним доступом — рядок іде одним записом у кінець. File.AppendAllText
    /// відкривав файл без спільного доступу, і другий процес ПАДАВ з винятком посеред роботи.
    /// Журнал не має валити операцію: якщо файл зайнятий чужою програмою і після повторів, — повідомлення в stderr.
    /// </summary>
    public static void Write(string message)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
        lock (Lock)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(LocalState.LogDir);
                    using var f = new FileStream(CurrentFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    f.Write(bytes);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt < 20) { Thread.Sleep(50); continue; }
                    try { Console.Error.WriteLine($"Сховок: не вдалося записати в журнал {CurrentFile}: {ex.Message}. Рядок: {message}"); }
                    catch (IOException) { } // stderr закрито — подітися рядку нікуди, але операцію це не зупиняє
                    return;
                }
            }
        }
    }
}

/// <summary>Зі сховищем уже працює інший процес Сховка. Для запуску за розкладом це не збій: наступного разу.</summary>
public sealed class BusyException(string message) : InvalidOperationException(message);

/// <summary>Що вийшло з однією текою: результат, або чому не вдалося, або нового немає.</summary>
public sealed record ReceiveOutcome(ReceiveItem Item, ReceiveResult? Result, string? Problem);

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
        RecallOrigins();
    }

    // Чия версія — видно лише всередині знімка, а він у хмарі. Раз прочитане пам'ятаємо на диску.
    private int _originsSaved;

    void RecallOrigins()
    {
        var path = LocalState.OriginsPath(Id);
        try
        {
            if (File.Exists(path)) Origins.Recall(Repo, JsonSerializer.Deserialize<Dictionary<string, Origin>>(File.ReadAllBytes(path)) ?? []);
        }
        catch (Exception ex) when (ex is JsonException or IOException) { Log.Write("origins.json не прочитано, дізнаюся зі знімків: " + ex.Message); }
        _originsSaved = Origins.Known(Repo).Count;
    }

    /// <summary>Записати, які версії чиї, якщо дізналися нове.</summary>
    public void SaveOrigins()
    {
        var known = Origins.Known(Repo);
        if (known.Count == _originsSaved) return;
        try
        {
            var path = LocalState.OriginsPath(Id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp-" + Environment.ProcessId;
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(known));
            File.Move(tmp, path, overwrite: true);
            _originsSaved = known.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Write("origins.json не записано (дізнаємось наступного разу): " + ex.Message); }
    }

    public static Session Start(LocalState local, Repository repo, bool rememberKey)
    {
        // Storage — обгортка з обліком сум; місце сховища — у вкладеному сховищі.
        local.RepoPath = StorageLocation.Of(repo.Checksums.Inner);
        local.RememberKey = rememberKey;
        if (rememberKey) LocalState.StoreKey(repo.Config.RepoId, repo.ExportMasterKey());
        else LocalState.ForgetKey(repo.Config.RepoId);
        local.Save();
        // Файлу немає (або пошкоджений) — список тек із зашифрованої копії в сховищі, інакше початковий.
        var (_, settings, stamp) = LocalState.EditSettings(_ => true,
            () => SettingsVault.Load(repo, Origin.Here) ?? AppSettings.CreateDefault(Path.Combine(LocalState.Dir, "default-sources.json")));
        return new Session(local, settings, repo) { _settingsStamp = stamp };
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

    /// <summary>
    /// Внести зміну в налаштування: вона застосовується до СВІЖОЇ версії з диска під міжпроцесним замком
    /// (див. <see cref="LocalState.EditSettings"/>), тож чуже — теку, додану агентом, автопошук бекапу — не затирає.
    /// Після цього <see cref="Settings"/> — те, що записано.
    /// </summary>
    public T UpdateSettings<T>(Func<AppSettings, T> change)
    {
        var (result, saved, stamp) = LocalState.EditSettings(change, () => Settings.Clone());
        Settings = saved;
        _settingsStamp = stamp;
        return result;
    }

    public void UpdateSettings(Action<AppSettings> change) => UpdateSettings<bool>(s => { change(s); return true; });

    private DateTime _settingsStamp;

    /// <summary>
    /// Перечитати settings.json, якщо його змінив інший процес (агент через MCP додав теку, поки вікно відкрите).
    /// true — налаштування змінились. Інакше вікно при наступному збереженні затерло б чуже.
    /// </summary>
    public bool ReloadSettingsIfChanged()
    {
        var stamp = LocalState.SettingsStamp();
        if (stamp == _settingsStamp) return false;
        _settingsStamp = stamp;
        if (LocalState.LoadSettings() is not { } fresh) return false;
        Settings = fresh;
        return true;
    }

    /// <summary>
    /// Автопошук: нові теки проєктів Claude Code / Codex, теки самих агентів і сховища Obsidian — одразу у «Мої файли»
    /// (якщо не вимкнено і людина їх не прибирала). Повертає додане. Конфіг агента, що не читається, — у журнал, не мовчки.
    /// </summary>
    public List<SourceSetting> AutoDiscoverSources(bool evenIfOff = false)
    {
        // Ізольований режим перевірок (SKHOVOK_HOME): справжні теки людини в тестове сховище не тягнемо.
        if (Environment.GetEnvironmentVariable("SKHOVOK_HOME") is { Length: > 0 }) return [];
        List<SourceSetting> Discover(AppSettings s)
        {
            bool wasOn = s.AutoDiscover.Enabled;
            if (evenIfOff) s.AutoDiscover.Enabled = true;   // «Знайти зараз» — людина попросила явно
            AgentDiscovery.Unreadable.Clear();
            var found = AgentDiscovery.AutoAdd(s,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            s.AutoDiscover.Enabled = wasOn;
            return found;
        }
        // Спершу — на копії, без замка: у звичайному бекапі нового немає і файл не переписується.
        var added = Discover(Settings.Clone());
        foreach (var u in AgentDiscovery.Unreadable) Log.Write("Автопошук: не вдалося прочитати " + u);
        if (added.Count == 0) return added;
        // Є нове — додаємо вже на свіжій версії під замком (там могло з'явитися щось від агента чи вікна).
        added = UpdateSettings(Discover);
        if (added.Count == 0) return added;
        Log.Write("Додано автоматично у «Мої файли»: " + string.Join("; ", added.Select(a => $"{a.Name} = {a.Path}")));
        return added;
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
        if (!taken) throw new BusyException($"Зараз уже йде інша операція зі сховищем (можливо, бекап за розкладом). «{what}» — пізніше.");
        try
        {
            Local.Sync(); // підозри на шифрувальник і дати, записані бекапом за розкладом, поки вікно було відкрите
            return action();
        }
        finally { _mutex.ReleaseMutex(); SaveOrigins(); }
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

    string Id => Repo.Config.RepoId;

    /// <summary>Непідтверджена підозра на шифрувальник для цього сховища (null — усе спокійно).</summary>
    public GuardAlert? ActiveGuard => Local.GuardAlerts.TryGetValue(Id, out var a) ? a : null;

    /// <summary>Висновок сторожа за останній бекап цієї сесії.</summary>
    public GuardReport? LastGuard { get; private set; }

    /// <summary>Людина переглянула зміни і підтвердила, що це її робота: чистка знову дозволена.</summary>
    public void AcknowledgeGuard()
    {
        if (Local.GuardAlerts.Remove(Id, out var a))
        {
            Local.Save();
            Log.Write($"Підозру на шифрувальник знято вручну (версія {a.Snapshot}: {a.Summary}).");
        }
    }

    /// <summary>Попередня версія ЦЬОГО ПК: з чужою порівнювати не можна — там інші теки, і сторож бачив би масову зміну.</summary>
    Snapshot? LoadLatestSnapshot(BackupProgress p)
    {
        try
        {
            var last = Origins.LatestOf(Repo, Origin.Here);
            return last is null ? null : Snapshot.Load(Repo, last);
        }
        catch (Exception ex) when (ex is IOException or Core.Crypto.TamperedException or InvalidDataException)
        {
            p.Info("Попередня версія не читається — порівняння змін пропущено: " + ex.Message);
            return null;
        }
    }

    public Snapshot Backup(BackupProgress p, CancellationToken ct, bool scheduled = false)
    {
        return Exclusive("Бекап", () =>
        {
            try
            {
                Repo.ReloadIndex(); // інший ПК міг дописати своє
                try
                {
                    foreach (var a in AutoDiscoverSources()) p.Info($"Додано автоматично: «{a.Name}» — {a.Path}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Автопошук — додаток до бекапу, не привід його зривати; але слід лишається в журналі й на екрані.
                    p.Info("Автопошук нових тек не вдався: " + ex.Message);
                    Log.Write("Автопошук: " + ex);
                }
                var previous = LoadLatestSnapshot(p);
                var cache = FileCache.Load(LocalState.CachePath(Id));
                var verify = scheduled && Settings.Schedule.VerifyHashes;
                var engine = new BackupEngine(Repo, cache, p) { VerifyHashes = verify };
                Snapshot snap;
                try { snap = engine.Run(Settings.Sources, Settings.Threads, ct); }
                catch (VaultChangedException ex)
                {
                    // Індекс уже перечитано; другий прохід довантажить лише те, що зникло.
                    p.Info(ex.Message + " Повторюю.");
                    Log.Write("Бекап: " + ex.Message + " Повторюю.");
                    snap = engine.Run(Settings.Sources, Settings.Threads, ct);
                }
                Local.LastBackupOkUtc[Local.RepoPath] = snap.TimeUtc; // знімок є — прострочки немає (помилки окремих файлів — у журналі)
                Local.Save();
                SettingsVault.Save(Repo, Settings, Origin.Here); // на новому ПК список тек підтягнеться сам
                try { CopyProgramToRepo(p); }
                catch (IOException ex) { p.Info("Не вдалося скопіювати програму в сховище: " + ex.Message); Log.Write("Копія програми: " + ex.Message); }
                Repo.Checksums.Flush(); // налаштування і копія програми — теж у SHA256SUMS
                var summary = $"знімок {snap.Name}: файлів {snap.FileCount:N0}, нових {Format.Bytes(snap.NewBytes)}, помилок {snap.Errors.Count}";
                if (engine.GitLinks.Count > 0)
                {
                    var linked = engine.GitLinks.Where(l => l.Linked).ToList();
                    summary += $"; проєктів лише посиланням на GitHub: {linked.Count} (не зберігалося {Format.Bytes(linked.Sum(l => l.SkippedBytes))})";
                    // Чому проєкт збережено цілком — у журнал: людина просила посилання і має бачити, де їх не вийшло.
                    foreach (var l in engine.GitLinks)
                        Log.Write(l.Linked ? $"   GitHub: «{l.Path}» — {l.Project.Link!.Url}, {l.Project.Link.HeadTitle}, комітів поза GitHub: {l.Project.Link.UnpublishedCommits}"
                                           : $"   GitHub: «{l.Path}» збережено цілком — {l.Project.Reason}");
                }
                if (verify) summary += $"; хеші звірено, змінено без зміни дати: {Interlocked.Read(ref p.SilentChanges):N0}";

                // Сторож: масова зміна файлів за один раз — тривога і заборона чистки до перевірки людиною.
                var guard = ChangeGuard.Evaluate(previous, snap, Settings.Guard, Settings.Sources, engine.GitLinks);
                LastGuard = guard;
                if (previous is not null) p.Info("Зміни: " + guard.Summary + ".");
                if (guard.Suspicious)
                {
                    Local.GuardAlerts[Id] = new GuardAlert
                    {
                        TimeUtc = snap.TimeUtc, Snapshot = snap.Name, Previous = previous!.Name, Summary = guard.Summary, Examples = guard.Examples.ToList(),
                    };
                    Local.Save();
                    p.Info("УВАГА: підозріло багато змін за один раз — можлива робота шифрувальника. Старі версії не видалятимуться, доки ви не перевірите файли.");
                    Log.Write("ПІДОЗРА НА ШИФРУВАЛЬНИК: " + guard.Summary);
                    foreach (var e in guard.Examples) Log.Write("   " + e);
                    summary += "; ПІДОЗРІЛО БАГАТО ЗМІН — чистку призупинено";
                }
                var ok = snap.IsComplete;
                if (scheduled)
                {
                    if (ActiveGuard is not null)
                        p.Info("Автоматичну чистку пропущено: є непідтверджена підозра на шифрувальник (дивіться «Головну»).");
                    else
                    {
                        // Раз на RepackDays — ще й перепаковка: інакше видалені версії майже не звільняють місця.
                        var repack = Settings.Schedule.RepackDue(Local.LastRepackUtc.TryGetValue(Id, out var lr) ? lr : null, DateTime.UtcNow);
                        var pr = new PruneEngine(Repo, p).Run(Settings.Retention, allowRepack: repack, ct: ct);
                        if (repack) MarkRepack();
                        p.Info($"Автоматична чистка: видалено знімків {pr.SnapshotsRemoved}, пакетів {pr.PacksRemoved}" +
                               (repack ? $", перепаковано {pr.PacksRepacked}, звільнено {Format.Bytes(pr.BytesFreed)}." : "."));
                    }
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
                if (Settings.Mirror.Enabled)
                {
                    try
                    {
                        var m = MirrorCore(p, ct);
                        summary += m is null ? "; друга копія: носій не під'єднано, пропущено" : $"; друга копія оновлена ({m.Copied:N0} файлів)";
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        p.Info("ПОМИЛКА другої копії: " + ex.Message);
                        summary += "; ДРУГА КОПІЯ НЕ ОНОВЛЕНА: " + ex.Message;
                        ok = false;
                    }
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
            Repo.ReloadIndex(); // чистка в іншому процесі чи на іншому ПК могла перепакувати блоки
            var r = new RestoreEngine(Repo, p).Run(snap, target, filter, mode, 0, ct);
            Remember("Відновлення", r.Ok, $"{snap.Name} → {target}: файлів {r.Files:N0}, пропущено {r.Skipped:N0}, помилок {r.Errors.Count}");
            return r;
        });

    // ── теки з інших ПК ──

    public ReceiveState ReceiveStatus(ReceiveItem i) => ReceiveState.Load(LocalState.ReceiveStatePath(Id, i), withFiles: false);

    /// <summary>Теки, отримання яких зупинив сторож і чекає на людину.</summary>
    public List<(ReceiveItem Item, ReceiveState State)> HeldReceives() =>
        Settings.Receive.Items.Where(i => i.Enabled).Select(i => (i, ReceiveStatus(i))).Where(x => x.Item2.Hold.Length > 0).ToList();

    /// <summary>Службові теки, у які не можна ні отримувати, ні додавати їх у бекап через агента.</summary>
    public static IEnumerable<string> ServiceFolders(LocalState local)
    {
        yield return LocalState.Dir;
        if (local.RepoPath.Length > 0 && !StorageLocation.IsDrive(local.RepoPath)) yield return local.RepoPath;
    }

    /// <summary>
    /// Забрати нове з тек інших ПК (див. <see cref="ReceiveEngine"/>). Збій однієї теки не заважає решті.
    /// За розкладом версія, яку вже отримано або зупинив сторож, пропускається — у списку її немає.
    /// </summary>
    /// <param name="allowMass">Теки, для яких людина дозволила масову заміну.</param>
    public List<ReceiveOutcome> Receive(BackupProgress p, CancellationToken ct, bool scheduled = false, IReadOnlyCollection<ReceiveItem>? allowMass = null) =>
        Exclusive("Отримання тек", () =>
        {
            p.Phase = "Шукаю нове з інших комп'ютерів";
            Repo.ReloadIndex();
            var done = new List<ReceiveOutcome>();
            foreach (var item in Settings.Receive.Items.Where(i => i.Enabled))
            {
                ct.ThrowIfCancellationRequested();
                var path = LocalState.ReceiveStatePath(Id, item);
                var what = $"Отримання «{item.Source}» з {item.Origin.Title} → {item.Path}";
                var state = ReceiveState.Load(path, Log.Write);
                bool touched = true;
                try
                {
                    var latest = Origins.LatestOf(Repo, item.Origin)
                        ?? throw new InvalidOperationException($"У сховищі немає копій комп'ютера {item.Origin.Title}.");
                    if (scheduled && (state.Snapshot == latest || state.HeldSnapshot == latest)) { touched = false; continue; }
                    var r = new ReceiveEngine(Repo, p).Run(Snapshot.Load(Repo, latest), item.Source, item.Path, state, Settings.Guard,
                        allowMass?.Contains(item) == true, ct);
                    (state.HeldSnapshot, state.Hold) = r.Hold is null ? ("", "") : (latest, r.Hold);
                    if (r.Ok) state.Snapshot = latest;
                    state.LastSummary = r.Hold is not null ? "зупинено: " + r.Hold
                        : $"нових {r.Created:N0}, оновлено {r.Updated:N0}" + (r.Beside > 0 ? $", поруч зі зміненими тут {r.Beside:N0}" : "") +
                          (r.Errors.Count > 0 ? $", не вдалося {r.Errors.Count:N0}" : "");
                    state.LastOk = r.Ok;
                    done.Add(new(item, r, null));
                    foreach (var e in r.Errors.Take(200)) Log.Write($"   помилка: {e.Path}: {e.Message}");
                }
                catch (OperationCanceledException) { (state.LastOk, state.LastSummary) = (false, "зупинено вами, продовжиться наступного разу"); throw; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or HttpRequestException
                                               or Core.Crypto.TamperedException or InvalidDataException)
                {
                    (state.LastOk, state.LastSummary) = (false, ex.Message);
                    done.Add(new(item, null, ex.Message));
                    p.Info("ПОМИЛКА: " + what + ": " + ex.Message);
                }
                finally
                {
                    if (touched)
                    {
                        state.LastUtc = DateTime.UtcNow;
                        state.Save(path); // і після зупинки: уже отримане не завантажується вдруге
                        Log.Write($"{what}: {(state.LastOk ? "OK" : "НЕ ВСЕ")} — {state.LastSummary}");
                    }
                }
            }
            if (done.All(d => d.Problem is null && d.Result!.Errors.Count == 0))
            {
                Local.LastReceiveUtc[Local.RepoPath] = DateTime.UtcNow;
                Local.Save();
            }
            return done;
        });

    public CheckResult Check(bool full, BackupProgress p, CancellationToken ct) =>
        Exclusive("Перевірка", () =>
        {
            Repo.ReloadIndex();
            var r = new CheckEngine(Repo, p).Run(full, ct);
            if (full) MarkFullCheck();
            Remember(full ? "Повна перевірка" : "Швидка перевірка", r.Ok,
                (full ? $"файлів усіх версій звірено за Купиною-512 {r.FilesVerified:N0}, " : "") +
                $"пакетів {r.Packs}" + (full ? $" (завантажень {r.PackDownloads})" : "") + $", блоків {r.Chunks:N0}" +
                (full ? $", зашифрованих файлів за SHA-256 {r.FilesHashed:N0}" : "") + $", проблем {r.Problems.Count}");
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
            if (ActiveGuard is { } g)
                throw new InvalidOperationException($"Чистку заборонено: є непідтверджена підозра на шифрувальник ({g.Summary}). " +
                    "Старі версії можуть бути єдиними неушкодженими. На «Головній» перегляньте зміни і, якщо вони ваші, зніміть тривогу.");
            var r = new PruneEngine(Repo, p).Run(Settings.Retention, ct: ct);
            MarkRepack();
            Remember("Чистка", true, $"видалено знімків {r.SnapshotsRemoved}, пакетів {r.PacksRemoved}, перепаковано {r.PacksRepacked}, звільнено {Format.Bytes(r.BytesFreed)}");
            return r;
        });

    void MarkRepack()
    {
        Local.LastRepackUtc[Id] = DateTime.UtcNow;
        Local.Save();
    }

    public DateTime? LastMirror => Local.LastMirrorUtc.TryGetValue(Id, out var t) ? t : null;

    /// <summary>Чи під'єднано носій другої копії (диск, флешка, мережева тека).</summary>
    public static bool MirrorReachable(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try { var root = Path.GetPathRoot(Path.GetFullPath(path)); return !string.IsNullOrEmpty(root) && Directory.Exists(root); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return false; }
    }

    /// <summary>Оновити другу копію. null — носій не під'єднано (не помилка: флешку могли вийняти).</summary>
    MirrorResult? MirrorCore(BackupProgress p, CancellationToken ct)
    {
        var path = Settings.Mirror.Path;
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("Не вказано теку для другої копії.");
        if (!MirrorReachable(path)) { p.Info($"Друга копія: носій {Path.GetPathRoot(path)} не під'єднано — пропущено."); return null; }
        var full = Path.GetFullPath(path).TrimEnd('\\');
        if (!StorageLocation.IsDrive(Local.RepoPath) && string.Equals(full, Path.GetFullPath(Local.RepoPath).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Друга копія не може лежати в тій самій теці, що й сховище.");
        // Поки є підозра на шифрувальник, із копії нічого не видаляємо.
        var r = RepoMirror.Sync(Repo.Checksums, new FolderStorage(full), p, allowDelete: ActiveGuard is null, ct);
        Local.LastMirrorUtc[Id] = DateTime.UtcNow;
        Local.Save();
        return r;
    }

    public MirrorResult? Mirror(BackupProgress p, CancellationToken ct) =>
        Exclusive("Друга копія", () =>
        {
            try
            {
                Repo.ReloadIndex();
                var r = MirrorCore(p, ct);
                Remember("Друга копія", r is not null, r is null
                    ? $"носій {Path.GetPathRoot(Settings.Mirror.Path)} не під'єднано"
                    : $"{Settings.Mirror.Path}: скопійовано {r.Copied:N0} файлів ({Format.Bytes(r.BytesCopied)}), видалено застарілих {r.Deleted:N0}");
                return r;
            }
            catch (OperationCanceledException) { Remember("Друга копія", false, "скасовано"); throw; }
            catch (Exception ex) { Remember("Друга копія", false, ex.Message); throw; }
        });

    public void Dispose()
    {
        Repo.Dispose();
        _mutex.Dispose();
    }
}
