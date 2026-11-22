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
    public static GuardReport Evaluate(Snapshot? previous, Snapshot current, GuardSetting setting)
    {
        if (previous is null) return new GuardReport(false, 0, 0, 0, current.FileCount, []);
        var d = SnapshotDiff.Compare(previous, current);
        var examples = d.Changes.Where(c => c.Kind != ChangeKind.Added).Take(20)
            .Select(c => (c.Kind == ChangeKind.Changed ? "змінено: " : "видалено: ") + c.Path).ToList();
        var r = new GuardReport(false, d.Compared, d.Changed, d.Removed, d.Added, examples);
        var suspicious = setting.Enabled && d.Compared >= setting.MinFiles && r.Share * 100 >= setting.ThresholdPercent;
        return r with { Suspicious = suspicious };
    }
}
