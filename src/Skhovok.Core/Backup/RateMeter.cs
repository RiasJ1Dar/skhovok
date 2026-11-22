namespace Skhovok.Core.Backup;

/// <summary>Швидкість за останні секунди (ковзне вікно) і оцінка, скільки лишилось.</summary>
public sealed class RateMeter(double windowSeconds = 20)
{
    private readonly Queue<(double T, long V)> _samples = new();
    private (double T, long V) _last;

    public void Add(double seconds, long value)
    {
        _last = (seconds, value);
        _samples.Enqueue(_last);
        while (_samples.Count > 2 && seconds - _samples.Peek().T > windowSeconds) _samples.Dequeue();
    }

    /// <summary>Байтів (одиниць) за секунду; 0 — поки замало даних (менше 2 с спостереження).</summary>
    public double PerSecond
    {
        get
        {
            if (_samples.Count < 2) return 0;
            var first = _samples.Peek();
            var dt = _last.T - first.T;
            return dt < 2 ? 0 : Math.Max(0, (_last.V - first.V) / dt);
        }
    }

    public static TimeSpan? Eta(long remaining, double perSecond) =>
        perSecond <= 0 || remaining <= 0 ? null : TimeSpan.FromSeconds(Math.Min(remaining / perSecond, TimeSpan.FromDays(30).TotalSeconds));

    /// <summary>«менше хвилини», «≈ 12 хв», «≈ 1 год 05 хв».</summary>
    public static string Human(TimeSpan t) =>
        t.TotalMinutes < 1 ? "менше хвилини" :
        t.TotalHours < 1 ? $"≈ {Math.Ceiling(t.TotalMinutes):0} хв" :
        $"≈ {(int)t.TotalHours} год {t.Minutes:00} хв";

    public static string Speed(double perSecond) => Format.Bytes((long)perSecond) + "/с";
}
