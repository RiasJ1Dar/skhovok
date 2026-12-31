using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Skhovok.Core.Settings;

namespace Skhovok.App;

/// <summary>
/// Вихід з «пісочниці» чужої програми (див. <see cref="PrivateState"/>). Процес, якому Windows підміняє теку стану,
/// просить Провідник запустити Сховок зовні й передає йому свої stdin/stdout — для Claude це той самий MCP-сервер, але
/// він працює зі справжніми налаштуваннями, тими самими, що вікно і бекап за розкладом.
/// Штатний спосіб (PROCESS_CREATION_DESKTOP_APP_BREAKAWAY) тут не діє: перевірено 31.12.2026 — процеси Claude Code вже без
/// ознаки пакета (GetCurrentPackageFamilyName каже «немає»), а підміна файлів лишається.
/// </summary>
static class PackageEscape
{
    /// <summary>Другий запуск, уже зовні: <c>--outside &lt;канали|-&gt; &lt;кодова сторінка&gt; [SKHOVOK_X=…] -- аргументи</c>.</summary>
    const string Outside = "--outside";
    static readonly string[] Forwarded = ["SKHOVOK_HOME", "SKHOVOK_UPDATE_BASE"]; // Провідник наших змінних середовища не передає
    static StdioBridge.Client? _bridge;
    static bool _outside;
    static string _failure = "";

    static readonly Lazy<string?> HostPackage = new(Detect);
    /// <summary>Пакет, у приватну копію якого потрапляє стан; null — стан справжній.</summary>
    public static string? Host => HostPackage.Value;

    /// <summary>Чому зміненому тут не можна вірити; null — усе гаразд.</summary>
    public static string? Warning => Host is not { } h ? null :
        $"Сховок запущено всередині застосунку «{h}», і Windows дає йому окрему, приватну копію налаштувань: " +
        "вікно Сховка і бекап за розкладом змін звідси не побачать." + (_failure.Length > 0 ? $" Запуститися зовні не вдалося: {_failure}" : "");

    /// <summary>Потоки першого процесу, якщо цей запущено зовні; null — звичайний запуск.</summary>
    public static (Stream In, Stream Out)? Streams => _bridge is { } b ? (b.In, b.Out) : null;

    /// <summary>
    /// Виконати <paramref name="args"/> зовні з тими самими потоками. Повертає код виходу;
    /// null — не треба, або не вдалося (тоді є <see cref="Warning"/>).
    /// </summary>
    public static int? Run(string[] args)
    {
        if (_outside || Host is null) return null;
        try
        {
            var code = StdioBridge.Serve(name => Launch(name, args), Console.OpenStandardInput(), Console.OpenStandardOutput(),
                Console.OpenStandardError(), TimeSpan.FromSeconds(20));
            if (code is null) _failure = "запущений Провідником Сховок не відповів за 20 с.";
            return code;
        }
        catch (Exception ex) when (IsLaunchFailure(ex)) { _failure = ex.Message; return null; }
    }

    /// <summary>Відкрити вікно зовні, не чекаючи на нього. false — не треба або не вдалося.</summary>
    public static bool RunWindow(string[] args)
    {
        if (_outside || Host is null) return false;
        try { Launch("-", args); return true; }
        catch (Exception ex) when (IsLaunchFailure(ex)) { _failure = ex.Message; return false; }
    }

    static bool IsLaunchFailure(Exception ex) =>
        ex is COMException or InvalidOperationException or IOException or UnauthorizedAccessException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    /// <summary>
    /// Початок запуску зовні: змінні середовища, канали замість консолі. Повертає справжні аргументи; <paramref name="args"/>
    /// без позначки — як є. Викликати до першого звернення до <see cref="LocalState"/>.
    /// </summary>
    public static string[] Enter(string[] args)
    {
        int end = Array.IndexOf(args, "--");
        if (args.Length < 4 || args[0] != Outside || end < 3) return args;
        _outside = true;
        foreach (var kv in args[3..end])
            if (kv.Split('=', 2) is [var k, var v] && Forwarded.Contains(k)) Environment.SetEnvironmentVariable(k, v);
        if (args[1] != "-")
        {
            try
            {
                _bridge = new StdioBridge.Client(args[1], TimeSpan.FromSeconds(10), () =>
                {
                    // Хост зупинив перший процес. MCP-сервер завершується сам (кінець stdin); решта — як при закритій консолі.
                    Thread.Sleep(3000);
                    Environment.Exit(1);
                });
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                Log.Write("Запуск зовні: перший процес не відповідає — " + ex.Message);
                Environment.Exit(1);
            }
            var cp = int.Parse(args[2], CultureInfo.InvariantCulture);
            var enc = cp is 0 or 65001 ? // 0 — консолі немає: .NET тоді теж пише UTF-8
 new UTF8Encoding(false) : CodePagesEncodingProvider.Instance.GetEncoding(cp) ?? Encoding.GetEncoding(cp);
            Console.SetIn(new StreamReader(_bridge.In, enc));
            Console.SetOut(new StreamWriter(_bridge.Out, enc) { AutoFlush = true });
            Console.SetError(new StreamWriter(_bridge.Err, enc) { AutoFlush = true });
        }
        return args[(end + 1)..];
    }

    /// <summary>Передати код виходу першому процесу (якщо він є).</summary>
    public static int Leave(int code) { _bridge?.Finish(code); return code; }

    static void Launch(string pipes, string[] args)
    {
        var line = new List<string> { Outside, pipes, Console.OutputEncoding.CodePage.ToString(CultureInfo.InvariantCulture) };
        line.AddRange(Forwarded.Where(v => Environment.GetEnvironmentVariable(v) is { Length: > 0 }).Select(v => v + "=" + Environment.GetEnvironmentVariable(v)));
        line.Add("--");
        line.AddRange(args);

        // Робочий стіл Провідника → його Shell.Application: ShellExecute виконує вже сам Провідник, поза пакетом.
        var type = Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39")) // ShellWindows
            ?? throw new InvalidOperationException("Windows не дає доступу до Провідника.");
        dynamic windows = Activator.CreateInstance(type) ?? throw new InvalidOperationException("Windows не дає доступу до Провідника.");
        object desktop = 0;
        int hwnd = 0;
        dynamic? view = windows.FindWindowSW(ref desktop, ref desktop, 8 /* SWC_DESKTOP */, ref hwnd, 1 /* SWFO_NEEDDISPATCH */);
        if (view is null) throw new InvalidOperationException("Провідник Windows не запущено.");
        view.Document.Application.ShellExecute(Environment.ProcessPath!, StdioBridge.CommandLine(line), Environment.CurrentDirectory, "open", 1);
    }

    /// <summary>Куди насправді пише Windows: пробний файл поруч зі станом (зникає одразу) і його справжній шлях.</summary>
    static string? Detect()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!LocalState.Dir.StartsWith(local, StringComparison.OrdinalIgnoreCase)) return null; // підмінюється лише AppData
        var dir = LocalState.Dir;
        while (!Directory.Exists(dir)) dir = Path.GetDirectoryName(dir)!;
        try
        {
            using var f = new FileStream(Path.Combine(dir, $".skhovok-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            var path = new char[2048];
            var n = GetFinalPathNameByHandleW(f.SafeFileHandle, path, (uint)path.Length, 0);
            if (n > 0 && n < path.Length) return PrivateState.PackageOf(new string(path, 0, (int)n));
            Log.Write($"Не вдалося дізнатися справжній шлях теки стану (помилка {Marshal.GetLastWin32Error()}).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Write("Не вдалося перевірити теку стану: " + ex.Message); }
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length, uint flags);

    /// <summary>
    /// Що додали в приватні копії старі версії — у справжній список. Самі копії не чіпаються (там є й вхід у Google).
    /// Повертає повідомлення для людини або null.
    /// </summary>
    public static string? AdoptPrivateCopies()
    {
        if (Host is not null) return null; // ми самі в копії — справжнього списку звідси не видно
        var all = new List<string>();
        try
        {
            foreach (var (package, dir) in PrivateState.Copies(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LocalState.Dir))
            {
                if (LocalState.LoadSettings() is not { } now) return null; // справжніх налаштувань ще немає — додавати нікуди
                try
                {
                    var state = Path.Combine(dir, "local.json");
                    // Свого local.json у копії немає — програма звідти читала справжній: сховище те саме.
                    var here = LocalState.Load().RepoPath;
                    var repo = File.Exists(state) ? JsonSerializer.Deserialize<LocalState>(File.ReadAllBytes(state))?.RepoPath : here;
                    if (!string.Equals(repo, here, StringComparison.OrdinalIgnoreCase)) continue; // інше сховище — інший список
                    var copy = AppSettings.Parse(File.ReadAllBytes(Path.Combine(dir, "settings.json")));
                    if (PrivateState.Adopt(now, copy).Count == 0) continue;
                    var added = LocalState.EditSettings(s => PrivateState.Adopt(s, copy)).Result;
                    if (added.Count == 0) continue;
                    var names = string.Join(", ", added.Select(a => $"«{a.Name}» = {a.Path}"));
                    Log.Write($"Перенесено в «Мої файли» з приватної копії застосунку «{package}»: {names}.");
                    all.Add(names);
                }
                catch (JsonException ex) { Log.Write($"Приватна копія налаштувань у «{package}» пошкоджена, пропущено: {ex.Message}"); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { Log.Write("Приватні копії налаштувань не перевірено: " + ex.Message); }
        return all.Count == 0 ? null : "Перенесено в «Мої файли» те, що раніше потрапило лише в приватну копію: " + string.Join(", ", all) + ".";
    }
}
