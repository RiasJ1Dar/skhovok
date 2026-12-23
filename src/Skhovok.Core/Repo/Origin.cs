namespace Skhovok.Core.Repo;

/// <summary>
/// Чия це версія: комп'ютер і користувач Windows. Одне сховище можуть наповнювати кілька ПК, і версії різних ПК —
/// різні історії: їх не можна ні порівнювати між собою, ні чистити одним правилом.
/// </summary>
public sealed record Origin(string Host, string User)
{
    public static Origin Here { get; } = new(Environment.MachineName, Environment.UserName);

    /// <summary>Для людини: «НОУТБУК (Олена)».</summary>
    public string Title => User.Length == 0 ? Host : $"{Host} ({User})";

    public bool Equals(Origin? o) => o is not null &&
        Host.Equals(o.Host, StringComparison.OrdinalIgnoreCase) && User.Equals(o.User, StringComparison.OrdinalIgnoreCase);
    public override int GetHashCode() =>
        HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Host), StringComparer.OrdinalIgnoreCase.GetHashCode(User));
}

/// <summary>
/// Які версії чиї. Ім'я знімка про ПК нічого не каже (воно відкрите, а назва ПК — приватна), тож відповідь — усередині
/// зашифрованого знімка. Знімки не змінюються, тому кожен читається заради цього один раз за життя <see cref="Repository"/>.
/// </summary>
public static class Origins
{
    /// <summary>Версію щойно прибрав її ПК. Не дорівнює жодному справжньому.</summary>
    public static readonly Origin Gone = new("", "");

    /// <summary>
    /// null — знімок пошкоджений і не читається; <see cref="Gone"/> — його вже немає. Помилка мережі чи диска йде вище:
    /// «не знаю» — не «нічий».
    /// </summary>
    public static Origin? Of(Repository repo, string name)
    {
        if (repo.KnownOrigins.TryGetValue(name, out var o)) return o;
        try { return Snapshot.Load(repo, name).Origin; } // Load сам запам'ятовує, чий він
        catch (Exception ex) when (ex is Crypto.TamperedException or InvalidDataException) { return null; }
        catch (IOException) when (repo.IsGone(RepoPaths.Snapshot(name))) { return Gone; }
    }

    /// <summary>Уже відоме — для збереження між запусками: інакше щоразу довелося б завантажувати всі знімки.</summary>
    public static Dictionary<string, Origin> Known(Repository repo) => new(repo.KnownOrigins);
    public static void Recall(Repository repo, IEnumerable<KeyValuePair<string, Origin>> known)
    {
        foreach (var (name, o) in known) repo.KnownOrigins.TryAdd(name, o);
    }

    /// <summary>Найновіша версія цього ПК; null — ще не було.</summary>
    public static string? LatestOf(Repository repo, Origin origin) =>
        Enumerable.Reverse(Snapshot.List(repo)).FirstOrDefault(n => origin.Equals(Of(repo, n)));

    /// <summary>Попередня версія ТОГО Ж ПК; null — її немає.</summary>
    public static string? Previous(Repository repo, string name) =>
        Of(repo, name) is not { } origin ? null
            : Enumerable.Reverse(Snapshot.List(repo)).SkipWhile(n => n != name).Skip(1).FirstOrDefault(n => origin.Equals(Of(repo, n)));

    /// <summary>Усі ПК, чиї версії є в сховищі, і найновіша версія кожного; спершу — хто робив бекап останнім.</summary>
    public static List<(Origin Origin, string Latest)> All(Repository repo)
    {
        var found = new List<(Origin Origin, string Latest)>();
        foreach (var n in Enumerable.Reverse(Snapshot.List(repo)))
            if (Of(repo, n) is { } o && !o.Equals(Gone) && !found.Any(f => f.Origin.Equals(o))) found.Add((o, n));
        return found;
    }
}

/// <summary>Поки йшов бекап, інший ПК почистив сховище і прибрав блоки, на які цей бекап розраховував.</summary>
public sealed class VaultChangedException(string message) : IOException(message);
