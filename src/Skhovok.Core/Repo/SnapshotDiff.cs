namespace Skhovok.Core.Repo;

public enum ChangeKind { Added, Changed, Removed }

/// <summary>Одна відмінність між двома версіями: файл з'явився, змінився (інший хеш) або зник.</summary>
public sealed record FileChange(ChangeKind Kind, string Path, SnapshotEntry? Old, SnapshotEntry? New);

/// <summary>
/// Що змінилося між двома знімками — лише файли, за шляхом і Купиною-512.
/// Порівнюються тільки джерела, які є в обох знімках і були доступні в новішому:
/// вимкнена тека чи від'єднаний диск — не «видалення всіх файлів».
/// </summary>
public sealed class SnapshotDiff
{
    public List<FileChange> Changes { get; } = [];
    /// <summary>Файлів старішої версії в межах порівняння.</summary>
    public int Compared { get; private set; }
    public int Unchanged { get; private set; }
    public int Added => Changes.Count(c => c.Kind == ChangeKind.Added);
    public int Changed => Changes.Count(c => c.Kind == ChangeKind.Changed);
    public int Removed => Changes.Count(c => c.Kind == ChangeKind.Removed);
    /// <summary>Назви джерел, які порівнювались.</summary>
    public IReadOnlyList<string> Sources { get; private set; } = [];

    public static SnapshotDiff Compare(Snapshot older, Snapshot newer)
    {
        var missing = newer.Errors.Where(e => !e.Path.Contains('/')).Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
        var common = older.Sources.Select(s => s.Name).Intersect(newer.Sources.Select(s => s.Name), StringComparer.Ordinal)
            .Where(n => !missing.Contains(n)).ToHashSet(StringComparer.Ordinal);
        bool InScope(string path) { var i = path.IndexOf('/'); return common.Contains(i < 0 ? path : path[..i]); }

        var oldFiles = older.Entries.Where(e => e.Type == EntryType.File && InScope(e.Path)).ToDictionary(e => e.Path, StringComparer.Ordinal);
        var d = new SnapshotDiff { Sources = common.Order(StringComparer.Ordinal).ToList(), Compared = oldFiles.Count };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in newer.Entries.Where(e => e.Type == EntryType.File && InScope(e.Path)))
        {
            seen.Add(e.Path);
            if (!oldFiles.TryGetValue(e.Path, out var o)) d.Changes.Add(new FileChange(ChangeKind.Added, e.Path, null, e));
            else if (o.Size != e.Size || !o.Kupyna512.AsSpan().SequenceEqual(e.Kupyna512)) d.Changes.Add(new FileChange(ChangeKind.Changed, e.Path, o, e));
            else d.Unchanged++;
        }
        foreach (var (path, o) in oldFiles)
            if (!seen.Contains(path)) d.Changes.Add(new FileChange(ChangeKind.Removed, path, o, null));
        d.Changes.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return d;
    }
}
