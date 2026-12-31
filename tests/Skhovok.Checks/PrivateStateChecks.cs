using System.Runtime.InteropServices;
using System.Text;
using Skhovok.Core.Settings;

namespace Skhovok.Checks;

/// <summary>Сховок, запущений із застосунку-пакета (Claude): приватна копія налаштувань і робота через канали.</summary>
public static class PrivateStateChecks
{
    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Приватна копія: розпізнається за справжнім шляхом", Detects);
        yield return ("Приватна копія: додане лише в ній не губиться, прибране людиною не повертається", Adopts);
        yield return ("Приватна копія: шукається в усіх пакетах для тієї самої теки стану", Finds);
        yield return ("Запуск зовні: stdin, stdout, stderr і код виходу доходять без змін", Bridge);
        yield return ("Запуск зовні: зникнення одного боку завершує другий", BridgeBreaks);
        yield return ("Запуск зовні: ніхто не під'єднався — відмова, а не вічне чекання", BridgeTimeout);
        yield return ("Запуск зовні: аргументи з пробілами, лапками і рисками", Arguments);
    }

    static void Detects()
    {
        Assert.Equal("Claude_abc", PrivateState.PackageOf(@"\\?\C:\Users\Олена\AppData\Local\Packages\Claude_abc\LocalCache\Local\Skhovok\x.tmp") ?? "", "копія пакета");
        Assert.True(PrivateState.PackageOf(@"\\?\C:\Users\Олена\AppData\Local\Skhovok\x.tmp") is null, "звичайна тека — справжня");
        Assert.True(PrivateState.PackageOf(@"D:\Packages\Проєкт\x.tmp") is null, "сама назва Packages — ще не пакет");
    }

    static void InTemp(Action<string> body)
    {
        var dir = Path.Combine(Path.GetTempPath(), "skhovok-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { body(dir); }
        finally { Directory.Delete(dir, true); }
    }

    static void Adopts() => InTemp(root =>
    {
        string Dir(string n) => Directory.CreateDirectory(Path.Combine(root, n)).FullName;
        SourceSetting S(string name, string path, bool on = true) => new() { Name = name, Path = path, Enabled = on, Profile = SourceProfile.Code, ExtraExcludes = ["*.log"] };
        string both = Dir("спільна"), onlyCopy = Dir("нова"), removed = Dir("прибрана"), clash = Dir("інша"), onlyReal = Dir("справжня");

        var real = new AppSettings { Sources = [S("Спільна", both), S("Ключі", onlyReal)] };
        real.AutoDiscover.Ignored.Add(removed);
        var copy = new AppSettings
        {
            Sources = [S("Стара назва", both.ToUpperInvariant() + Path.DirectorySeparatorChar), S("Нова", onlyCopy, on: false), S("Прибрана", removed),
                       S("Ключі", clash), S("Диск", Path.Combine(root, "немає"))],
        };

        var added = PrivateState.Adopt(real, copy);
        Assert.Equal("Нова, Ключі (2)", string.Join(", ", added.Select(a => a.Name)), "додано лише те, чого бракувало; назви унікальні");
        Assert.Equal("Спільна, Ключі, Нова, Ключі (2)", string.Join(", ", real.Sources.Select(a => a.Name)), "наявне не змінено і не прибрано");
        Assert.True(added[0] is { Enabled: false, Profile: SourceProfile.Code } && added[0].ExtraExcludes.SequenceEqual(["*.log"]), "профіль, винятки й вимкненість збережено");
        Assert.Equal(0, PrivateState.Adopt(real, copy).Count, "повторно нічого не додається");
        Directory.CreateDirectory(Path.Combine(root, "немає"));
        Assert.Equal("Диск", PrivateState.Adopt(real, copy).Single().Name, "диск під'єднали — джерело додалось");
    });

    static void Finds() => InTemp(root =>
    {
        void Put(string package, string file)
        {
            var d = Directory.CreateDirectory(Path.Combine(root, "Packages", package, "LocalCache", "Local", "Skhovok")).FullName;
            File.WriteAllText(Path.Combine(d, file), "{}");
        }
        var state = Path.Combine(root, "Skhovok");
        Assert.Equal(0, PrivateState.Copies(root, state).Count, "пакетів немає");
        Put("Claude_abc", "settings.json");
        Put("Other_xyz", "local.json");
        var found = PrivateState.Copies(root, state);
        Assert.Equal("Claude_abc", found.Single().Package, "лише пакет, де є налаштування");
        Assert.Equal(0, PrivateState.Copies(root, Path.Combine(Path.GetTempPath(), "інша-тека")).Count, "тека поза AppData не підмінюється");
    });

    static void Bridge()
    {
        var big = new byte[300_000];
        new Random(7).NextBytes(big);
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        var code = StdioBridge.Serve(name => Start(() =>
        {
            var c = new StdioBridge.Client(name, TimeSpan.FromSeconds(10), () => { });
            c.In.CopyTo(c.Out); // до кінця stdin
            c.Err.Write("помилка"u8);
            c.Finish(-7);
        }), new MemoryStream(big), stdout, stderr, TimeSpan.FromSeconds(10));
        Assert.Equal(-7, code ?? 0, "код виходу");
        Assert.True(stdout.ToArray().AsSpan().SequenceEqual(big), "stdin → stdout байт у байт");
        Assert.Equal("помилка", Encoding.UTF8.GetString(stderr.ToArray()), "stderr");
    }

    static void BridgeBreaks()
    {
        // Зовнішній процес зник, не передавши коду.
        var code = StdioBridge.Serve(name => Start(() =>
        {
            var pipes = new[] { "-in", "-out", "-err", "-ctl" }.Select(x => new System.IO.Pipes.NamedPipeClientStream(".", name + x,
                x == "-in" ? System.IO.Pipes.PipeDirection.In : x == "-ctl" ? System.IO.Pipes.PipeDirection.InOut : System.IO.Pipes.PipeDirection.Out)).ToList();
            pipes.ForEach(p => p.Connect(10_000));
            pipes.ForEach(p => p.Dispose());
        }), new Endless(), new MemoryStream(), new MemoryStream(), TimeSpan.FromSeconds(10));
        Assert.Equal(1, code ?? 0, "збій, а не успіх");

        // Перший процес зник: другий має про це дізнатися.
        using var gone = new ManualResetEventSlim();
        StdioBridge.Serve(name => Start(() =>
        {
            var c = new StdioBridge.Client(name, TimeSpan.FromSeconds(10), gone.Set);
            c.Out.Write("x"u8);
        }), new Endless(), new Broken(), new MemoryStream(), TimeSpan.FromSeconds(10));
        Assert.True(gone.Wait(TimeSpan.FromSeconds(10)), "другий бік помітив, що першого немає");
    }

    static void BridgeTimeout() =>
        Assert.True(StdioBridge.Serve(_ => { }, Stream.Null, Stream.Null, Stream.Null, TimeSpan.FromMilliseconds(200)) is null, "null після тайм-ауту");

    static void Arguments()
    {
        string[] args = ["mcp", "", "два слова", "C:\\Тека з пробілом\\", "лапка \"всередині\"", "a\\\"b", "\\\\сервер\\тека", "--"];
        var p = CommandLineToArgvW("x.exe " + StdioBridge.CommandLine(args), out var n);
        try
        {
            var back = Enumerable.Range(1, n - 1).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, i * IntPtr.Size))!).ToArray();
            Assert.Equal(string.Join("|", args), string.Join("|", back), "Windows розбирає назад у ті самі аргументи");
        }
        finally { LocalFree(p); }
    }

    static void Start(Action a) => new Thread(() => a()) { IsBackground = true }.Start();

    /// <summary>stdin, який ніколи не закінчується і нічого не дає.</summary>
    sealed class Endless : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) { Thread.Sleep(Timeout.Infinite); return 0; }
        public override int Read(Span<byte> buffer) { Thread.Sleep(Timeout.Infinite); return 0; }
        public override void CopyTo(Stream destination, int bufferSize) => Thread.Sleep(Timeout.Infinite);
    }

    /// <summary>stdout, який хост уже закрив.</summary>
    sealed class Broken : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => throw new IOException("закрито");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => throw new IOException("закрито");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CommandLineToArgvW(string line, out int count);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);
}
