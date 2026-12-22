using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Skhovok.Core.Update;

namespace Skhovok.App;

/// <summary>
/// Оновлення програми через канал ota-sign (див. Core/Update). Тут — те, що залежить від Windows і процесу:
/// де лежить програма, чи можна туди писати, перезапуск із підтвердженням і відкат.
///
/// Два шляхи:
/// <list type="bullet">
/// <item>тека програми дає писати (встановлення «лише для мене») — підміна цим самим процесом, нова версія
/// мусить за хвилину підтвердити запуск, інакше відкат;</item>
/// <item>Program Files — підміну робить встановлений exe з правами адміністратора (UAC): він сам наново перевіряє
/// підпис маніфесту вшитим ключем і що версія новіша, копіює з хешуванням на льоту, пробно запускає нову версію
/// (<c>--self-check</c>) і відкочує, якщо та не стартує. Звичайному процесу він не вірить ні в чому.</item>
/// </list>
/// </summary>
internal static class UpdateFlow
{
    /// <summary>Тека програми і ім'я її exe — звідки запущено цей процес.</summary>
    public static string InstallDir => Path.GetDirectoryName(Environment.ProcessPath)!;
    static string ExePath => Environment.ProcessPath!;

    public static Version Current => Updater.ParseVersion(AppInfo.Version) ?? new Version(0, 0, 0);

    static string UpdatesDir => Path.Combine(LocalState.Dir, "updates");
    /// <summary>Тека завантаження версії: manifest.json, manifest.sig і files\ з новими файлами.</summary>
    static string StageDir(Version v) => Path.Combine(UpdatesDir, v.ToString(3));
    static string FilesDir(string stageDir) => Path.Combine(stageDir, "files");
    static string CleanupList => Path.Combine(UpdatesDir, "cleanup.txt");

    /// <summary>
    /// Канал: релізи GitHub. SKHOVOK_UPDATE_BASE — інша адреса з тим самим вмістом (перевірки на цьому ПК).
    /// Ключ перевірки підпису при цьому той самий, вшитий: підмінити оновлення змінною середовища не вийде.
    /// </summary>
    static UpdateChannel Channel =>
        Environment.GetEnvironmentVariable("SKHOVOK_UPDATE_BASE") is { Length: > 0 } b ? UpdateChannel.Flat(new Uri(b)) : UpdateChannel.Default;

    /// <summary>Чи перевіряти самій: у режимі знімків GUI (SKHOVOK_HOME) — лише з явною тестовою адресою.</summary>
    public static bool AutoCheckAllowed =>
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SKHOVOK_HOME")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SKHOVOK_UPDATE_BASE"));

    public static UpdateOffer? Check()
    {
        using var u = new Updater(Channel);
        return u.CheckAsync(Current, InstallDir).GetAwaiter().GetResult();
    }

    /// <summary>Одночасно — лише одне оновлення на ПК (друге вікно чи командний рядок).</summary>
    static readonly Mutex UpdateLock = new(false, @"Local\Skhovok-update");

    /// <summary>Чи може цей процес писати в теку програми (ні — Program Files, потрібен UAC).</summary>
    public static bool CanWriteInstallDir()
    {
        try
        {
            var probe = Path.Combine(InstallDir, ".skhovok-write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Чому оновитись зараз не вийде, або null — можна.</summary>
    public static string? Obstacle()
    {
        bool free;
        try { free = UpdateLock.WaitOne(0); }
        catch (AbandonedMutexException) { free = true; }
        if (!free) return "Оновлення вже йде (в іншому вікні Сховка чи з командного рядка).";
        UpdateLock.ReleaseMutex();
        return null;
    }

    /// <summary>Завантажити й перевірити файли нової версії, поруч — підписаний маніфест. Прогрес — у байтах.</summary>
    public static void Stage(UpdateOffer offer, Action<long, long>? progress, CancellationToken ct)
    {
        var dir = StageDir(offer.Version);
        using var u = new Updater(Channel);
        u.StageAsync(offer, FilesDir(dir), progress, ct).GetAwaiter().GetResult();
        File.WriteAllBytes(Path.Combine(dir, "manifest.json"), offer.ManifestBody);
        File.WriteAllText(Path.Combine(dir, "manifest.sig"), offer.Signature);
    }

    /// <summary>
    /// Підмінити файли і запустити нову версію з <paramref name="args"/>. Помилка — виняток, а старі файли на місці.
    /// Після успіху — виходити: нова версія вже працює.
    /// </summary>
    public static void SwapAndRestart(UpdateOffer offer, IEnumerable<string> args)
    {
        bool taken;
        try { taken = UpdateLock.WaitOne(0); }
        catch (AbandonedMutexException) { taken = true; }
        if (!taken) throw new InvalidOperationException("Оновлення вже йде (в іншому вікні Сховка чи з командного рядка).");
        try
        {
            if (CanWriteInstallDir()) SwapHere(offer, args);
            else SwapElevated(offer, args);
        }
        finally { UpdateLock.ReleaseMutex(); }
    }

    /// <summary>
    /// Завантажити в пам'ять усі збірки програми ДО підміни exe. Програма — один файл, і .NET читає збірки з нього
    /// за шляхом, коли вони вперше знадобляться. Після підміни за цим шляхом уже інший exe — і перше ж звернення до
    /// ще не завантаженої збірки падало з FileNotFoundException (0.6.0–0.6.2: System.Diagnostics.Process під час
    /// пробного запуску — оновлення лягало на диск, а людина бачила «не вдалося»).
    /// </summary>
    internal static int PreloadAssemblies()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<System.Reflection.Assembly>(AppDomain.CurrentDomain.GetAssemblies());
        while (queue.Count > 0)
            foreach (var name in queue.Dequeue().GetReferencedAssemblies())
            {
                if (name.Name is null || !seen.Add(name.Name)) continue;
                try { queue.Enqueue(System.Reflection.Assembly.Load(name)); }
                // Посилання, якого немає в збірці програми (обрізане або необов'язкове), — ним ніхто й не скористається.
                catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException) { }
            }
        return seen.Count;
    }

    static void SwapHere(UpdateOffer offer, IEnumerable<string> args)
    {
        PreloadAssemblies();
        var swapped = UpdateSwap.Apply(FilesDir(StageDir(offer.Version)), InstallDir, offer.ToFetch);
        // Список .old — ДО запуску: нова версія прибирає їх одразу, як стара завершиться.
        Directory.CreateDirectory(UpdatesDir);
        File.WriteAllLines(CleanupList, UpdateSwap.OldFiles(swapped));
        var token = Guid.NewGuid().ToString("N");
        using var started = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(token));
        Process? p = null;
        string? problem = null;
        try
        {
            var psi = new ProcessStartInfo(ExePath) { UseShellExecute = false, WorkingDirectory = InstallDir };
            psi.ArgumentList.Add("--after-update");
            psi.ArgumentList.Add(token);
            foreach (var a in args) psi.ArgumentList.Add(a);
            p = Process.Start(psi) ?? throw new InvalidOperationException("Windows не запустив нову версію.");
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (!started.WaitOne(250))
            {
                if (p.HasExited) { problem = $"нова версія завершилась одразу (код {p.ExitCode})"; break; }
                if (DateTime.UtcNow > deadline) { problem = "нова версія за хвилину не підтвердила запуск"; break; }
            }
        }
        catch (Exception ex) // будь-який збій після підміни — привід повернути старі файли, а не лишити півоновлення
        {
            problem = "нова версія не запускається: " + ex.Message;
        }
        if (problem is not null)
        {
            try { if (p is { HasExited: false }) { p.Kill(); p.WaitForExit(5000); } }
            catch (InvalidOperationException) { /* уже завершилась — саме це й потрібно */ }
            p?.Dispose();
            File.Delete(CleanupList);
            UpdateSwap.Rollback(swapped);
            Log.Write($"Оновлення до {offer.Version.ToString(3)} відкочено: {problem}.");
            throw new InvalidOperationException($"Оновлення до {offer.Version.ToString(3)} не вдалося — {problem}. Повернуто версію {Current.ToString(3)}.");
        }
        p?.Dispose();
        Log.Write($"Оновлено {Current.ToString(3)} → {offer.Version.ToString(3)}: файлів {offer.ToFetch.Count}; нова версія підтвердила запуск.");
    }

    // Коди процесу з правами адміністратора (update --apply-elevated).
    const int ElevatedOk = 0, ElevatedFailed = 2, ElevatedBadSignature = 3, ElevatedNotNewer = 4, ElevatedRolledBack = 5, ElevatedBroken = 6;

    static void SwapElevated(UpdateOffer offer, IEnumerable<string> args)
    {
        var stage = StageDir(offer.Version);
        // Лапки навколо шляху: у ньому кирилиця й пробіли; лапок і кінцевого «\» у ньому не буває.
        var psi = new ProcessStartInfo(ExePath, $"update --apply-elevated \"{stage}\"")
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = InstallDir,
        };
        int code;
        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Windows не запустив оновлення з правами адміністратора.");
            p.WaitForExit();
            code = p.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED: у вікні UAC натиснули «Ні»
        {
            throw new OperationCanceledException("Оновлення скасовано: без дозволу адміністратора програму в Program Files не оновити.");
        }
        var v = offer.Version.ToString(3);
        if (code != ElevatedOk)
            throw new InvalidOperationException(code switch
            {
                ElevatedBadSignature => $"Оновлення до {v} відхилено: підпис не збігся з ключем Сховка. Нічого не змінено.",
                ElevatedNotNewer => $"Оновлення до {v} відхилено: версія не новіша за встановлену. Нічого не змінено.",
                ElevatedRolledBack => $"Оновлення до {v} не вдалося — нова версія не запустилась, повернуто {Current.ToString(3)}. Подробиці — у журналі.",
                ElevatedFailed => $"Оновлення до {v} не вдалося; лишилась версія {Current.ToString(3)}. Подробиці — у журналі.",
                ElevatedBroken => $"Оновлення до {v} обірвалось, і повернути старі файли не вдалося. Встановіть Сховок інсталятором з {offer.Page} — " +
                                  "налаштування й копії це не зачепить.",
                _ => $"Оновлення до {v} не завершилось (код {code}). Закрийте і знову відкрийте Сховок: версію видно в заголовку вікна. " +
                     "Подробиці — у журналі.",
            });
        var start = new ProcessStartInfo(ExePath) { UseShellExecute = false, WorkingDirectory = InstallDir };
        foreach (var a in args) start.ArgumentList.Add(a);
        Process.Start(start)?.Dispose();
        Log.Write($"Оновлено {Current.ToString(3)} → {v} (Program Files, з дозволом адміністратора): файлів {offer.ToFetch.Count}.");
    }

    /// <summary>
    /// <c>update --apply-elevated &lt;тека&gt;</c> — запускається з правами адміністратора тим exe, що вже лежить у Program Files.
    /// Тека завантаження належить звичайному користувачу, тож тут перевіряється все наново: підпис вшитим ключем,
    /// що версія новіша за мою (стару підписану версію підсунути не вийде), хеш кожного файлу — під час копіювання.
    /// </summary>
    public static int ApplyElevated(string stageDir)
    {
        try
        {
            stageDir = Path.GetFullPath(stageDir);
            var body = File.ReadAllBytes(Path.Combine(stageDir, "manifest.json"));
            var sig = File.ReadAllText(Path.Combine(stageDir, "manifest.sig")).Trim();
            if (!Updater.VerifyManifest(body, sig, Updater.ReleaseKey))
            {
                Log.Write($"Оновлення (адміністратор): підпис маніфесту в {stageDir} не збігся з ключем — нічого не змінено.");
                return ElevatedBadSignature;
            }
            var m = Updater.ParseManifest(body);
            if (!Updater.IsNewer(m.ParsedVersion, Current))
            {
                Log.Write($"Оновлення (адміністратор): {m.Version} не новіша за {Current.ToString(3)} — нічого не змінено.");
                return ElevatedNotNewer;
            }
            PreloadAssemblies();
            var swapped = UpdateSwap.Apply(FilesDir(stageDir), InstallDir, Updater.Differing(m, InstallDir));
            if (SelfCheck(m.ParsedVersion) is { } problem)
            {
                UpdateSwap.Rollback(swapped);
                Log.Write($"Оновлення до {m.Version} відкочено: {problem}.");
                return ElevatedRolledBack;
            }
            // Нова версія вже на місці і працює: збій прибирання — у журнал, а не «оновлення не вдалося».
            try
            {
                // .old зайнятий процесом, що попросив оновлення (він ще працює зі старого образу), — прибрати при перезавантаженні.
                foreach (var busy in UpdateSwap.CleanupOld(UpdateSwap.OldFiles(swapped)))
                    if (!MoveFileEx(busy, null, MoveFileDelayUntilReboot))
                        Log.Write($"Не вдалося призначити видалення {busy} після перезавантаження (код {Marshal.GetLastWin32Error()}).");
                FixUninstallEntry(Registry.LocalMachine, m.ParsedVersion);
            }
            catch (Exception ex) { Log.Write("Оновлення (адміністратор): прибирання — " + ex); }
            Log.Write($"Оновлення (адміністратор): {Current.ToString(3)} → {m.Version}, файлів {swapped.Count}; нова версія пройшла пробний запуск.");
            return ElevatedOk;
        }
        catch (AggregateException ex) // UpdateSwap.Rollback: старі файли повернуто не всі
        {
            Log.Write("Оновлення (адміністратор): " + ex);
            return ElevatedBroken;
        }
        catch (Exception ex) // до підміни або з уже поверненими файлами: Apply сам відкочує своє
        {
            Log.Write("Оновлення (адміністратор): " + ex);
            return ElevatedFailed;
        }
    }

    /// <summary>Пробний запуск щойно покладеного exe: має стартувати й назвати очікувану версію. null — гаразд.</summary>
    static string? SelfCheck(Version expected)
    {
        try
        {
            var psi = new ProcessStartInfo(ExePath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            psi.ArgumentList.Add("--self-check");
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Windows не запустив нову версію.");
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(60_000))
            {
                p.Kill();
                return "нова версія за хвилину не відповіла на пробний запуск";
            }
            if (p.ExitCode != 0) return $"нова версія завершилась з кодом {p.ExitCode}";
            var said = output.GetAwaiter().GetResult().Trim();
            return Updater.ParseVersion(said) == expected ? null : $"нова версія назвалась «{said}» замість {expected.ToString(3)}";
        }
        catch (Exception ex) // зокрема FileNotFoundException від .NET: пробний запуск не вдався — отже, відкат
        {
            return "нова версія не запускається: " + ex.Message;
        }
    }

    const int MoveFileDelayUntilReboot = 4;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool MoveFileEx(string existing, string? newName, int flags);

    static string EventName(string token) => @"Local\Skhovok-updated-" + token;

    /// <summary>Нова версія: «я запустилась» — старій, яка чекає, щоб завершитись.</summary>
    public static void SignalStarted(string token)
    {
        if (token.Length != 32 || !token.All(Uri.IsHexDigit)) return;
        if (EventWaitHandle.TryOpenExisting(EventName(token), out var ev))
            using (ev) ev.Set();
        else
            Log.Write("Запущено з --after-update, але старої версії, що чекає, уже немає.");
    }

    /// <summary>
    /// Після запуску: прибрати .old від минулого оновлення (старий процес міг ще не завершитись — кілька спроб),
    /// теку завантаження і поправити версію в «Програмах і компонентах» для встановлення «лише для мене».
    /// </summary>
    public static void AfterStart()
    {
        try
        {
            if (File.Exists(CleanupList))
            {
                var left = File.ReadAllLines(CleanupList).Where(l => l.Length > 0).Distinct().ToList();
                for (int i = 0; i < 20 && left.Count > 0; i++)
                {
                    left = UpdateSwap.CleanupOld(left).ToList();
                    if (left.Count > 0) Thread.Sleep(500);
                }
                if (left.Count > 0) File.WriteAllLines(CleanupList, left);
                else File.Delete(CleanupList);
            }
            if (Directory.Exists(UpdatesDir))
                foreach (var d in Directory.EnumerateDirectories(UpdatesDir))
                    if (Updater.ParseVersion(Path.GetFileName(d)) is { } v && !Updater.IsNewer(v, Current))
                        Directory.Delete(d, recursive: true);
            FixUninstallEntry(Registry.CurrentUser, Current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write("Прибирання після оновлення: " + ex.Message);
        }
    }

    /// <summary>
    /// Inno Setup записав версію інсталятора; після оновлення без нього вона застаріла б у списку програм.
    /// HKCU — встановлення «лише для мене», HKLM — для всіх (пише лише процес з правами адміністратора).
    /// </summary>
    static void FixUninstallEntry(RegistryKey root, Version version)
    {
        using var k = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{6F1B2D4E-9C3A-4E7B-8A51-2D0C7E9F4B13}_is1", writable: true);
        if (k?.GetValue("InstallLocation") is not string loc) return;
        if (!string.Equals(Path.GetFullPath(loc).TrimEnd('\\'), InstallDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
        var v = version.ToString(3);
        if (k.GetValue("DisplayVersion") as string == v) return;
        k.SetValue("DisplayVersion", v);
        k.SetValue("DisplayName", "Сховок " + v);
        Log.Write($"У списку програм Windows версію оновлено до {v}.");
    }
}
