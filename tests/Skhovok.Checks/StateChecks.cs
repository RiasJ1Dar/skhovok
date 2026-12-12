using Skhovok.Core.Settings;

namespace Skhovok.Checks;

/// <summary>Злиття локального стану, який пишуть вікно і бекап за розкладом (два процеси, один файл).</summary>
public static class StateChecks
{
    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Стан: вікно зберігає після розкладу — дата розкладу не затирається старішою", LatestWins);
        yield return ("Стан: прибрана людиною підозра не повертається, нова з розкладу — додається", RemovableRespectsAck);
    }

    static readonly DateTime D04 = new(2026, 12, 4, 20, 56, 0, DateTimeKind.Utc);
    static readonly DateTime D06 = new(2026, 12, 6, 19, 7, 0, DateTimeKind.Utc);

    static void LatestWins()
    {
        // Вікно відкрили 04.12 і тримали; 06.12 розклад записав свій вдалий бекап; вікно зберігає своє.
        var window = new Dictionary<string, DateTime> { ["gdrive://Skhovok"] = D04 };
        var disk = new Dictionary<string, DateTime> { ["gdrive://Skhovok"] = D06, ["D:\\Копія"] = D04 };
        StateMerge.Latest(window, disk);
        Assert.Equal(D06, window["gdrive://Skhovok"], "останній вдалий — 06.12, а не 04.12 з пам'яті вікна");
        Assert.True(window.ContainsKey("D:\\Копія"), "ключі, яких вікно не знало, не губляться");

        var newerInWindow = new Dictionary<string, DateTime> { ["gdrive://Skhovok"] = D06.AddDays(2) };
        StateMerge.Latest(newerInWindow, disk);
        Assert.Equal(D06.AddDays(2), newerInWindow["gdrive://Skhovok"], "свіжіше у вікні не відкочується до файлу");

        Assert.True(StateMerge.IsNewer(D06, D04) && StateMerge.IsNewer(D04, null), "новіша відмітка; відсутня — найстаріша");
        Assert.True(!StateMerge.IsNewer(null, D04) && !StateMerge.IsNewer(D04, D06), "старіша чи відсутня на диску — не новіша");
    }

    static void RemovableRespectsAck()
    {
        Func<DateTime, DateTime> time = t => t;
        // Вікно бачило підозру від 04.12 і людина її зняла; файл ще містить її.
        var seen = new Dictionary<string, DateTime> { ["repo"] = D04 };
        var window = new Dictionary<string, DateTime>();
        StateMerge.Removable(window, new Dictionary<string, DateTime> { ["repo"] = D04 }, seen, time);
        Assert.True(!window.ContainsKey("repo"), "знята людиною підозра не повертається з файлу");

        // Розклад знайшов НОВУ підозру (06.12) — її треба показати, хоч стару й знято.
        StateMerge.Removable(window, new Dictionary<string, DateTime> { ["repo"] = D06 }, seen, time);
        Assert.Equal(D06, window["repo"], "нова підозра з розкладу додається");

        // Підозра для сховища, якого вікно не бачило, — теж додається.
        var other = new Dictionary<string, DateTime>();
        StateMerge.Removable(other, new Dictionary<string, DateTime> { ["інше"] = D04 }, seen, time);
        Assert.True(other.ContainsKey("інше"), "невідома вікну підозра додається");
    }
}
