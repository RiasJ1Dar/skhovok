using System.Diagnostics;
using Microsoft.Win32;
using Skhovok.Core.Update;

namespace Skhovok.App;

/// <summary>
/// Оновлення програми через канал ota-sign (див. Core/Update). Тут — те, що залежить від Windows і процесу:
/// де лежить програма, чи можна туди писати, перезапуск із підтвердженням і відкат.
/// </summary>
internal static class UpdateFlow
{
    /// <summary>Тека програми і ім'я її exe — звідки запущено цей процес.</summary>
    public static string InstallDir => Path.GetDirectoryName(Environment.ProcessPath)!;
    static string ExePath => Environment.ProcessPath!;

    public static Version Current => Updater.ParseVersion(AppInfo.Version) ?? new Version(0, 0, 0);

    static string UpdatesDir => Path.Combine(LocalState.Dir, "updates");
    static string StageDir(Version v) => Path.Combine(UpdatesDir, v.ToString(3));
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

    /// <summary>Чому оновитись самій не вийде (і що зробити людині), або null — можна.</summary>
    public static string? Obstacle()
    {
        var me = Environment.ProcessId;
        var others = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExePath)).Where(p => p.Id != me).ToList();
        foreach (var p in others) p.Dispose();
        if (others.Count > 0)
            return "Зараз працює ще один Сховок (бекап за розкладом або друге вікно). Дочекайтесь, поки він завершиться, і спробуйте знову.";
        try
        {
            var probe = Path.Combine(InstallDir, ".skhovok-write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Сховок встановлено для всіх користувачів (у Program Files), і без прав адміністратора програма не може себе оновити. " +
                   "Завантажте інсталятор нової версії зі сторінки релізу — або перевстановіть «лише для мене», тоді оновлення ставитимуться самі.";
        }
        return null;
    }

    /// <summary>Завантажити й перевірити файли нової версії. Прогрес — у байтах.</summary>
    public static void Stage(UpdateOffer offer, Action<long, long>? progress, CancellationToken ct)
    {
        using var u = new Updater(Channel);
        u.StageAsync(offer, StageDir(offer.Version), progress, ct).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Підмінити файли і запустити нову версію з <paramref name="args"/>. Нова мусить за хвилину підтвердити запуск
    /// (іменована подія); інакше її зупинено, старі файли повернуто, і кидається виняток. Після успіху — виходити.
    /// </summary>
    public static void SwapAndRestart(UpdateOffer offer, IEnumerable<string> args)
    {
        if (Obstacle() is { } why) throw new InvalidOperationException(why);
        var swapped = UpdateSwap.Apply(StageDir(offer.Version), InstallDir, offer.ToFetch);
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
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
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
            FixUninstallEntry();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write("Прибирання після оновлення: " + ex.Message);
        }
    }

    /// <summary>Inno Setup записав версію інсталятора; після оновлення без нього вона застаріла б у списку програм.</summary>
    static void FixUninstallEntry()
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{6F1B2D4E-9C3A-4E7B-8A51-2D0C7E9F4B13}_is1", writable: true);
        if (k?.GetValue("InstallLocation") is not string loc) return;
        if (!string.Equals(Path.GetFullPath(loc).TrimEnd('\\'), InstallDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
        var v = Current.ToString(3);
        if (k.GetValue("DisplayVersion") as string == v) return;
        k.SetValue("DisplayVersion", v);
        k.SetValue("DisplayName", "Сховок " + v);
        Log.Write($"У списку програм Windows версію оновлено до {v}.");
    }
}
