using Skhovok.Core.Git;
using Skhovok.Core.Repo;
using Skhovok.Core.Settings;

namespace Skhovok.Core.Backup;

/// <summary>Висновок сторожа: чи схожі зміни від попередньої версії на роботу шифрувальника.</summary>
public sealed record GuardReport(bool Suspicious, int Compared, int Changed, int Removed, int Added, IReadOnlyList<string> Examples)
{
    /// <summary>Частка змінених і зниклих серед файлів попередньої версії, 0…1.</summary>
    public double Share => Compared == 0 ? 0 : (double)(Changed + Removed) / Compared;

    public string Summary =>
        $"від попередньої версії змінено {Changed:N0}, видалено {Removed:N0}, додано {Added:N0} файлів " +
        $"(змінено або видалено {Share:P0} з {Compared:N0})";
}

/// <summary>
/// Сторож від шифрувальників. Вірус шифрує файли на місці або перейменовує їх — у бекапі це видно як
/// масову зміну чи зникнення файлів за один раз. Звичайна робота за тиждень зачіпає малу частку файлів.
/// Якщо поріг перевищено, програма НЕ видаляє старі версії (вони можуть бути єдиними неушкодженими),
/// доки людина не перегляне зміни і не підтвердить, що це її робота.
/// </summary>
public static class ChangeGuard
{
    /// <param name="sources">Теперішній список джерел: файл, якого немає через новий виняток, — не зниклий.</param>
    /// <param name="links">Проєкти «лише посилання на GitHub»: їхніх незмінених файлів у версії немає навмисно, але змінені
    /// рахуються так само, ніби були в попередній версії, — інакше шифрувальник у таких проєктах лишився б непоміченим.</param>
    public static GuardReport Evaluate(Snapshot? previous, Snapshot current, GuardSetting setting,
                                       IReadOnlyList<SourceSetting>? sources = null, IReadOnlyList<GitLinkOutcome>? links = null)
    {
        if (previous is null) return new GuardReport(false, 0, 0, 0, current.FileCount, []);
        links ??= [];
        var d = SnapshotDiff.Compare(previous, current);
        var rules = (sources ?? []).Where(s => s.Enabled).GroupBy(s => s.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => Exclusions.For(g.First()), StringComparer.Ordinal);
        bool Meant(string path)
        {
            if (path.Contains("/" + GitLink.Folder + "/", StringComparison.Ordinal)) return true;
            if (links.Any(l => l.Linked && (l.Skipped.Contains(path) || path.StartsWith(l.Path + "/.git/", StringComparison.Ordinal)))) return true;
            var parts = path.Split('/');
            return rules.TryGetValue(parts[0], out var ex) && Enumerable.Range(2, parts.Length - 1).Any(n => ex.IsExcluded(string.Join('/', parts[1..n]), parts[n - 1]));
        }
        var lost = d.Changes.Where(c => c.Kind != ChangeKind.Added && !(c.Kind == ChangeKind.Removed && Meant(c.Path))).ToList();
        int meant = d.Changed + d.Removed - lost.Count, hidden = 0, compared = d.Compared - meant;
        var examples = lost.Take(20).Select(c => (c.Kind == ChangeKind.Changed ? "змінено: " : "видалено: ") + c.Path).ToList();

        const string mark = "/" + GitLink.Folder + "/" + GitLink.FileName;
        var before = previous.Entries.Where(e => e.Type == EntryType.File).Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var root in before.Where(p => p.EndsWith(mark, StringComparison.Ordinal)).Select(p => p[..^mark.Length]).ToList())
        {
            var l = links.FirstOrDefault(x => x.Path == root);
            List<string> changed = [];
            if (l is { Linked: true })
            {
                changed = l.Project.Modified.Concat(l.Project.Link!.Deleted).Select(p => root + "/" + p).Where(p => !before.Contains(p)).ToList();
                compared += l.Skipped.Count(p => !before.Contains(p));
            }
            else if (l is { Project.Damaged: true } || l is null && !current.Entries.Any(e => e.Path == root + "/.git"))
                // Історію проєкту пошкоджено або вона зникла: перевірити, що файли ті самі, нема з чим — вважаємо їх зміненими.
                changed = current.Entries.Where(e => e.Type == EntryType.File && e.Path.StartsWith(root + "/", StringComparison.Ordinal) && !before.Contains(e.Path)).Select(e => e.Path).ToList();
            hidden += changed.Count;
            compared += changed.Count;
            examples.AddRange(changed.Take(20 - Math.Min(20, examples.Count)).Select(p => "змінено: " + p));
        }
        var removed = lost.Count(c => c.Kind == ChangeKind.Removed);
        var r = new GuardReport(false, compared, d.Changed + hidden, removed, Math.Max(0, d.Added - hidden), examples);
        var suspicious = setting.Enabled && r.Compared >= setting.MinFiles && r.Share * 100 >= setting.ThresholdPercent;
        return r with { Suspicious = suspicious };
    }
}
