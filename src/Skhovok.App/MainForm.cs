using System.Diagnostics;
using Skhovok.Core.Backup;
using Skhovok.Core.Repo;
using Skhovok.Core.Restore;
using Skhovok.Core.Settings;
using Skhovok.Core.Storage;

namespace Skhovok.App;

internal static class AppIcon
{
    private static Icon? _icon;
    public static Icon Get()
    {
        if (_icon is not null) return _icon;
        try { _icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (ArgumentException) { }
        return _icon ??= SystemIcons.Shield;
    }
}

/// <summary>Логіка головного вікна: джерела, налаштування, операції, версії, оновлення. Вигляд — у MainForm.Window.cs і MainForm.Pages.cs.</summary>
internal sealed partial class MainForm
{
    private Snapshot? _openSnap;
    /// <summary>Знімки незмінні (ім'я = вміст), тож раз завантажений можна тримати — на Google Drive це економить завантаження.</summary>
    private readonly Dictionary<string, Snapshot> _snapCache = new(StringComparer.Ordinal);
    private Dictionary<string, List<SnapshotEntry>> _children = [];

    /// <summary>Останні записи файлу журналу — щоб було видно й бекапи за розкладом, що йшли без вікна.</summary>
    private void LoadLogTail()
    {
        try
        {
            var files = Directory.Exists(LocalState.LogDir)
                ? Directory.GetFiles(LocalState.LogDir, "*.log").Order(StringComparer.Ordinal).TakeLast(2).ToList()
                : [];
            // Зі спільним доступом: бекап за розкладом чи агент саме можуть дописувати журнал.
            static IEnumerable<string> ReadShared(string f)
            {
                using var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                while (r.ReadLine() is { } l) yield return l;
            }
            var lines = files.SelectMany(ReadShared).TakeLast(300).ToList();
            AppendLog(lines.Count == 0 ? "Журнал порожній: програма ще нічого не робила." : $"──── Останні записи журналу ({lines.Count}) ────");
            foreach (var l in lines) AppendLog(l);
            AppendLog("──── Далі — що відбувається в цьому вікні ────");
        }
        catch (IOException ex) { AppendLog("Журнал не читається: " + ex.Message); }
    }

    /// <summary>«сьогодні о 21:05», «учора о 21:05», «18.11.2026 о 21:05 (4 дні тому)».</summary>
    static string Human(DateTime local)
    {
        var days = (DateTime.Today - local.Date).Days;
        var at = $"о {local:HH:mm}";
        return days switch
        {
            0 => "сьогодні " + at,
            1 => "учора " + at,
            < 0 => $"{local:dd.MM.yyyy} {at}",
            _ => $"{local:dd.MM.yyyy} {at} ({days} {(days % 10 == 1 && days % 100 != 11 ? "день" : days % 10 is >= 2 and <= 4 && (days % 100 < 12 || days % 100 > 14) ? "дні" : "днів")} тому)",
        };
    }

    static string HumanNext(DateTime local) =>
        (local.Date - DateTime.Today).Days switch
        {
            0 => $"сьогодні о {local:HH:mm}",
            1 => $"завтра о {local:HH:mm}",
            _ => $"{ScheduleSetting.DayName(local.DayOfWeek)}, {local:dd.MM} о {local:HH:mm}",
        };

    /// <summary>Шляхи, прибрані зі списку під час операції: в «не додавати самим» потрапляють разом зі збереженням.</summary>
    private readonly HashSet<string> _pendingIgnored = new(StringComparer.OrdinalIgnoreCase);

    private void UpdateAutoTexts()
    {
        int n = _s.Settings.AutoDiscover.Ignored.Count;
        _forgetIgnored.Visible = n > 0;
        _forgetIgnored.Text = $"Повернути прибрані ({n})";
    }

    /// <summary>
    /// Знайти й одразу додати нові теки (автопошук). Під час операції не чіпаємо — бекап зробить це сам на початку.
    /// <paramref name="manual"/> — кнопка «Знайти зараз»: шукає навіть із вимкненою галочкою і каже, якщо нового немає.
    /// </summary>
    private void DiscoverSources(bool manual)
    {
        if (_busy) return;
        try
        {
            var added = _s.AutoDiscoverSources(evenIfOff: manual);
            if (added.Count > 0)
            {
                FillGrid();
                var what = "Знайдено й додано в «Мої файли»: " + string.Join(", ", added.Select(a => "«" + a.Name + "»")) + ".";
                _phase.Text = what;
                AppendLog(what);
                RefreshOverview();
            }
            else if (manual) _phase.Text = "Нових проєктів і нотаток не знайдено — усе вже в списку або прибране вами.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write("Автопошук: " + ex);
            _phase.Text = "Автопошук не вдався: " + ex.Message;
        }
    }

    private static readonly Dictionary<SourceProfile, string> ProfileNames = new()
    {
        [SourceProfile.Documents] = "Усе підряд",
        [SourceProfile.Code] = "Проєкт з кодом",
        [SourceProfile.Agent] = "ШІ-агент",
    };

    /// <summary>
    /// Вікно знову в фокусі: якщо налаштування змінив інший процес (агент через MCP, бекап з автопошуком) — підхопити,
    /// щоб наступне збереження не затерло чужого. Незбережені правки в таблиці спершу зливаються з новим списком.
    /// </summary>
    private void PickUpExternalSettings()
    {
        if (_busy) return;
        var gridClean = GridMatches(_s.Settings.Sources);
        if (!_s.ReloadSettingsIfChanged()) return;
        if (gridClean) FillGrid();
        else SaveIfEdited();
        UpdateAutoTexts();
        RefreshReceive();
        RefreshOverview();
    }

    private bool GridMatches(List<SourceSetting> list)
    {
        var rows = _grid.Rows.Cast<DataGridViewRow>().Where(r => !r.IsNewRow).ToList();
        if (rows.Count != list.Count) return false;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var s = list[i];
            if ((r.Cells["on"].Value is true) != s.Enabled || (r.Cells["name"].Value as string ?? "") != s.Name ||
                (r.Cells["path"].Value as string ?? "") != s.Path || (r.Cells["profile"].Value as string) != ProfileNames[s.Profile] ||
                (r.Cells["excl"].Value as string ?? "") != string.Join("; ", s.ExtraExcludes) || (r.Cells["github"].Value is true) != s.GitHubLinks)
                return false;
        }
        return true;
    }

    /// <summary>З чого заповнено таблицю — щоб при збереженні відрізнити правки людини від змін ззовні.</summary>
    private List<SourceSetting> _gridBase = [];

    private void FillGrid()
    {
        _filling = true;
        try
        {
            _gridBase = _s.Settings.Clone().Sources;
            _grid.Rows.Clear();
            foreach (var src in _s.Settings.Sources)
                AddRow(src.Enabled, src.Name, src.Path, src.Profile, string.Join("; ", src.ExtraExcludes), src.GitHubLinks);
            _grid.ClearSelection();
        }
        finally { _filling = false; }
    }

    /// <summary>Рядок джерела. Для окремого файлу «що пропускати» і винятки не мають сенсу — їх не редагують.</summary>
    private void AddRow(bool on, string name, string path, SourceProfile profile, string excl, bool github = false)
    {
        var i = _grid.Rows.Add(on, name, path, ProfileNames[profile], excl, github);
        if (File.Exists(path))
        {
            var r = _grid.Rows[i];
            r.Cells["profile"].ReadOnly = r.Cells["excl"].ReadOnly = r.Cells["github"].ReadOnly = true;
            r.Cells["profile"].Style.ForeColor = r.Cells["excl"].Style.ForeColor = Ui.Muted;
            r.Cells["path"].ToolTipText = "Окремий файл — у версіях лежить у теці «" + name + "»";
        }
    }

    /// <summary>Назва, якої ще немає в таблиці: «Звіт», «Звіт (2)», …</summary>
    private string UniqueName(string name)
    {
        var used = _grid.Rows.Cast<DataGridViewRow>().Select(r => r.Cells["name"].Value as string ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var n = name;
        for (int k = 2; used.Contains(n); k++) n = $"{name} ({k})";
        return n;
    }

    static string SafeName(string name)
    {
        foreach (var c in new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) name = name.Replace(c.ToString(), "");
        return name.Trim().Length == 0 ? "Файл" : name.Trim();
    }

    private void AddSource()
    {
        using var d = new FolderBrowserDialog { Description = "Тека, яку зберігати", UseDescriptionForTitle = true };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        AddPaths([d.SelectedPath]);
    }

    /// <summary>Окремі файли: кожен — своє джерело, у версіях — у теці з назвою файлу без розширення.</summary>
    private void AddFiles()
    {
        using var d = new OpenFileDialog { Title = "Файли, які зберігати (можна кілька — з Ctrl або Shift)", Multiselect = true, Filter = "Усі файли|*.*" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        AddPaths(d.FileNames);
    }

    /// <summary>
    /// Теки й файли — з діалогів або перетягнуті з Провідника. Уже наявні в таблиці пропускаються;
    /// назва — ім'я теки або файлу без розширення, за збігу — «(2)», «(3)».
    /// </summary>
    private void AddPaths(IEnumerable<string> paths)
    {
        var known = _grid.Rows.Cast<DataGridViewRow>().Select(r => r.Cells["path"].Value as string ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        int dirs = 0, files = 0, skipped = 0;
        foreach (var raw in paths)
        {
            var path = Path.TrimEndingDirectorySeparator(raw);
            if (path.Length == 2 && path[1] == ':') path += "\\"; // корінь диска «D:»
            if (known.Contains(path)) { skipped++; continue; }
            if (Directory.Exists(path))
            {
                var name = Path.GetFileName(path.TrimEnd('\\'));
                if (string.IsNullOrEmpty(name)) name = "Диск " + path[..1];
                AddRow(true, UniqueName(SafeName(name)), path, SourceProfile.Documents, "");
                dirs++;
            }
            else if (File.Exists(path))
            {
                AddRow(true, UniqueName(SafeName(Path.GetFileNameWithoutExtension(path))), path, SourceProfile.Documents, "");
                files++;
            }
            else { skipped++; continue; }
            known.Add(path);
        }
        var what = (dirs + files == 0 ? "Нічого нового не додано" : "Додано: " + string.Join(", ", new[]
                   {
                       dirs > 0 ? $"{dirs} {Plural(dirs, "тека", "теки", "тек")}" : "", files > 0 ? $"{files} {Plural(files, "файл", "файли", "файлів")}" : "",
                   }.Where(x => x.Length > 0))) +
                   (skipped > 0 ? $" (уже в списку чи недоступні: {skipped})" : "");
        // Додане одразу зберігається — щоб перетягнуте не загубилось.
        // Під час бекапу налаштування не чіпаємо: збережеться саме, щойно він завершиться.
        if (dirs + files > 0 && !_busy) { if (SaveSources()) _phase.Text = what + ". Зберігатиметься в кожному бекапі."; }
        else _phase.Text = what + (dirs + files > 0 ? ". Збережеться, щойно завершиться поточна операція." : ".");
    }

    /// <summary>Права кнопка на рядку: показати в Провіднику, прибрати зі списку. Delete — те саме, що «Прибрати».</summary>
    private void BuildSourcesMenu()
    {
        var show = new ToolStripMenuItem("Показати в Провіднику", null, (_, _) => ShowSelectedInExplorer());
        var remove = new ToolStripMenuItem("Прибрати зі списку", null, (_, _) => RemoveSelected());
        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[] { show, new ToolStripSeparator(), remove });
        menu.Opening += (_, e) =>
        {
            int n = _grid.SelectedRows.Count;
            if (n == 0) { e.Cancel = true; return; }
            remove.Text = n > 1 ? $"Прибрати зі списку ({n})" : "Прибрати зі списку";
            show.Enabled = n == 1;
        };
        _grid.ContextMenuStrip = menu;
        // Права кнопка спершу виділяє рядок під курсором (якщо він ще не серед виділених) — меню діє саме на нього.
        _grid.CellMouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right || e.RowIndex < 0) return;
            var row = _grid.Rows[e.RowIndex];
            if (!row.Selected) { _grid.ClearSelection(); row.Selected = true; }
        };
        _grid.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Delete || _grid.IsCurrentCellInEditMode) return;
            RemoveSelected();
            e.Handled = true;
        };
    }

    /// <summary>
    /// Прибрати вибрані рядки і одразу зберегти (як і додавання). Уже зроблені версії цих тек лишаються в сховищі —
    /// їх видаляє лише чистка за політикою версій.
    /// </summary>
    private void RemoveSelected()
    {
        var rows = _grid.SelectedRows.Cast<DataGridViewRow>().ToList();
        if (rows.Count == 0) return;
        var names = rows.Select(r => r.Cells["name"].Value as string ?? "").ToList();
        // Прибране людиною автопошук більше сам не додає (повернути — «Повернути прибрані»).
        foreach (var r in rows)
            if (r.Cells["path"].Value is string { Length: > 0 } path) _pendingIgnored.Add(path);
        foreach (var r in rows) _grid.Rows.Remove(r);
        var what = (names.Count == 1 ? $"Прибрано «{names[0]}»" : $"Прибрано {names.Count}") + " зі списку";
        if (!_busy) { if (SaveSources()) _phase.Text = what + ". Уже зроблені копії лишаються."; }
        else _phase.Text = what + ". Збережеться, щойно завершиться поточна операція.";
    }

    private void ShowSelectedInExplorer()
    {
        if (_grid.SelectedRows.Count != 1 || _grid.SelectedRows[0].Cells["path"].Value is not string path) return;
        if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
        else if (Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
        else Ui.Error(this, $"Шляху «{path}» зараз немає (диск від'єднано чи теку перенесено).");
    }

    /// <summary>Перетягування тек і файлів з Провідника прямо в таблицю «Мої файли».</summary>
    private void EnableDrop(Control c)
    {
        c.AllowDrop = true;
        c.DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        c.DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths) AddPaths(paths);
        };
    }

    private bool SaveSources()
    {
        var list = new List<SourceSetting>();
        foreach (DataGridViewRow r in _grid.Rows)
        {
            var name = (r.Cells["name"].Value as string ?? "").Trim();
            if (name.Length == 0 || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
            { Ui.Error(this, $"Недопустима назва «{name}»: не можна порожню і символи / \\ : * ? \" < > |"); return false; }
            list.Add(new SourceSetting
            {
                Enabled = r.Cells["on"].Value is true,
                Name = name,
                Path = r.Cells["path"].Value as string ?? "",
                Profile = ProfileNames.FirstOrDefault(kv => kv.Value == r.Cells["profile"].Value as string, new(SourceProfile.Documents, "")).Key,
                ExtraExcludes = (r.Cells["excl"].Value as string ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                GitHubLinks = r.Cells["github"].Value is true,
            });
        }
        var dup = list.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) { Ui.Error(this, $"Назва «{dup.Key}» повторюється — у версіях теки змішались би."); return false; }
        // Злиття з файлом під замком: тека, яку тим часом додав агент чи автопошук, не пропадає.
        var ignored = _pendingIgnored.ToList();
        var (merged, addedOutside, _) = _s.UpdateSettings(s =>
        {
            var m = SourceEditor.MergeEdited(_gridBase, list, s.Sources);
            s.Sources = m.Merged;
            // Прибрані рядки — у «не додавати самим», якщо їх справді немає в новому списку (могли додати знову).
            foreach (var path in ignored)
                if (!m.Merged.Any(x => x.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) &&
                    !s.AutoDiscover.Ignored.Contains(path, StringComparer.OrdinalIgnoreCase))
                    s.AutoDiscover.Ignored.Add(path);
            return m;
        });
        _pendingIgnored.Clear();
        if (GridMatches(merged)) _gridBase = _s.Settings.Clone().Sources; // не перемальовувати: вибраний рядок і прокрутка лишаються
        else FillGrid();
        UpdateAutoTexts();
        _phase.Text = "Збережено." +
                      (addedOutside.Count > 0 ? $" Тим часом додано ще: {string.Join(", ", addedOutside.Select(a => "«" + a.Name + "»"))}." : "");
        RefreshOverview();
        return true;
    }

    private void UpdateMaintenanceTexts()
    {
        var sched = _s.Settings.Schedule;
        var last = _s.Local.LastBackupOk()?.ToLocalTime();
        _schedStatus.Text =
            (Scheduler.IsEnabled() ? $"Наступний бекап — {HumanNext(sched.NextSlot(DateTime.Now))}. " : "Зараз вимкнено. ") +
            (last is { } l ? $"Останній — {Human(l)}." : "З цього комп'ютера бекапів ще не було.");
        _retentionText.Text = _s.Settings.Retention.Describe();
        var m = _s.Settings.Mirror;
        _mirrorStatus.Text = m.Path.Length == 0 ? "Теку для другої копії не вибрано."
            : (Session.MirrorReachable(m.Path) ? "Диск під'єднано. " : "Диск зараз не під'єднано. ") +
              (_s.LastMirror is { } lm ? $"Остання копія — {Human(lm.ToLocalTime())}." : "Копію ще не робили.") +
              (m.Enabled ? "" : " Автоматичне оновлення вимкнено.");
    }

    private void PickMirrorFolder()
    {
        using var d = new FolderBrowserDialog { Description = "Тека для другої копії — на іншому диску чи флешці (порожня або з попередньою копією)", UseDescriptionForTitle = true };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        var path = d.SelectedPath;
        if (!StorageLocation.IsDrive(_s.Local.RepoPath))
        {
            var repo = Path.GetFullPath(_s.Local.RepoPath).TrimEnd('\\') + "\\";
            var full = Path.GetFullPath(path).TrimEnd('\\') + "\\";
            if (full.StartsWith(repo, StringComparison.OrdinalIgnoreCase) || repo.StartsWith(full, StringComparison.OrdinalIgnoreCase))
            { Ui.Error(this, "Друга копія не може бути в теці сховища чи містити її — оберіть інший диск."); return; }
            if (string.Equals(Path.GetPathRoot(full), Path.GetPathRoot(repo), StringComparison.OrdinalIgnoreCase) &&
                !Ui.Ask(this, "Той самий диск", "Ця тека на тому самому диску, що й перша копія. Якщо диск зламається, загинуть обидві. Краще обрати інший диск.",
                    "Усе одно обрати", danger: true)) return;
        }
        _mirrorPath.Text = path;
        _mirrorOn.Checked = true;
        SaveMaintenanceSettings();
        UpdateMaintenanceTexts();
        RefreshOverview();
        if (Ui.Ask(this, "Зробити другу копію зараз?", "Перший раз копіюється все" +
                (StorageLocation.IsDrive(_s.Local.RepoPath) ? " (завантажується з Google Drive)" : "") + ", це може тривати довго. Далі — лише нове.", "Зробити зараз", "Пізніше"))
            StartMirror();
    }

    private void StartMirror()
    {
        if (_s.Settings.Mirror.Path.Length == 0) { PickMirrorFolder(); return; }
        RunOp("Друга копія", (p, ct) =>
        {
            var r = _s.Mirror(p, ct);
            return r is null
                ? $"Диск {Path.GetPathRoot(_s.Settings.Mirror.Path)} не під'єднано — другу копію не оновлено."
                : $"Другу копію оновлено: записано {Format.Bytes(r.BytesCopied)}, кожен файл звірено.";
        });
    }

    private static string Summ(Core.Maintenance.CheckResult r) =>
        (r.Ok ? (r.FilesVerified > 0
                    ? $"Копії в порядку: кожен із {r.FilesVerified:N0} файлів у {r.Snapshots} версіях відновлюється без помилок ({Format.Bytes(r.BytesVerified)})."
                    : $"Копії на місці й цілі: версій {r.Snapshots}.")
              : $"Знайдено проблем: {r.Problems.Count}. Перша: {r.Problems[0]} (усі — у журналі).")
        + (r.Unrecorded > 0 ? $" Файлів без записаної суми: {r.Unrecorded} («Налаштування» → «Додатково»)." : "");

    /// <summary>
    /// Зберегти числа й прапорці сторінки «Налаштування». День, час і ввімкнення розкладу — лише з <paramref name="withSchedule"/>
    /// (кнопка «Зберегти розклад»): інакше день почав би діяти, а задача у Windows лишилась старою.
    /// </summary>
    private void SaveMaintenanceSettings(bool withSchedule = false)
    {
        var retention = new RetentionPolicy { KeepLast = (int)_keepLast.Value, KeepDaily = (int)_keepDaily.Value, KeepWeekly = (int)_keepWeekly.Value, KeepMonthly = (int)_keepMonthly.Value };
        var mirror = new MirrorSetting { Enabled = _mirrorOn.Checked && _mirrorPath.Text.Length > 0, Path = _mirrorPath.Text };
        _s.UpdateSettings(s =>
        {
            s.Retention = retention;
            s.Threads = (int)_threads.Value;
            var old = s.Schedule;
            s.Schedule = new ScheduleSetting
            {
                Enabled = withSchedule ? _schedOn.Checked : old.Enabled,
                Time = withSchedule ? _schedAt.SelectedItem as string ?? old.Time : old.Time,
                Day = withSchedule ? ScheduleDays[Math.Max(0, _schedDay.SelectedIndex)].Day : old.Day,
                VerifyHashes = _verifyHashes.Checked,
                FullCheckDays = (int)_fullEvery.Value,
                RepackDays = (int)_repackEvery.Value,
                Notify = _notify.Checked,
            };
            s.Guard = new GuardSetting { Enabled = _guardOn.Checked, ThresholdPercent = (int)_guardPct.Value, MinFiles = s.Guard.MinFiles };
            s.Mirror = mirror;
        });
        if (!_busy) _phase.Text = "Налаштування збережено.";
    }

    private void ApplySchedule()
    {
        try
        {
            SaveMaintenanceSettings(withSchedule: true);
            if (_schedOn.Checked)
            {
                if (LocalState.TryLoadKey(_s.Repo.Config.RepoId) is null)
                {
                    LocalState.StoreKey(_s.Repo.Config.RepoId, _s.Repo.ExportMasterKey());
                    _s.Local.RememberKey = true;
                    _s.Local.Save();
                }
                Scheduler.Enable(_s.Settings.Schedule.At);
            }
            else Scheduler.Disable();
            RefreshOverview();
            UpdateMaintenanceTexts();
            var sched = _s.Settings.Schedule;
            UpdateScheduleButton();
            if (_schedOn.Checked)
                Ui.Note(this, "Автоматичний бекап увімкнено", $"Бекап робитиметься {sched.Describe()}. Наступний — {HumanNext(sched.NextSlot(DateTime.Now))}.\n\n" +
                    "Тримати програму відкритою не треба. Якщо комп'ютер у цей час буде вимкнено, бекап почнеться після входу в Windows.");
            else _phase.Text = "Автоматичний бекап вимкнено. Копії робитимуться лише кнопкою «Зробити бекап зараз».";
        }
        catch (InvalidOperationException ex) { Ui.Error(this, "Не вдалося змінити розклад: " + ex.Message); }
    }

    private void ChangePassword()
    {
        using var f = new PasswordForm(_s.Repo.ChangePassword);
        if (f.ShowDialog(this) == DialogResult.OK)
            Ui.Note(this, "Пароль змінено", "Ключ відновлення лишився тим самим.");
    }

    // ───────────── операції ─────────────

    internal void StartBackup()
    {
        if (_s.Settings.Sources.Count(x => x.Enabled) == 0)
        {
            if (Ui.Ask(this, "Спершу оберіть, що зберігати", "У списку «Мої файли» ще немає жодної теки з галочкою.", "Обрати теки")) Go(PageId.Files);
            return;
        }
        int sourcesBefore = _s.Settings.Sources.Count;
        RunOp("Бекап", (p, ct) =>
        {
            var snap = _s.Backup(p, ct);
            return (snap.IsComplete
                ? $"Бекап готовий: збережено {snap.FileCount:N0} {Plural(snap.FileCount, "файл", "файли", "файлів")}, нового {Format.Bytes(snap.NewBytes)}."
                : $"Бекап зроблено, але {snap.Errors.Count:N0} {Plural(snap.Errors.Count, "файл", "файли", "файлів")} пропущено: їх не вдалося прочитати. Які саме — у журналі.")
                + (_s.LastGuard is { Suspicious: true } ? " Увага: змінилося підозріло багато файлів — подивіться «Головну»." : "");
        }, afterOk: () =>
        {
            _snapList.Items.Clear();
            if (Page == PageId.Restore) LoadSnapshots();
            if (_s.Settings.Sources.Count != sourcesBefore) FillGrid(); // бекап сам додав знайдене автопошуком
        });
    }

    private void StartRestore(string filter)
    {
        if (_openSnap is null) { Ui.Note(this, "Оберіть дату", "Спершу оберіть ліворуч дату, з якої відновити."); return; }
        StartRestore(_openSnap, filter);
    }

    private void StartRestore(Snapshot snap, string filter)
    {
        if (_busy) { Ui.Note(this, "Зачекайте", "Зараз триває інша операція. Відновити можна, щойно вона завершиться."); return; }
        var when = snap.TimeUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
        using var d = new FolderBrowserDialog { Description = $"Куди покласти файли з копії від {when} (краще нова порожня тека)", UseDescriptionForTitle = true };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        var what = (filter.Length == 0 ? "усе" : $"«{filter}»") + $" з копії від {when}";
        RunOp("Відновлення", (p, ct) =>
        {
            var r = _s.Restore(snap, d.SelectedPath, filter, ExistingFileMode.Skip, p, ct);
            return r.Ok
                ? $"Відновлено {what}: {r.Files:N0} {Plural(r.Files, "файл", "файли", "файлів")}, кожен звірено з копією." + (r.Skipped > 0 ? $" Уже були в теці й не змінені: {r.Skipped:N0}." : "")
                : $"Відновлено з помилками: {r.Errors.Count}. Перша: {r.Errors[0].Path}: {r.Errors[0].Message}";
        }, afterOk: () =>
        {
            Process.Start("explorer.exe", d.SelectedPath);
            OfferAssemble(d.SelectedPath);
        });
    }

    /// <summary>У відновленому є проєкти, збережені посиланням на GitHub: зібрати їх одразу чи колись потім.</summary>
    private async void OfferAssemble(string folder)
    {
        List<string> links;
        try { links = await this.OffUi(() => Core.Git.GitAssembler.Find(folder)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppendLog("Не вдалося пошукати проєкти з GitHub: " + ex.Message); return; }
        if (links.Count == 0 || IsDisposed) return;
        var names = string.Join("\n", links.Take(8).Select(l => "  • " + Path.GetFileName(l))) + (links.Count > 8 ? $"\n  …і ще {links.Count - 8}" : "");
        if (!Ui.Ask(this, "Зібрати проєкти з GitHub?",
                $"Ці проєкти збережено посиланням: у копії — лише те, чого немає на GitHub.\n\n{names}\n\nЗібрати їх зараз? Потрібні інтернет і Git; GitHub може попросити увійти. " +
                "Відновлені файли не зміняться. Зібрати можна й пізніше — у теці кожного проєкту є файл «ЯК ЗІБРАТИ».", "Зібрати", "Пізніше")) return;
        RunOp("Збирання проєктів з GitHub", (p, ct) =>
        {
            var r = AssembleCommand.All(folder, interactive: true, p.Info, ct);
            return r.Failed == 0
                ? $"Зібрано {r.Done} {Plural(r.Done, "проєкт", "проєкти", "проєктів")} з GitHub."
                : $"Зібрано проєктів: {r.Done}, не вдалося: {r.Failed}. Причини — у журналі; відновлені файли на місці.";
        });
    }

    internal void RunOp(string title, Func<BackupProgress, CancellationToken, string> work, Action? afterOk = null)
    {
        if (_busy) return;
        _busy = true;
        foreach (var c in _lockWhileBusy) c.Enabled = false;
        _progress = new BackupProgress();
        _cts = new CancellationTokenSource();
        _cancel.Enabled = _cancel.Visible = true;
        _bar.Value = 0;
        _bar.Visible = _details.Visible = _current.Visible = true;
        _phase.Text = title + "…";
        AppendLog($"──── {title} ────");
        _clock.Restart();
        _readRate = new();
        _upRate = new();
        _timer.Start();
        var p = _progress;
        var ct = _cts.Token;
        _ = Finish(this.OffUi(() => work(p, ct)));

        async Task Finish(Task<string> job)
        {
            string? result = null;
            Exception? error = null;
            try { result = await job; }
            catch (Exception ex) { error = ex; }
            _timer.Stop();
            PumpProgress();
            _busy = false;
            foreach (var c in _lockWhileBusy) c.Enabled = true;
            UpdateRestoreButton();
            _cancel.Enabled = _cancel.Visible = false;
            _bar.Visible = _details.Visible = _current.Visible = false; // лишається один рядок — підсумок
            SaveIfEdited(); // правки списку, зроблені під час операції
            if (error is OperationCanceledException)
            {
                _phase.Text = title + ": зупинено.";
            }
            else if (error is not null)
            {
                Log.Write($"{title}: {error}");
                _phase.Text = title + ": не вдалося.";
                AppendLog("ПОМИЛКА: " + error.Message);
                Ui.Error(this, error.Message);
            }
            else
            {
                _phase.Text = result!;
                AppendLog(result!);
                afterOk?.Invoke();
            }
            RefreshOverview();
            RefreshReceive();
            UpdateMaintenanceTexts();
        }
    }

    private void PumpProgress()
    {
        var p = _progress;
        if (p is null) return;
        while (p.Log.TryDequeue(out var line)) AppendLog(line);
        long total = Math.Max(1, Interlocked.Read(ref p.BytesTotal));
        long done = Interlocked.Read(ref p.BytesDone), uploaded = Interlocked.Read(ref p.BytesUploaded);
        // Етапи без обсягу (наявність файлів сховища, заголовки пакетів) рухають смугу кількістю файлів —
        // інакше вона стоїть на нулі всю перевірку.
        long filesTotal = Interlocked.Read(ref p.FilesTotal);
        int bar = Interlocked.Read(ref p.BytesTotal) > 0 ? (int)(done * 1000 / total)
                : filesTotal > 0 ? (int)(Interlocked.Read(ref p.FilesDone) * 1000 / filesTotal) : 0;
        bar = Math.Clamp(bar, 0, 1000);
        if (_bar.Value != bar) _bar.Value = bar;
        // Завжди два рядки: перший — скільки зроблено і скільки лишилось, другий — подробиці. Короткі, щоб не переносились.
        var line1 = $"Файлів {Interlocked.Read(ref p.FilesDone):N0} з {filesTotal:N0}   •   {Format.Bytes(done)} з {Format.Bytes(Interlocked.Read(ref p.BytesTotal))}";
        var parts = new List<string> { $"нового {Format.Bytes(Interlocked.Read(ref p.BytesNew))}", $"записано {Format.Bytes(uploaded)}" };
        if (Interlocked.Read(ref p.Errors) is > 0 and var bad) parts.Add($"пропущено файлів {bad:N0}");
        if (_busy)
        {
            // Швидкість за останні 20 с і оцінка залишку. Під час першого бекапу читання впирається у вивантаження,
            // тож оцінка за швидкістю обробки чесно включає і час на хмару.
            var sec = _clock.Elapsed.TotalSeconds;
            _readRate.Add(sec, done);
            _upRate.Add(sec, uploaded);
            if (_readRate.PerSecond > 0) parts.Add("читання " + RateMeter.Speed(_readRate.PerSecond));
            if (_upRate.PerSecond > 0) parts.Add("запис " + RateMeter.Speed(_upRate.PerSecond));
            if (RateMeter.Eta(Interlocked.Read(ref p.BytesTotal) - done, _readRate.PerSecond) is { } eta) line1 += "   •   лишилось " + RateMeter.Human(eta);
        }
        var text = line1 + Environment.NewLine + string.Join("   •   ", parts);
        if (_details.Text != text) _details.Text = text; // не перемальовувати, якщо нічого не змінилось
        var color = Interlocked.Read(ref p.Errors) > 0 ? Ui.Warn : Ui.Muted;
        if (_details.ForeColor != color) _details.ForeColor = color;
        var cur = _busy ? p.CurrentFile : "";
        if (_current.Text != cur) _current.Text = cur;
        if (_busy && _phase.Text != p.Phase) _phase.Text = p.Phase;
    }

    private void AppendLog(string line)
    {
        _log.AppendText(line + Environment.NewLine);
        if (_log.TextLength > 2_000_000) _log.Text = _log.Text[^1_000_000..];
    }

    // ───────────── версії ─────────────

    private void LoadSnapshots()
    {
        _snapList.Items.Clear();
        _tree.Nodes.Clear();
        _openSnap = null;
        _snapErrors.Visible = false;
        UpdateRestoreButton();
        List<string> names;
        try
        {
            // Версії, які дописав бекап за розкладом, поки вікно було відкрите. Не посеред операції цього вікна:
            // перелік, знятий до її запису, затер би щойно записаний файл у кеші.
            if (!_busy) _s.Repo.Storage.Refresh();
            names = Snapshot.List(_s.Repo);
        }
        catch (IOException ex) { Ui.Error(this, "Сховище недоступне: " + ex.Message); return; }
        foreach (var n in Enumerable.Reverse(names))
            _snapList.Items.Add(new ListViewItem([Snapshot.TimeFromName(n).ToLocalTime().ToString("dd.MM.yyyy HH:mm"), "…", "", ""]) { Tag = n });
        if (_snapList.Items.Count == 0) _tree.Nodes.Add("Копій ще немає — зробіть перший бекап на «Головній».");
        else _snapList.Items[0].Selected = true; // найновіша — одразу відкрита
        _ = ShowOrigins(names);
    }

    /// <summary>Якщо в сховищі версії кількох ПК — показати, чия яка. Уперше це читання знімків, тому у фоні.</summary>
    private async Task ShowOrigins(List<string> names)
    {
        Dictionary<string, Origin?> whose;
        try
        {
            whose = await this.OffUi(() => { var d = names.ToDictionary(n => n, n => Origins.Of(_s.Repo, n)); _s.SaveOrigins(); return d; });
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException) { Log.Write("Чиї версії — не дізнались: " + ex.Message); return; }
        if (IsDisposed) return;
        var several = whose.Values.Where(o => o is not null && !o.Equals(Origins.Gone)).Distinct().Count() > 1;
        foreach (ListViewItem i in _snapList.Items)
            if (whose.TryGetValue((string)i.Tag!, out var o)) i.SubItems[3].Text = o is null || o.Equals(Origins.Gone) ? "?" : o.Equals(Origin.Here) ? "цей" : o.Host;
        ShowOriginColumn(several);
    }

    private async Task OpenSelectedSnapshot()
    {
        if (_snapList.SelectedItems.Count == 0) return;
        var item = _snapList.SelectedItems[0];
        var name = (string)item.Tag!;
        _tree.Nodes.Clear();
        _tree.Nodes.Add("Завантаження…");
        UpdateRestoreButton();
        Snapshot snap;
        try { snap = await LoadSnap(name); }
        catch (Exception ex) when (ex is IOException or Core.Crypto.TamperedException or InvalidDataException)
        { _tree.Nodes.Clear(); Ui.Error(this, $"Копія {name} не читається: {ex.Message}"); return; }
        if (_snapList.SelectedItems.Count == 0 || (string)_snapList.SelectedItems[0].Tag! != name) return;
        _openSnap = snap;
        item.SubItems[1].Text = snap.FileCount.ToString("N0");
        item.SubItems[2].Text = Format.Bytes(snap.TotalBytes);
        _snapErrors.Visible = !snap.IsComplete;
        _snapErrors.Text = $"Пропущені файли ({snap.Errors.Count:N0})";

        _children = new Dictionary<string, List<SnapshotEntry>>(StringComparer.Ordinal);
        foreach (var e in snap.Entries)
        {
            var slash = e.Path.LastIndexOf('/');
            var parent = slash < 0 ? "" : e.Path[..slash];
            if (!_children.TryGetValue(parent, out var list)) _children[parent] = list = [];
            list.Add(e);
        }
        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        AddChildren(_tree.Nodes, "");
        _tree.EndUpdate();
        UpdateRestoreButton();
    }

    private void AddChildren(TreeNodeCollection nodes, string parent)
    {
        if (!_children.TryGetValue(parent, out var list)) return;
        foreach (var e in list.OrderBy(e => e.Type == EntryType.Directory ? 0 : 1).ThenBy(e => e.Path, StringComparer.CurrentCultureIgnoreCase))
        {
            var name = e.Path[(e.Path.LastIndexOf('/') + 1)..];
            var node = new TreeNode(e.Type == EntryType.Directory ? name : $"{name}   ({Format.Bytes(e.Size)}, {e.ModifiedUtc.ToLocalTime():dd.MM.yyyy HH:mm})")
            {
                Tag = e.Path, ImageIndex = e.Type == EntryType.Directory ? 0 : 1, SelectedImageIndex = e.Type == EntryType.Directory ? 0 : 1,
            };
            if (e.Type == EntryType.Directory && _children.ContainsKey(e.Path)) node.Nodes.Add(new TreeNode("…") { Tag = null });
            nodes.Add(node);
        }
    }

    private void ExpandNode(TreeNode node)
    {
        if (node.Nodes.Count == 1 && node.Nodes[0].Tag is null)
        {
            _tree.BeginUpdate();
            node.Nodes.Clear();
            AddChildren(node.Nodes, (string)node.Tag!);
            _tree.EndUpdate();
        }
    }

    private async Task<Snapshot> LoadSnap(string name)
    {
        if (_snapCache.TryGetValue(name, out var s)) return s;
        s = await this.OffUi(() => Snapshot.Load(_s.Repo, name));
        _snapCache[name] = s;
        return s;
    }

    /// <summary>Порівняти дві версії і, якщо людина вибрала файл, відновити його з попередньої.</summary>
    private async Task ShowDiff(string olderName, string newerName)
    {
        Snapshot older, newer;
        var was = Cursor;
        Cursor = Cursors.WaitCursor;
        try { older = await LoadSnap(olderName); newer = await LoadSnap(newerName); }
        catch (Exception ex) when (ex is IOException or Core.Crypto.TamperedException or InvalidDataException)
        { Ui.Error(this, "Версія не читається: " + ex.Message); return; }
        finally { Cursor = was; }
        using var f = new DiffForm(older, newer);
        if (f.ShowDialog(this) == DialogResult.OK && f.RestorePath is { } path) StartRestore(f.Older, path);
    }

    private async Task ShowSelectedDiff()
    {
        if (_snapList.SelectedItems.Count == 0) { Ui.Note(this, "Оберіть дату", "Оберіть дату ліворуч — її буде порівняно з попередньою."); return; }
        var name = (string)_snapList.SelectedItems[0].Tag!;
        string? older;
        try { older = await this.OffUi(() => Origins.Previous(_s.Repo, name)); }
        catch (Exception ex) when (ex is IOException or HttpRequestException) { Ui.Error(this, "Сховище недоступне: " + ex.Message); return; }
        if (older is null)
        {
            Ui.Note(this, "Порівняти нема з чим", "Це найперша копія цього комп'ютера. Оберіть новішу або зачекайте наступного бекапу.");
            return;
        }
        await ShowDiff(older, name);
    }

    private async Task ShowGuardDiff()
    {
        if (_s.ActiveGuard is not { } g) return;
        await ShowDiff(g.Previous, g.Snapshot);
    }

    private async Task SearchAllVersions()
    {
        List<Snapshot> all;
        var was = Cursor;
        Cursor = Cursors.WaitCursor;
        _phase.Text = "Читаю всі версії для пошуку…";
        try
        {
            var names = await this.OffUi(() => Snapshot.List(_s.Repo));
            all = [];
            foreach (var n in names) all.Add(await LoadSnap(n));
        }
        catch (Exception ex) when (ex is IOException or Core.Crypto.TamperedException or InvalidDataException)
        { Ui.Error(this, "Не вдалося прочитати версії: " + ex.Message); return; }
        finally { Cursor = was; if (!_busy) _phase.Text = "Готовий до роботи"; }
        if (all.Count == 0) { Ui.Note(this, "Копій ще немає", "Спершу зробіть бекап на «Головній»."); return; }
        using var f = new SearchForm(all, _search.Text);
        if (f.ShowDialog(this) == DialogResult.OK && f.Selected is { } sel) StartRestore(sel.Snap, sel.Path);
    }

    private void ShowSnapErrors()
    {
        if (_openSnap is null) return;
        using var f = new TextForm("Пропущені файли", "Ці файли не вдалося прочитати під час бекапу. Найчастіше їх тримала відкритими інша програма; наступного разу вони збережуться.",
            string.Join(Environment.NewLine, _openSnap.Errors.Select(e => $"{e.Path}: {e.Message}")));
        f.ShowDialog(this);
    }

    // ───────────── оновлення програми ─────────────

    private void CheckForUpdates(bool manual)
    {
        if (_checkingUpdate) return;
        _checkingUpdate = true;
        if (manual) _updateStatus.Text = "Перевіряю…";
        this.OffUi(UpdateFlow.Check).ContinueWith(t =>
        {
            _checkingUpdate = false;
            if (IsDisposed) return;
            if (t.Exception is { } ex)
            {
                var msg = ex.InnerException?.Message ?? ex.Message;
                // Без мережі чи з GitHub недоступним — не привід для вікна з помилкою; але в журнал — завжди.
                Log.Write("Перевірка оновлення: " + msg);
                if (manual) _updateStatus.Text = "Не вдалося перевірити: " + msg;
                return;
            }
            ShowUpdateOffer(t.Result);
            if (_offer is not null && !manual) Log.Write($"Доступне оновлення {_offer.Version.ToString(3)}.");
            if (manual)
                _updateStatus.Text = _offer is null
                    ? $"Встановлено найновішу версію ({AppInfo.Version})."
                    : $"Доступна {_offer.Version.ToString(3)} — кнопка «Оновити» на «Головній».";
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Показати (або сховати) пропозицію оновлення на «Головній». Окремо — щоб її видно було і в знімках GUI.</summary>
    internal void ShowUpdateOffer(Core.Update.UpdateOffer? offer)
    {
        _offer = offer;
        _updateCard.Visible = offer is not null;
        if (offer is not null)
            _updateText.Text = $"Вийшла нова версія Сховка — {offer.Version.ToString(3)}" +
                               (offer.Bytes > 0 ? $" ({Format.Bytes(offer.Bytes)})." : ".");
    }

    private void StartUpdate()
    {
        if (_offer is not { } offer || _busy) return;
        if (UpdateFlow.Obstacle() is { } why)
        {
            Ui.Error(this, why);
            return;
        }
        var v = offer.Version.ToString(3);
        RunOp($"Оновлення до {v}", (p, ct) =>
        {
            p.Phase = $"Завантажую Сховок {v}…";
            Interlocked.Exchange(ref p.BytesTotal, Math.Max(1, offer.Bytes));
            UpdateFlow.Stage(offer, (done, total) =>
            {
                Interlocked.Exchange(ref p.BytesTotal, Math.Max(1, total));
                Interlocked.Exchange(ref p.BytesDone, done);
            }, ct);
            p.Info($"Завантажено {Format.Bytes(offer.Bytes)}; підпис маніфесту і SHA-512 кожного файлу збіглися.");
            if (!UpdateFlow.CanWriteInstallDir())
                p.Info("Сховок у Program Files — Windows попросить дозволу адміністратора на заміну файлів.");
            p.Phase = "Перезапускаю нову версію…";
            UpdateFlow.SwapAndRestart(offer, []);
            return $"Сховок оновлено до {v} — нова версія вже запущена.";
        }, afterOk: () => BeginInvoke(() =>
        {
            // Після RunOp (він ще оновлює огляд) — закрити: нова версія вже працює і показує своє вікно.
            FormClosing -= OnClosing;
            Close();
        }));
    }

    private void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_busy) return;
        if (!Ui.Ask(this, "Операція ще триває", "Якщо закрити зараз, вона не завершиться. Уже завантажене в хмару не пропаде й удруге не завантажуватиметься.",
                "Зупинити й закрити", "Не закривати", danger: true))
        { e.Cancel = true; return; }
        _cts?.Cancel();
        e.Cancel = true;
        // Дочекатися коректного завершення (індекс записується навіть при скасуванні), потім закрити.
        var t = new System.Windows.Forms.Timer { Interval = 300 };
        t.Tick += (_, _) => { if (!_busy) { t.Stop(); FormClosing -= OnClosing; Close(); } };
        t.Start();
    }
}
