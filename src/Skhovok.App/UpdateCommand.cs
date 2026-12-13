using Skhovok.Core.Backup;
using Skhovok.Core.Update;

namespace Skhovok.App;

/// <summary>
/// <c>Skhovok.exe update</c> — оновлення з командного рядка:
/// <code>
/// update                          перевірити, завантажити, звірити підпис і хеші, підмінити, перезапустити
/// update --check                  лише перевірити: код 0 — найновіша, 10 — є оновлення, 2 — помилка
/// update --verify &lt;тека&gt; [версія]  перевірити канал перед релізом (installer\build.ps1) вшитим ключем
/// </code>
/// </summary>
internal static class UpdateCommand
{
    public static int Run(string[] args)
    {
        try
        {
            if (args.Length > 0 && args[0] == "--verify") return Verify(args[1..]);
            var check = args.Contains("--check");
            Console.WriteLine($"Встановлено {AppInfo.Version}, тека {UpdateFlow.InstallDir}");
            var offer = UpdateFlow.Check();
            if (offer is null) { Console.WriteLine("Оновлень немає — це найновіша версія."); return 0; }
            Console.WriteLine($"Доступна {offer.Version.ToString(3)}: змінено файлів {offer.ToFetch.Count}, завантажити {Format.Bytes(offer.Bytes)}. {offer.Page}");
            if (check) return 10;
            if (UpdateFlow.Obstacle() is { } why) { Console.WriteLine(why); return 2; }
            long shown = -1;
            UpdateFlow.Stage(offer, (done, total) =>
            {
                var pct = total > 0 ? done * 100 / total : 100;
                if (pct / 10 != shown / 10) { shown = pct; Console.WriteLine($"  завантажено {pct}%"); }
            }, CancellationToken.None);
            Console.WriteLine("Файли завантажено, SHA-512 збігся з підписаним маніфестом. Підміняю і перезапускаю…");
            UpdateFlow.SwapAndRestart(offer, ["update", "--check"]);
            Console.WriteLine($"Готово: встановлено {offer.Version.ToString(3)}.");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("update: ПОМИЛКА — " + ex);
            Console.WriteLine("ПОМИЛКА: " + ex.Message);
            return 2;
        }
    }

    /// <summary>
    /// Запобіжник для релізу: перевірити канал тим самим кодом і ключем, що в людини. Ключ підпису міг розійтися
    /// з вшитим (так у TwitchDropFarm автооновлення мовчки не працювало два тижні) — тоді реліз не публікувати.
    /// </summary>
    static int Verify(string[] args)
    {
        if (args.Length == 0) { Console.WriteLine("Використання: update --verify <тека каналу> [версія]"); return 2; }
        var dir = args[0];
        var body = File.ReadAllBytes(Path.Combine(dir, "manifest.json"));
        var sig = File.ReadAllText(Path.Combine(dir, "manifest.sig"));
        if (!Updater.VerifyManifest(body, sig, Updater.ReleaseKey))
        {
            Console.WriteLine("ПІДПИС НЕ ЗБІГАЄТЬСЯ з ключем, вшитим у програму (Updater.ReleaseKey). Такий реліз не встановиться ні в кого.");
            return 3;
        }
        var m = Updater.ParseManifest(body);
        if (args.Length > 1 && Updater.ParseVersion(args[1]) is { } want && m.ParsedVersion != want)
        {
            Console.WriteLine($"У маніфесті версія {m.Version}, а збирається {args[1]}.");
            return 3;
        }
        foreach (var f in m.Files)
        {
            var blob = Path.Combine(dir, f.Sha512 + ".bin");
            if (!File.Exists(blob) || new FileInfo(blob).Length != f.Size || Updater.Sha512Hex(blob) != f.Sha512)
            {
                Console.WriteLine($"Блоб для {f.Path} відсутній або не збігається: {blob}");
                return 3;
            }
        }
        Console.WriteLine($"Канал {m.Version} перевірено: підпис вшитим ключем, {m.Files.Count} файлів, блоби збігаються.");
        return 0;
    }
}
