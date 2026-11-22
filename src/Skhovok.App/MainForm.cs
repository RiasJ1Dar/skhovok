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

internal sealed class MainForm : Form
{
    private readonly Session _s;
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill, Padding = new Point(14, 6) };

    // нижня панель прогресу
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Top, Height = 18, Maximum = 1000 };
    private readonly Label _phase = Ui.Text("Готовий до роботи", 10f, FontStyle.Bold);
    private readonly Label _details = Ui.Text("", color: Ui.Muted);
    private readonly Label _current = Ui.Text("", 8.5f, color: Ui.Muted);
    private readonly Button _cancel = Ui.Secondary("Скасувати");
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private BackupProgress? _progress;
    private CancellationTokenSource? _cts;
    private bool _busy;
    private readonly List<Control> _lockWhileBusy = [];

    // огляд
    private readonly StatusCard _status = new();
    private readonly Label _factStorage = Fact(), _factVersions = Fact(), _factSources = Fact(), _factSchedule = Fact(), _factCheck = Fact(), _factLast = Fact();
    private readonly Label _gdriveHint = Ui.Text("", color: Ui.Muted);
    private readonly Button _goSchedule = Ui.Secondary("Налаштувати розклад…");

    static Label Fact() { var l = Ui.Text(""); l.MaximumSize = new Size(640, 0); return l; }

    // журнал
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font("Consolas", 9f), BackColor = Color.White };

    // що зберігати
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = Color.White, BorderStyle = BorderStyle.None,
    };

    // версії
    private readonly ListView _snapList = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false };
    private readonly TreeView _tree = new() { Dock = DockStyle.Fill, HideSelection = false };
    private Snapshot? _openSnap;
    private bool _splitPlaced;
    private Dictionary<string, List<SnapshotEntry>> _children = [];

    // обслуговування
    private readonly NumericUpDown _keepLast = Num(), _keepDaily = Num(), _keepWeekly = Num(), _keepMonthly = Num(), _threads = Num(64);
    private readonly CheckBox _schedOn = new() { Text = "Робити бекап за розкладом:", AutoSize = true, Margin = new Padding(0, 8, 6, 0) };
    private readonly ComboBox _schedDay = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130, Margin = new Padding(0, 4, 6, 0) };
    private readonly CheckBox _verifyHashes = new()
    {
        Text = "Звіряти хеші всіх файлів, а не лише змінених за датою (довше, зате ловить будь-яку зміну)",
        AutoSize = true,
    };
    private static readonly (DayOfWeek? Day, string Title)[] ScheduleDays =
    [
        (DayOfWeek.Sunday, "щонеділі"), (DayOfWeek.Monday, "щопонеділка"), (DayOfWeek.Tuesday, "щовівторка"),
        (DayOfWeek.Wednesday, "щосереди"), (DayOfWeek.Thursday, "щочетверга"), (DayOfWeek.Friday, "щоп'ятниці"),
        (DayOfWeek.Saturday, "щосуботи"), (null, "щодня"),
    ];
    private readonly DateTimePicker _schedAt = new() { Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm", ShowUpDown = true, Width = 80 };
    private readonly NumericUpDown _fullEvery = Num(90);

    static NumericUpDown Num(int max = 999) => new() { Minimum = 0, Maximum = max, Width = 70 };

    public MainForm(Session session)
    {
        _s = session;
        Text = "Сховок — зашифровані резервні копії";
        Icon = AppIcon.Get();
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1100, 760);
        MinimumSize = new Size(860, 600);
        Font = new Font("Segoe UI", 9.75f);

        _tabs.TabPages.Add(BuildOverview());
        _tabs.TabPages.Add(BuildSources());
        _tabs.TabPages.Add(BuildVersions());
        _tabs.TabPages.Add(BuildMaintenance());
        var hashPage = new TabPage("Перевірка хешу") { BackColor = Color.White };
        hashPage.Controls.Add(new HashPanel(_s));
        _tabs.TabPages.Add(hashPage);
        _tabs.TabPages.Add(BuildLog());

        Controls.Add(_tabs);
        Controls.Add(BuildProgressPanel());
        _timer.Tick += (_, _) => PumpProgress();
        _tabs.SelectedIndexChanged += (_, _) => { if (_tabs.SelectedTab?.Text == "Версії" && _snapList.Items.Count == 0) LoadSnapshots(); };
        FormClosing += OnClosing;
        Shown += (_, _) =>
        {
            LoadLogTail();
            try
            {
                // У режимі знімків GUI (SKHOVOK_HOME) справжню задачу Windows не чіпаємо.
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SKHOVOK_HOME")) && Scheduler.IsOutdated())
                {
                    Scheduler.Enable(_s.Settings.Schedule.At);
                    Log.Write("Задачу розкладу оновлено до нового формату (прострочений бекап доганяється).");
                }
            }
            catch (InvalidOperationException ex) { Log.Write("Не вдалося оновити задачу розкладу: " + ex.Message); }
            RefreshOverview();
        };
    }

    // ───────────── панелі ─────────────

    private TabPage BuildLog()
    {
        var page = new TabPage("Журнал");
        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(12, 8, 12, 4) };
        top.Controls.Add(Ui.Text("Що робила програма: і в цьому вікні, і бекапи за розкладом без вікна. Повний журнал — помісячні файли на диску.", color: Ui.Muted));
        var row = Ui.Row();
        var reload = Ui.Secondary("Оновити");
        reload.Click += (_, _) => { _log.Clear(); LoadLogTail(); };
        var openFile = Ui.Secondary("Відкрити файл журналу");
        openFile.Click += (_, _) =>
        {
            if (File.Exists(Log.CurrentFile)) Process.Start(new ProcessStartInfo(Log.CurrentFile) { UseShellExecute = true });
            else Ui.Error(this, "За цей місяць записів ще немає.");
        };
        var folder = Ui.Secondary("Тека журналів");
        folder.Click += (_, _) => { Directory.CreateDirectory(LocalState.LogDir); Process.Start("explorer.exe", LocalState.LogDir); };
        row.Controls.AddRange([reload, openFile, folder]);
        top.Controls.Add(row);
        page.Controls.Add(_log);
        page.Controls.Add(top);
        return page;
    }

    /// <summary>Останні записи файлу журналу — щоб було видно й бекапи за розкладом, що йшли без вікна.</summary>
    private void LoadLogTail()
    {
        try
        {
            var files = Directory.Exists(LocalState.LogDir)
                ? Directory.GetFiles(LocalState.LogDir, "*.log").Order(StringComparer.Ordinal).TakeLast(2).ToList()
                : [];
            var lines = files.SelectMany(f => File.ReadAllLines(f)).TakeLast(300).ToList();
            AppendLog(lines.Count == 0 ? "Журнал порожній: програма ще нічого не робила." : $"──── Останні записи журналу ({lines.Count}) ────");
            foreach (var l in lines) AppendLog(l);
            AppendLog("──── Далі — що відбувається в цьому вікні ────");
        }
        catch (IOException ex) { AppendLog("Журнал не читається: " + ex.Message); }
    }

    private Control BuildProgressPanel()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 2, Padding = new Padding(14, 8, 14, 10), BackColor = Ui.AccentSoft };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var col = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1 };
        col.Controls.Add(_phase);
        col.Controls.Add(_bar);
        col.Controls.Add(_details);
        col.Controls.Add(_current);
        _current.AutoEllipsis = true;
        _current.AutoSize = false;
        _current.Dock = DockStyle.Fill;
        _current.Height = 20;
        _details.Visible = _current.Visible = false; // порожні рядки не займають місця, поки нічого не йде
        panel.Controls.Add(col, 0, 0);
        _cancel.Enabled = false;
        _cancel.Visible = false; // видно лише під час операції
        _cancel.Click += (_, _) => { _cts?.Cancel(); _cancel.Enabled = false; _phase.Text = "Скасовую…"; };
        panel.Controls.Add(_cancel, 1, 0);
        return panel;
    }

    private TabPage BuildOverview()
    {
        var page = new TabPage("Огляд") { BackColor = Color.White, AutoScroll = true };
        var col = Ui.Column();
        col.Dock = DockStyle.Top;
        col.Controls.Add(_status);

        var row = Ui.Row();
        var backup = Ui.Primary("Зробити бекап зараз");
        backup.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
        backup.Click += (_, _) => StartBackup();
        var quick = Ui.Secondary("Швидка перевірка");
        quick.Click += (_, _) => RunOp("Швидка перевірка", (p, ct) => Summ(_s.Check(false, p, ct)));
        var open = Ui.Secondary(StorageLocation.IsDrive(_s.Local.RepoPath) ? "Відкрити Google Drive" : "Відкрити теку сховища");
        open.Click += (_, _) =>
        {
            if (StorageLocation.IsDrive(_s.Local.RepoPath)) Process.Start(new ProcessStartInfo("https://drive.google.com/drive/my-drive") { UseShellExecute = true });
            else Process.Start("explorer.exe", _s.Local.RepoPath);
        };
        _goSchedule.Click += (_, _) => _tabs.SelectedTab = _tabs.TabPages.Cast<TabPage>().First(t => t.Text == "Обслуговування");
        row.Controls.AddRange([backup, quick, open, _goSchedule]);
        _lockWhileBusy.AddRange([backup, quick]);
        col.Controls.Add(row);

        // Факти: назва ліворуч, значення праворуч.
        var facts = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 14, 0, 6) };
        facts.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));
        facts.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foreach (var (name, value) in new (string, Label)[]
        {
            ("Сховище", _factStorage), ("Останній бекап", _factLast), ("Версії", _factVersions),
            ("Теки", _factSources), ("Розклад", _factSchedule), ("Перевірка", _factCheck),
        })
        {
            facts.Controls.Add(Ui.Text(name, color: Ui.Muted));
            facts.Controls.Add(value);
        }
        col.Controls.Add(facts);
        col.Controls.Add(_gdriveHint);
        col.Controls.Add(Ui.Text("Шифрування: ДСТУ 7624 «Калина-512» → AES-256, автентичність HMAC-SHA512, цілісність файлів ДСТУ 7564 «Купина-512». " +
                                 "Без пароля чи ключа відновлення копії не прочитає ніхто, зокрема й Google.", 8.75f, color: Ui.Muted));
        page.Controls.Add(col);
        return page;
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

    private TabPage BuildSources()
    {
        var page = new TabPage("Що зберігати");
        _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "on", HeaderText = "Так", FillWeight = 6 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "name", HeaderText = "Назва (тека у версіях)", FillWeight = 22 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "path", HeaderText = "Шлях", FillWeight = 34, ReadOnly = true });
        var prof = new DataGridViewComboBoxColumn { Name = "profile", HeaderText = "Що пропускати", FillWeight = 16, FlatStyle = FlatStyle.Flat };
        prof.Items.AddRange(ProfileNames.Values.Cast<object>().ToArray());
        _grid.Columns.Add(prof);
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "excl", HeaderText = "Ще винятки (через ;)", FillWeight = 22 });
        FillGrid();

        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(12, 8, 12, 4) };
        top.Controls.Add(Ui.Text("«Документи» — зберігається все. «Код» — без node_modules, target, bin, obj, .venv та інших проміжних файлів збірки. " +
                                 "«Агент» — без плагінів, кешів і файлів входу (.credentials.json, auth.json). Винятки: ім'я («*.tmp») або шлях від теки («vendor/winapi*»).", color: Ui.Muted));
        var row = Ui.Row();
        var add = Ui.Secondary("Додати теку…");
        add.Click += (_, _) => AddSource();
        var del = Ui.Secondary("Прибрати вибрану");
        del.Click += (_, _) => { foreach (DataGridViewRow r in _grid.SelectedRows) _grid.Rows.Remove(r); };
        var save = Ui.Primary("Зберегти зміни");
        save.Click += (_, _) => SaveSources();
        row.Controls.Add(add);
        row.Controls.Add(del);
        row.Controls.Add(save);
        top.Controls.Add(row);
        _lockWhileBusy.Add(save);
        page.Controls.Add(_grid);
        page.Controls.Add(top);
        return page;
    }

    private static readonly Dictionary<SourceProfile, string> ProfileNames = new()
    {
        [SourceProfile.Documents] = "Документи (все)",
        [SourceProfile.Code] = "Код (без збірки)",
        [SourceProfile.Agent] = "Агент (без кешів)",
    };

    private void FillGrid()
    {
        _grid.Rows.Clear();
        foreach (var src in _s.Settings.Sources)
            _grid.Rows.Add(src.Enabled, src.Name, src.Path, ProfileNames[src.Profile], string.Join("; ", src.ExtraExcludes));
    }

    private void AddSource()
    {
        using var d = new FolderBrowserDialog { Description = "Тека, яку зберігати", UseDescriptionForTitle = true };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        var name = Path.GetFileName(d.SelectedPath.TrimEnd('\\'));
        if (string.IsNullOrEmpty(name)) name = d.SelectedPath.Replace(":", "").Replace("\\", "");
        _grid.Rows.Add(true, name, d.SelectedPath, ProfileNames[SourceProfile.Documents], "");
    }

    private void SaveSources()
    {
        var list = new List<SourceSetting>();
        foreach (DataGridViewRow r in _grid.Rows)
        {
            var name = (r.Cells["name"].Value as string ?? "").Trim();
            if (name.Length == 0 || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
            { Ui.Error(this, $"Недопустима назва «{name}»: не можна порожню і символи / \\ : * ? \" < > |"); return; }
            list.Add(new SourceSetting
            {
                Enabled = r.Cells["on"].Value is true,
                Name = name,
                Path = r.Cells["path"].Value as string ?? "",
                Profile = ProfileNames.FirstOrDefault(kv => kv.Value == r.Cells["profile"].Value as string, new(SourceProfile.Documents, "")).Key,
                ExtraExcludes = (r.Cells["excl"].Value as string ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            });
        }
        var dup = list.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) { Ui.Error(this, $"Назва «{dup.Key}» повторюється — у версіях теки змішались би."); return; }
        var s = _s.Settings.Clone();
        s.Sources = list;
        _s.UpdateSettings(s);
        _phase.Text = $"Збережено: {list.Count(x => x.Enabled)} тек увімкнено.";
    }

    private TabPage BuildVersions()
    {
        var page = new TabPage("Версії");
        _snapList.Columns.Add("Дата", 140);
        _snapList.Columns.Add("Файлів", 70, HorizontalAlignment.Right);
        _snapList.Columns.Add("Обсяг", 85, HorizontalAlignment.Right);
        _snapList.Columns.Add("Нового", 85, HorizontalAlignment.Right);
        _snapList.Columns.Add("Стан", 95);
        _snapList.SelectedIndexChanged += async (_, _) => await OpenSelectedSnapshot();
        _tree.BeforeExpand += (_, e) => ExpandNode(e.Node!);

        var split = new SplitContainer { Dock = DockStyle.Fill };
        // SplitterDistance можна ставити лише коли контейнер уже має справжню ширину.
        split.SizeChanged += (_, _) => { if (split.Width > 700 && !_splitPlaced) { split.SplitterDistance = 520; _splitPlaced = true; } };
        split.Panel1.Controls.Add(_snapList);
        split.Panel2.Controls.Add(_tree);

        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(12, 8, 12, 4) };
        top.Controls.Add(Ui.Text("Оберіть дату ліворуч, потім теку чи файл праворуч. Відновлення ніколи не перезаписує наявні файли — відновлюйте в нову теку.", color: Ui.Muted));
        var row = Ui.Row();
        var refresh = Ui.Secondary("Оновити список");
        refresh.Click += (_, _) => LoadSnapshots();
        var restoreSel = Ui.Primary("Відновити вибране…");
        restoreSel.Click += (_, _) => StartRestore(_tree.SelectedNode?.Tag as string ?? "");
        var restoreAll = Ui.Secondary("Відновити весь знімок…");
        restoreAll.Click += (_, _) => StartRestore("");
        var errors = Ui.Secondary("Помилки знімка");
        errors.Click += (_, _) => ShowSnapErrors();
        row.Controls.AddRange([refresh, restoreSel, restoreAll, errors]);
        _lockWhileBusy.AddRange([restoreSel, restoreAll]);
        top.Controls.Add(row);
        page.Controls.Add(split);
        page.Controls.Add(top);
        return page;
    }

    private TabPage BuildMaintenance()
    {
        var page = new TabPage("Обслуговування") { BackColor = Color.White, AutoScroll = true };
        var col = Ui.Column();
        col.Dock = DockStyle.Top; // з Fill сторінка не прокручується і нижні рядки обрізаються

        // ── Розклад — найважливіше, тому першим ──
        col.Controls.Add(Ui.Text("Розклад", 12f, FontStyle.Bold));
        col.Controls.Add(Ui.Text("Через Планувальник завдань Windows, від вашого користувача, без прав адміністратора. " +
            "Пропущений бекап (ПК був вимкнений, не було мережі, збій) робиться при першій можливості: після входу в Windows або протягом 2 годин.", color: Ui.Muted));
        _schedOn.Checked = Scheduler.IsEnabled();
        _schedAt.Value = DateTime.Today.Add(_s.Settings.Schedule.At.ToTimeSpan());
        _schedDay.Items.AddRange(ScheduleDays.Select(d => (object)d.Title).ToArray());
        _schedDay.SelectedIndex = Math.Max(0, Array.FindIndex(ScheduleDays, d => d.Day == _s.Settings.Schedule.Day));
        _verifyHashes.Checked = _s.Settings.Schedule.VerifyHashes;
        var r4 = Ui.Row();
        var applySched = Ui.Primary("Застосувати розклад");
        applySched.Click += (_, _) => ApplySchedule();
        r4.Controls.AddRange([_schedOn, _schedDay, Ui.Text("о"), _schedAt, applySched]);
        col.Controls.Add(r4);
        col.Controls.Add(_verifyHashes);
        var r4b = Ui.Row();
        _fullEvery.Value = Math.Clamp(_s.Settings.Schedule.FullCheckDays, 0, 90);
        r4b.Controls.Add(Ui.Text("Повна перевірка сховища (із завантаженням) раз на"));
        r4b.Controls.Add(_fullEvery);
        r4b.Controls.Add(Ui.Text("днів (0 — ніколи)"));
        col.Controls.Add(r4b);
        col.Controls.Add(_schedStatus);

        // ── Версії ──
        col.Controls.Add(Ui.Text("Скільки версій тримати", 12f, FontStyle.Bold));
        var ret = _s.Settings.Retention;
        _keepLast.Value = ret.KeepLast; _keepDaily.Value = ret.KeepDaily; _keepWeekly.Value = ret.KeepWeekly; _keepMonthly.Value = ret.KeepMonthly;
        _threads.Value = Math.Clamp(_s.Settings.Threads, 0, 64);
        var r2 = Ui.Row();
        foreach (var (label, num) in new (string, NumericUpDown)[] { ("останніх:", _keepLast), ("щоденних:", _keepDaily), ("щотижневих:", _keepWeekly), ("щомісячних:", _keepMonthly) })
        {
            r2.Controls.Add(Ui.Text(label));
            r2.Controls.Add(num);
        }
        col.Controls.Add(r2);
        col.Controls.Add(_retentionText);
        var r3 = Ui.Row();
        var prune = Ui.Secondary("Почистити старі версії зараз");
        prune.Click += (_, _) =>
        {
            SaveMaintenanceSettings();
            if (MessageBox.Show(this, $"{_s.Settings.Retention.Describe()}\n\nВидалити решту версій і дані, на які посилались лише вони? Це незворотно.", "Чистка", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK)
                RunOp("Чистка", (p, ct) => { var r = _s.Prune(p, ct); return $"Видалено знімків {r.SnapshotsRemoved}, пакетів {r.PacksRemoved}, перепаковано {r.PacksRepacked}, звільнено {Format.Bytes(r.BytesFreed)}."; });
        };
        r3.Controls.Add(prune);
        r3.Controls.Add(Ui.Text("Після бекапу за розкладом чистка робиться сама; ця кнопка ще й перепаковує — звільняє більше місця.", color: Ui.Muted));
        col.Controls.Add(r3);

        // ── Перевірка ──
        col.Controls.Add(Ui.Text("Перевірка сховища", 12f, FontStyle.Bold));
        col.Controls.Add(Ui.Text("Швидка — чи всі файли бекапу на місці і (для Google Drive) чи збігаються з MD5, який порахував Google; без завантаження. " +
                                 "Повна — завантажує кожен файл сховища, звіряє SHA-256 із записаним у момент бекапу і розшифровує кожен блок. " +
                                 "Займає час і трафік, як усе сховище.", color: Ui.Muted));
        var r1 = Ui.Row();
        var quick = Ui.Secondary("Швидка перевірка");
        quick.Click += (_, _) => RunOp("Швидка перевірка", (p, ct) => Summ(_s.Check(false, p, ct)));
        var full = Ui.Secondary("Повна перевірка");
        full.Click += (_, _) => RunOp("Повна перевірка", (p, ct) => Summ(_s.Check(true, p, ct)));
        var record = Ui.Secondary("Записати суми наявних файлів");
        record.Click += (_, _) => RunOp("Запис сум", (p, ct) => $"Додано в SHA256SUMS/MD5SUMS файлів: {_s.RecordSums(p, ct):N0}.");
        r1.Controls.AddRange([quick, full, record]);
        col.Controls.Add(r1);

        // Числа й прапорці зберігаються одразу; розклад у Windows — лише кнопкою «Застосувати розклад».
        foreach (var n in new[] { _keepLast, _keepDaily, _keepWeekly, _keepMonthly, _fullEvery, _threads })
            n.ValueChanged += (_, _) => { SaveMaintenanceSettings(); UpdateMaintenanceTexts(); };
        _verifyHashes.CheckedChanged += (_, _) => { SaveMaintenanceSettings(); UpdateMaintenanceTexts(); };
        UpdateMaintenanceTexts();

        col.Controls.Add(Ui.Text("Безпека", 12f, FontStyle.Bold));
        var r5 = Ui.Row();
        var changePw = Ui.Secondary("Змінити пароль…");
        changePw.Click += (_, _) => ChangePassword();
        var forget = Ui.Secondary("Забути ключ на цьому ПК");
        forget.Click += (_, _) =>
        {
            LocalState.ForgetKey(_s.Repo.Config.RepoId);
            _s.Local.RememberKey = false;
            _s.Local.Save();
            MessageBox.Show(this, "Ключ видалено з цього ПК. Наступного разу програма спитає пароль. Бекап за розкладом не працюватиме, доки ключ не збережено знову.", "Сховок");
        };
        var logs = Ui.Secondary("Тека журналів");
        logs.Click += (_, _) => { Directory.CreateDirectory(LocalState.LogDir); Process.Start("explorer.exe", LocalState.LogDir); };
        r5.Controls.AddRange([changePw, forget, logs]);
        col.Controls.Add(r5);

        var r6 = Ui.Row();
        r6.Controls.Add(Ui.Text("Потоків шифрування (0 — усі ядра):"));
        r6.Controls.Add(_threads);
        col.Controls.Add(r6);

        _lockWhileBusy.AddRange([quick, full, prune, changePw, applySched]);
        page.Controls.Add(col);
        return page;
    }

    private readonly Label _schedStatus = Ui.Text("", color: Ui.Muted);
    private readonly Label _retentionText = Ui.Text("", color: Ui.Muted);

    private void UpdateMaintenanceTexts()
    {
        var sched = _s.Settings.Schedule;
        var last = _s.Local.LastBackupOk()?.ToLocalTime();
        var fc = _s.Local.LastFullCheck(_s.Repo.Config.RepoId)?.ToLocalTime();
        _schedStatus.Text =
            (Scheduler.IsEnabled() ? $"Зараз: {sched.Describe()}, наступний — {HumanNext(sched.NextSlot(DateTime.Now))}. " : "Зараз розклад вимкнено. ") +
            (last is { } l ? $"Останній вдалий бекап — {Human(l)}" + (sched.BackupDue(l, DateTime.Now) ? " (ПРОСТРОЧЕНО)" : "") + ". " : "Вдалого бекапу з цього ПК ще не було. ") +
            (fc is { } f ? $"Остання повна перевірка — {Human(f)}." : "Повної перевірки ще не було.");
        _retentionText.Text = _s.Settings.Retention.Describe();
    }

    private static string Summ(Core.Maintenance.CheckResult r) =>
        (r.Ok ? $"Сховище в порядку: знімків {r.Snapshots}, пакетів {r.Packs}, блоків {r.Chunks:N0}" +
                (r.FilesHashed > 0 ? $", файлів звірено за SHA-256: {r.FilesHashed:N0}." : ".")
              : $"Знайдено проблем: {r.Problems.Count}. Перша: {r.Problems[0]} (усі — у журналі).")
        + (r.Unrecorded > 0 ? $" Файлів без запису в SHA256SUMS: {r.Unrecorded} — «Записати суми наявних файлів»." : "");

    /// <summary>
    /// Зберегти числа й прапорці вкладки. День, час і ввімкнення розкладу — лише з <paramref name="withSchedule"/>
    /// (кнопка «Застосувати розклад»): інакше день почав би діяти, а задача у Windows лишилась старою.
    /// </summary>
    private void SaveMaintenanceSettings(bool withSchedule = false)
    {
        var s = _s.Settings.Clone();
        s.Retention = new RetentionPolicy { KeepLast = (int)_keepLast.Value, KeepDaily = (int)_keepDaily.Value, KeepWeekly = (int)_keepWeekly.Value, KeepMonthly = (int)_keepMonthly.Value };
        s.Threads = (int)_threads.Value;
        var old = _s.Settings.Schedule;
        s.Schedule = new ScheduleSetting
        {
            Enabled = withSchedule ? _schedOn.Checked : old.Enabled,
            Time = withSchedule ? _schedAt.Value.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) : old.Time,
            Day = withSchedule ? ScheduleDays[Math.Max(0, _schedDay.SelectedIndex)].Day : old.Day,
            VerifyHashes = _verifyHashes.Checked,
            FullCheckDays = (int)_fullEvery.Value,
        };
        _s.UpdateSettings(s);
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
                Scheduler.Enable(TimeOnly.FromDateTime(_schedAt.Value));
            }
            else Scheduler.Disable();
            RefreshOverview();
            UpdateMaintenanceTexts();
            var sched = _s.Settings.Schedule;
            MessageBox.Show(this, _schedOn.Checked
                ? $"Розклад увімкнено: {sched.Describe()}.\nНаступний бекап — {HumanNext(sched.NextSlot(DateTime.Now))}.\n\nЯкщо ПК у цей час буде вимкнений, бекап почнеться після входу в Windows."
                : "Розклад вимкнено. Бекапи робитимуться лише кнопкою «Зробити бекап зараз».", "Розклад");
        }
        catch (InvalidOperationException ex) { Ui.Error(this, "Не вдалося змінити розклад: " + ex.Message); }
    }

    private void ChangePassword()
    {
        using var f = new Form { Text = "Новий пароль", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MaximizeBox = false, MinimizeBox = false };
        var col = Ui.Column();
        var p1 = new TextBox { Width = 340, UseSystemPasswordChar = true };
        var p2 = new TextBox { Width = 340, UseSystemPasswordChar = true };
        var ok = Ui.Primary("Змінити");
        col.Controls.AddRange([Ui.Text("Новий пароль (від 12 символів):"), p1, Ui.Text("Повторіть:"), p2, ok]);
        f.Controls.Add(col);
        f.AcceptButton = ok;
        ok.Click += (_, _) =>
        {
            if (p1.Text != p2.Text) { Ui.Error(f, "Паролі не збігаються."); return; }
            try { _s.Repo.ChangePassword(p1.Text); f.DialogResult = DialogResult.OK; }
            catch (ArgumentException ex) { Ui.Error(f, ex.Message); }
        };
        if (f.ShowDialog(this) == DialogResult.OK)
            MessageBox.Show(this, "Пароль змінено. Ключ відновлення лишився тим самим.", "Сховок");
    }

    // ───────────── огляд ─────────────

    private void RefreshOverview()
    {
        var sched = _s.Settings.Schedule;
        var schedOn = Scheduler.IsEnabled();
        var lastOk = _s.Local.LastBackupOk()?.ToLocalTime();
        var now = DateTime.Now;

        // Картка стану: одна відповідь на «чи все гаразд».
        if (_s.Local.LastRunUtc is { } t && !_s.Local.LastRunOk)
            _status.Show(StatusLevel.Bad, "Остання операція не вдалася",
                $"{_s.Local.LastRunKind} {Human(t.ToLocalTime())}: {_s.Local.LastRunSummary}. Подробиці — у вкладці «Журнал».");
        else if (lastOk is null)
            _status.Show(StatusLevel.Warn, "Бекапу ще не було",
                "Натисніть «Зробити бекап зараз». Перший бекап завантажує все, наступні — лише зміни.");
        else if (schedOn && sched.BackupDue(lastOk, now))
            _status.Show(StatusLevel.Warn, "Бекап прострочено",
                $"Останній вдалий — {Human(lastOk.Value)}. Він почнеться сам при першій можливості, або натисніть «Зробити бекап зараз».");
        else if (!schedOn)
            _status.Show(StatusLevel.Warn, "Розклад вимкнено",
                $"Останній бекап — {Human(lastOk.Value)}. Увімкніть розклад, щоб копії робились самі.");
        else
            _status.Show(StatusLevel.Good, "Усе гаразд",
                $"Останній бекап — {Human(lastOk.Value)}. Наступний — {HumanNext(sched.NextSlot(now))}.");
        _goSchedule.Visible = !schedOn;

        _factStorage.Text = StorageLocation.IsDrive(_s.Local.RepoPath)
            ? $"Google Drive: Мій диск/{GoogleDriveStorage.RootNameOf(_s.Local.RepoPath)}"
            : _s.Local.RepoPath;
        _factLast.Text = _s.Local.LastRunUtc is { } lr
            ? $"{_s.Local.LastRunKind} {Human(lr.ToLocalTime())} — {(_s.Local.LastRunOk ? "успішно" : "ПОМИЛКА")}"
            : "ще не було";
        _factLast.ForeColor = _s.Local.LastRunUtc is null ? Ui.Muted : _s.Local.LastRunOk ? Ui.Good : Ui.Bad;
        try
        {
            var snaps = Snapshot.List(_s.Repo);
            _factVersions.Text = snaps.Count == 0 ? "немає"
                : $"{snaps.Count}, найновіша — {Human(Snapshot.TimeFromName(snaps[^1]).ToLocalTime())}";
            _factVersions.ForeColor = SystemColors.ControlText;
        }
        catch (IOException ex) { _factVersions.Text = "сховище недоступне: " + ex.Message; _factVersions.ForeColor = Ui.Bad; }
        var on = _s.Settings.Sources.Count(x => x.Enabled);
        _factSources.Text = on == 0 ? "не вибрано жодної — вкладка «Що зберігати»" : $"{on} (вкладка «Що зберігати»)";
        _factSources.ForeColor = on == 0 ? Ui.Bad : SystemColors.ControlText;
        _factSchedule.Text = schedOn
            ? $"{sched.Describe()}; наступний — {HumanNext(sched.NextSlot(now))}" + (sched.VerifyHashes ? "; зі звіркою хешів усіх файлів" : "")
            : "вимкнено";
        _factCheck.Text = (_s.Local.LastFullCheck(_s.Repo.Config.RepoId)?.ToLocalTime() is { } fc ? $"повна — {Human(fc)}" : "повної ще не було") +
                          (sched.FullCheckDays > 0 ? $"; за розкладом раз на {sched.FullCheckDays} дн." : "");
        _gdriveHint.Text = StorageLocation.IsDrive(_s.Local.RepoPath)
            ? "Сховище прямо в Google Drive (API): кожен файл після завантаження звіряється з MD5, який порахував Google, " +
              "а швидка перевірка звіряє всі файли в хмарі без завантаження. Бекап завершено — значить, усе вже в хмарі."
            : _s.Local.RepoPath.StartsWith("G:", StringComparison.OrdinalIgnoreCase)
            ? "Сховище в Google Drive: файли вивантажує в хмару сам Google Drive для ПК. Після великого бекапу дочекайтесь, поки його значок у треї покаже «синхронізовано», і лише тоді вимикайте ПК."
            : "Увага: сховище не в теці Google Drive — копії лежать лише там, де вказано.";
    }

    // ───────────── операції ─────────────

    private void StartBackup()
    {
        if (_s.Settings.Sources.Count(x => x.Enabled) == 0) { Ui.Error(this, "Не вибрано жодної теки — вкладка «Що зберігати»."); return; }
        RunOp("Бекап", (p, ct) =>
        {
            var snap = _s.Backup(p, ct);
            return snap.IsComplete
                ? $"Бекап готовий: {snap.FileCount:N0} файлів, нових даних {Format.Bytes(snap.NewBytes)}, записано {Format.Bytes(snap.UploadedBytes)}."
                : $"Бекап зроблено, але {snap.Errors.Count} файлів НЕ збережено (див. «Версії» → «Помилки знімка» або журнал).";
        }, afterOk: () => _snapList.Items.Clear());
    }

    private void StartRestore(string filter)
    {
        if (_openSnap is null) { Ui.Error(this, "Спершу оберіть версію (дату) ліворуч."); return; }
        using var d = new FolderBrowserDialog { Description = "Куди відновити (краще нова порожня тека)", UseDescriptionForTitle = true };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        var snap = _openSnap;
        var what = filter.Length == 0 ? "увесь знімок" : $"«{filter}»";
        RunOp("Відновлення", (p, ct) =>
        {
            var r = _s.Restore(snap, d.SelectedPath, filter, ExistingFileMode.Skip, p, ct);
            return r.Ok
                ? $"Відновлено {what}: {r.Files:N0} файлів, кожен звірено Купиною-512." + (r.Skipped > 0 ? $" Пропущено наявних: {r.Skipped:N0}." : "")
                : $"Відновлено з помилками: {r.Errors.Count}. Перша: {r.Errors[0].Path}: {r.Errors[0].Message}";
        }, afterOk: () => Process.Start("explorer.exe", d.SelectedPath));
    }

    private void RunOp(string title, Func<BackupProgress, CancellationToken, string> work, Action? afterOk = null)
    {
        if (_busy) return;
        _busy = true;
        foreach (var c in _lockWhileBusy) c.Enabled = false;
        _progress = new BackupProgress();
        _cts = new CancellationTokenSource();
        _cancel.Enabled = _cancel.Visible = true;
        _details.Visible = _current.Visible = true;
        _phase.Text = title + "…";
        AppendLog($"──── {title} ────");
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
            _cancel.Enabled = _cancel.Visible = false;
            _current.Visible = false; // підсумок (_details) лишається видно
            if (error is OperationCanceledException)
            {
                _phase.Text = title + ": скасовано.";
            }
            else if (error is not null)
            {
                Log.Write($"{title}: {error}");
                _phase.Text = title + ": помилка.";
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
            UpdateMaintenanceTexts();
        }
    }

    private void PumpProgress()
    {
        var p = _progress;
        if (p is null) return;
        while (p.Log.TryDequeue(out var line)) AppendLog(line);
        if (_busy) _phase.Text = p.Phase;
        long total = Math.Max(1, Interlocked.Read(ref p.BytesTotal));
        _bar.Value = (int)Math.Clamp(Interlocked.Read(ref p.BytesDone) * 1000 / total, 0, 1000);
        _details.Text = $"Файлів {Interlocked.Read(ref p.FilesDone):N0} з {Interlocked.Read(ref p.FilesTotal):N0}   •   " +
                        $"{Format.Bytes(Interlocked.Read(ref p.BytesDone))} з {Format.Bytes(Interlocked.Read(ref p.BytesTotal))}   •   " +
                        $"нових {Format.Bytes(Interlocked.Read(ref p.BytesNew))}   •   записано {Format.Bytes(Interlocked.Read(ref p.BytesUploaded))}   •   " +
                        $"без змін {Interlocked.Read(ref p.FromCache):N0}   •   помилок {Interlocked.Read(ref p.Errors)}";
        _details.ForeColor = Interlocked.Read(ref p.Errors) > 0 ? Ui.Bad : Ui.Muted;
        _current.Text = _busy ? p.CurrentFile : "";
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
        List<string> names;
        try { names = Snapshot.List(_s.Repo); }
        catch (IOException ex) { Ui.Error(this, "Сховище недоступне: " + ex.Message); return; }
        foreach (var n in Enumerable.Reverse(names))
            _snapList.Items.Add(new ListViewItem([Snapshot.TimeFromName(n).ToLocalTime().ToString("dd.MM.yyyy HH:mm"), "…", "", "", ""]) { Tag = n });
        if (_snapList.Items.Count == 0) _tree.Nodes.Add("У сховищі ще немає версій — зробіть бекап на вкладці «Огляд».");
        else _snapList.Items[0].Selected = true; // найновіша — одразу відкрита
    }

    private async Task OpenSelectedSnapshot()
    {
        if (_snapList.SelectedItems.Count == 0) return;
        var item = _snapList.SelectedItems[0];
        var name = (string)item.Tag!;
        _tree.Nodes.Clear();
        _tree.Nodes.Add("Завантаження…");
        Snapshot snap;
        try { snap = await this.OffUi(() => Snapshot.Load(_s.Repo, name)); }
        catch (Exception ex) when (ex is IOException or Core.Crypto.TamperedException or InvalidDataException)
        { _tree.Nodes.Clear(); Ui.Error(this, $"Знімок {name} не читається: {ex.Message}"); return; }
        if (_snapList.SelectedItems.Count == 0 || (string)_snapList.SelectedItems[0].Tag! != name) return;
        _openSnap = snap;
        item.SubItems[1].Text = snap.FileCount.ToString("N0");
        item.SubItems[2].Text = Format.Bytes(snap.TotalBytes);
        item.SubItems[3].Text = Format.Bytes(snap.NewBytes);
        item.SubItems[4].Text = snap.IsComplete ? "повний" : $"помилок {snap.Errors.Count}";
        item.ForeColor = snap.IsComplete ? SystemColors.WindowText : Ui.Bad;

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
    }

    private void AddChildren(TreeNodeCollection nodes, string parent)
    {
        if (!_children.TryGetValue(parent, out var list)) return;
        foreach (var e in list.OrderBy(e => e.Type == EntryType.Directory ? 0 : 1).ThenBy(e => e.Path, StringComparer.CurrentCultureIgnoreCase))
        {
            var name = e.Path[(e.Path.LastIndexOf('/') + 1)..];
            var node = new TreeNode(e.Type == EntryType.Directory ? "📁 " + name : $"{name}   ({Format.Bytes(e.Size)}, {e.ModifiedUtc.ToLocalTime():dd.MM.yyyy HH:mm})") { Tag = e.Path };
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

    private void ShowSnapErrors()
    {
        if (_openSnap is null) { Ui.Error(this, "Спершу оберіть версію ліворуч."); return; }
        var text = _openSnap.IsComplete ? "У цьому знімку помилок немає: збережено все, що було вибрано." :
            string.Join(Environment.NewLine, _openSnap.Errors.Select(e => $"{e.Path}: {e.Message}"));
        using var f = new Form { Text = "Помилки знімка " + _openSnap.Name, Size = new Size(900, 500), StartPosition = FormStartPosition.CenterParent };
        f.Controls.Add(new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, Dock = DockStyle.Fill, Text = text, Font = new Font("Consolas", 9f) });
        f.ShowDialog(this);
    }

    private void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_busy) return;
        if (MessageBox.Show(this, "Операція ще йде. Скасувати і закрити? Уже записане збережеться, але знімок цього запуску не створиться.", "Сховок",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
        { e.Cancel = true; return; }
        _cts?.Cancel();
        e.Cancel = true;
        // Дочекатися коректного завершення (індекс записується навіть при скасуванні), потім закрити.
        var t = new System.Windows.Forms.Timer { Interval = 300 };
        t.Tick += (_, _) => { if (!_busy) { t.Stop(); FormClosing -= OnClosing; Close(); } };
        t.Start();
    }
}
