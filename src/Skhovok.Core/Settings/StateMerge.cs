namespace Skhovok.Core.Settings;

/// <summary>
/// Злиття локального стану, який пишуть кілька процесів в один файл: вікно, відкрите днями, і бекап
/// за розкладом (окремий процес). Без злиття вікно при збереженні затирало свіжіші записи розкладу —
/// 08.12.2026 бекап за розкладом вважав останнім вдалим 04.12, хоча 06.12 теж пройшов.
/// </summary>
public static class StateMerge
{
    /// <summary>Відмітки часу «коли востаннє»: для кожного ключа лишається пізніша.</summary>
    public static void Latest(Dictionary<string, DateTime> mine, IReadOnlyDictionary<string, DateTime> disk)
    {
        foreach (var (k, t) in disk)
            if (!mine.TryGetValue(k, out var m) || t > m) mine[k] = t;
    }

    /// <summary>
    /// Записи, які людина може прибрати (підозри на шифрувальник). З диска береться новіший запис;
    /// запис, якого в нас немає, додається, лише якщо ми його ще не бачили (<paramref name="seen"/> — що було
    /// при останньому читанні) або на диску новіший. Бачений і прибраний нами — лишається прибраним.
    /// </summary>
    public static void Removable<T>(Dictionary<string, T> mine, IReadOnlyDictionary<string, T> disk,
        IReadOnlyDictionary<string, DateTime> seen, Func<T, DateTime> time)
    {
        foreach (var (k, d) in disk)
        {
            if (mine.TryGetValue(k, out var m)) { if (time(d) > time(m)) mine[k] = d; }
            else if (!seen.TryGetValue(k, out var t) || time(d) > t) mine[k] = d;
        }
    }

    /// <summary>Чи новіша відмітка <paramref name="other"/> за <paramref name="mine"/> (відсутня — найстаріша).</summary>
    public static bool IsNewer(DateTime? other, DateTime? mine) => other is { } o && (mine is null || o > mine.Value);
}
