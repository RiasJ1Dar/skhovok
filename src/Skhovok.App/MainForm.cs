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
    private readonly Label _factStorage = Fact(), _factVersions = Fact(), _factSources = Fact(), _factSchedule = Fact(), _factCheck = Fact(), _factLast = Fact(), _factMirror = Fact();
    private readonly Label _gdriveHint = Ui.Text("", color: Ui.Muted);
    private readonly Button _goSchedule = Ui.Secondary("Налаштувати розклад…");
    private readonly Button _guardDiff = Ui.Primary("Переглянути зміни…");
    private readonly Button _guardOk = Ui.Secondary("Це мої зміни — зняти тривогу");
    private readonly FlowLayoutPanel _guardRow = Ui.Row();

    // оновлення програми
    private readonly FlowLayoutPanel _updateRow = Ui.Row();
    private readonly Label _updateText = Ui.Text("", 10f, FontStyle.Bold, Ui.Accent);
    private readonly Button _updateGo = Ui.Primary("Оновити");
    private readonly Button _updateNotes = Ui.Secondary("Що нового");
    private readonly Label _updateStatus = Ui.Text("", color: Ui.Muted);
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 12 * 3600 * 1000 };
    private Core.Update.UpdateOffer? _offer;
    private bool _checkingUpdate;

    // швидкість і скільки лишилось
    private readonly Stopwatch _clock = new();
    private RateMeter _readRate = new(), _upRate = new();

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
    /// <summary>Знімки незмінні (ім'я = вміст), тож раз завантажений можна тримати — на Google Drive це економить завантаження.</summary>
    private readonly Dictionary<string, Snapshot> _snapCache = new(StringComparer.Ordinal);
    private readonly TextBox _search = new() { Width = 220, PlaceholderText = "назва файлу або *.docx" };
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
    private readonly NumericUpDown _fullEvery = Num(90), _repackEvery = Num(365), _guardPct = Num(100);
    private readonly CheckBox _notify = new() { Text = "Сповіщати Windows, якщо бекап за розкладом не вдався, знайшов проблеми чи підозрілі зміни", AutoSize = true };
    private readonly CheckBox _guardOn = new() { Text = "Стежити за масовими змінами файлів; тривога, якщо за один бекап змінено або видалено від", AutoSize = true, Margin = new Padding(0, 6, 4, 0) };
    private readonly CheckBox _mirrorOn = new() { Text = "Після кожного бекапу оновлювати копію в теці:", AutoSize = true, Margin = new Padding(0, 6, 4, 0) };
    private readonly TextBox _mirrorPath = new() { Width = 420, ReadOnly = true };
    private readonly Label _mirrorStatus = Ui.Text("", color: Ui.Muted);

    static NumericUpDown Num(int max = 999) => new() { Minimum = 0, Maximum = max, Width = 70 };

    public MainForm(Session session)
    {
        _s = session;
        Text = AppInfo.Title("зашифровані резервні копії");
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
        _tabs.TabPages.Add(BuildAbout());

        Controls.Add(_tabs);
        Controls.Add(BuildProgressPanel());
        _timer.Tick += (_, _) => PumpProgress();
        _tabs.SelectedIndexChanged += (_, _) => { if (_tabs.SelectedTab?.Text == "Версії" && _snapList.Items.Count == 0) LoadSnapshots(); };
        FormClosing += OnClosing;
        Activated += (_, _) => PickUpExternalSettings();
        Shown += (_, _) =>
        {
            LoadLogTail();
            try
            {
                // У режимі знімків GUI (SKHOVOK_HOME) справжню задачу Windows не чіпаємо.
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SKHOVOK_HOME")) && Scheduler.Repair(_s.Settings.Schedule) is { } done)
                    Log.Write(done);
            }
            catch (InvalidOperationException ex) { Log.Write("Не вдалося оновити задачу розкладу: " + ex.Message); }
            if (_s.Settings.AutoDiscover.Enabled) DiscoverSources(manual: false);
            RefreshOverview();
            _ = Task.Run(UpdateFlow.AfterStart);
            _updateTimer.Tick += (_, _) => { if (_s.Settings.Updates.AutoCheck) CheckForUpdates(manual: false); };
            if (UpdateFlow.AutoCheckAllowed && _s.Settings.Updates.AutoCheck)
            {
                // Не одразу: спершу вікно, автопошук тек і огляд. Далі — раз на 12 годин, поки вікно відкрите.
                var first = new System.Windows.Forms.Timer { Interval = 5000 };
                first.Tick += (_, _) => { first.Stop(); first.Dispose(); CheckForUpdates(manual: false); };
                first.Start();
                _updateTimer.Start();
            }
            // Вхід зроблено версією, що ще не запам'ятовувала адресу акаунта, — дізнатись один раз у фоні.
            if (StorageLocation.IsDrive(_s.Local.RepoPath) && StorageLocation.Account is null &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SKHOVOK_HOME")))
                _ = this.OffUi(StorageLocation.RefreshAccount).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result is not null && !IsDisposed) RefreshOverview();
                }, TaskScheduler.FromCurrentSynchronizationContext());
        };
    }

    // ───────────── панелі ─────────────

    /// <summary>Що це за програма, яка версія, де лежать її файли, куди вона ходить у мережу.</summary>
    private TabPage BuildAbout()
    {
        var page = new TabPage("Про програму") { BackColor = Color.White, AutoScroll = true };
        var col = Ui.Column();
        col.Dock = DockStyle.Top;
        col.Controls.Add(Ui.Text("Сховок", 18f, FontStyle.Bold, Ui.Accent));
        col.Controls.Add(Ui.Text($"Версія {AppInfo.Version}" + (AppInfo.Commit.Length > 0 ? $" (збірка {AppInfo.Commit})" : "") +
                                 (AppInfo.ShowVersionInTitle ? " — до версії 1.0 програма ще розвивається, тож версію видно і в заголовку вікна." : ""),
                                 style: FontStyle.Bold));
        col.Controls.Add(Ui.Text("Зашифровані резервні копії ваших тек і файлів — у Google Drive або в будь-якій теці (зовнішній диск, мережа). " +
                                 "Безкоштовна, без реклами і без збору даних."));

        col.Controls.Add(Ui.Text("Захист", 11f, FontStyle.Bold));
        col.Controls.Add(Ui.Text("• Шифрування: ДСТУ 7624 «Калина-512», поверх — AES-256; автентичність — HMAC-SHA512.\n" +
                                 "• Пароль перетворюється на ключ через Argon2id; цілісність кожного файлу — ДСТУ 7564 «Купина-512».\n" +
                                 "• Без пароля або ключа відновлення копії не прочитає ніхто — ні Google, ні автор програми.\n" +
                                 "• Програма звертається в мережу лише до Google: вхід (у браузері — пароля Google програма не бачить) " +
                                 "і Google Drive, де вона бачить тільки створені нею файли, — і до GitHub по оновлення самої програми " +
                                 "(без жодних ваших даних; кожне оновлення підписано ключем Сховка і перевіряється перед встановленням).", color: Ui.Muted));

        col.Controls.Add(Ui.Text("На цьому комп'ютері", 11f, FontStyle.Bold));
        var signedIn = StorageLocation.LoadToken() is not null;
        col.Controls.Add(Ui.Text($"Програма: {Application.ExecutablePath}\n" +
                                 $"Налаштування і журнал: {LocalState.Dir}\n" +
                                 $"Сховище: {_s.Local.RepoPath}\n" +
                                 "Google: " + (signedIn ? "вхід виконано" + (StorageLocation.Account is { } a ? $" ({a})" : "") : "вхід не виконано"),
                                 color: Ui.Muted));
        var row = Ui.Row();
        var openDir = Ui.Secondary("Відкрити теку налаштувань");
        openDir.Click += (_, _) => { Directory.CreateDirectory(LocalState.Dir); Process.Start("explorer.exe", LocalState.Dir); };
        var site = Ui.Secondary("Сайт програми");
        site.Click += (_, _) => Process.Start(new ProcessStartInfo(AppInfo.Site) { UseShellExecute = true });
        var copy = Ui.Secondary("Копіювати відомості");
        copy.Click += (_, _) =>
        {
            // Для повідомлення про помилку: версія і система, без пароля, ключа, адреси акаунта й шляхів до ваших тек.
            Clipboard.SetText($"Сховок {AppInfo.Informational}\n{System.Runtime.InteropServices.RuntimeInformation.OSDescription}\n" +
                              $".NET {Environment.Version}\nСховище: {(StorageLocation.IsDrive(_s.Local.RepoPath) ? "Google Drive (API)" : "тека")}");
            _phase.Text = "Відомості про версію скопійовано — без пароля, ключа і ваших шляхів.";
        };
        var source = Ui.Secondary("Вихідний код");
        source.Click += (_, _) => Process.Start(new ProcessStartInfo(AppInfo.Source) { UseShellExecute = true });
        row.Controls.AddRange([openDir, site, source, copy]);
        col.Controls.Add(row);

        var updRow = Ui.Row();
        var checkUpd = Ui.Secondary("Перевірити оновлення");
        checkUpd.Click += (_, _) => CheckForUpdates(manual: true);
        _updateStatus.Margin = new Padding(0, 12, 0, 4);
        updRow.Controls.AddRange([checkUpd, _updateStatus]);
        col.Controls.Add(updRow);
        var autoUpd = new CheckBox
        {
            Text = "Перевіряти нові версії автоматично (при запуску і раз на 12 годин; ставляться лише кнопкою «Оновити»)",
            AutoSize = true, Checked = _s.Settings.Updates.AutoCheck, Margin = new Padding(0, 2, 0, 8),
        };
        autoUpd.CheckedChanged += (_, _) =>
        {
            _s.UpdateSettings(s => s.Updates.AutoCheck = autoUpd.Checked);
            if (autoUpd.Checked && UpdateFlow.AutoCheckAllowed) _updateTimer.Start(); else _updateTimer.Stop();
            _updateStatus.Text = autoUpd.Checked ? "Автоперевірку оновлень увімкнено." : "Автоперевірку вимкнено — лише кнопкою вище.";
        };
        col.Controls.Add(autoUpd);

        col.Controls.Add(Ui.Text("Ліцензія", 11f, FontStyle.Bold));
        col.Controls.Add(Ui.Text("Вільна програма під GNU GPL версії 3: її можна використовувати, змінювати й поширювати, " +
                                 "але змінені версії мають лишатися відкритими під тією ж ліцензією. Без жодних гарантій. " +
                                 $"Тексти ліцензій (LICENSE.txt, THIRD-PARTY-NOTICES.txt) лежать поруч із програмою; код — {AppInfo.Source}\n" +
                                 "Сховок не є сертифікованим засобом криптографічного захисту інформації — він для особистих " +
                                 "резервних копій, а не для службової чи державної інформації.", color: Ui.Muted));

        col.Controls.Add(Ui.Text($"© 2026 Tertipliatsky. .NET {Environment.Version}, " +
                                 $"{System.Runtime.InteropServices.RuntimeInformation.OSDescription}.", 8.75f, color: Ui.Muted));
        page.Controls.Add(col);
        return page;
    }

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
        // Рядки підсумку — завжди рівно два і фіксованої висоти. Інакше рядок швидкості то з'являвся, то зникав,
        // а довгий рядок переносився: панель міняла висоту кілька разів на секунду, і все вікно над нею блимало.
        _details.AutoSize = false;
        _details.MaximumSize = Size.Empty;
        _details.AutoEllipsis = true;
        _details.Dock = DockStyle.Fill;
        _details.Height = _details.Font.Height * 2 + 6;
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
        _guardDiff.Click += async (_, _) => await ShowGuardDiff();
        _guardOk.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Ви переглянули зміни і впевнені, що їх зробили ви (або програма, якій довіряєте)?\n\n" +
                    "Після цього чистка знову видалятиме старі версії за політикою. Якщо файли зашифровано вірусом — НЕ знімайте тривогу: " +
                    "спершу відновіть файли з попередньої версії.", "Зняти тривогу", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            _s.AcknowledgeGuard();
            RefreshOverview();
        };
        _guardRow.Controls.AddRange([_guardDiff, _guardOk]);
        _guardRow.Visible = false;
        col.Controls.Add(_guardRow);

        _updateText.Margin = new Padding(0, 12, 12, 4);
        _updateGo.Click += (_, _) => StartUpdate();
        _updateNotes.Click += (_, _) =>
        {
            if (_offer is not null) Process.Start(new ProcessStartInfo(_offer.Page.AbsoluteUri) { UseShellExecute = true });
        };
        _updateRow.Controls.AddRange([_updateText, _updateGo, _updateNotes]);
        _updateRow.Visible = false;
        _lockWhileBusy.Add(_updateGo);
        col.Controls.Add(_updateRow);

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
            ("Що зберігати", _factSources), ("Розклад", _factSchedule), ("Перевірка", _factCheck), ("Друга копія", _factMirror),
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
                                 "«Агент» — без плагінів, кешів, замків *.lock і файлів входу (.credentials.json, auth.json). Винятки: ім'я («*.tmp») або шлях від теки («vendor/winapi*»). " +
                                 "Окремі файли — «Додати файли…»: у версіях кожен лежить у теці з назвою з першого стовпця. " +
                                 "Теки й файли можна просто перетягнути сюди з Провідника.", color: Ui.Muted));
        var row = Ui.Row();
        var add = Ui.Secondary("Додати теку…");
        add.Click += (_, _) => AddSource();
        var addFiles = Ui.Secondary("Додати файли…");
        addFiles.Click += (_, _) => AddFiles();
        var del = Ui.Secondary("Прибрати вибрані");
        del.Click += (_, _) => RemoveSelected();
        BuildSourcesMenu();
        var save = Ui.Primary("Зберегти зміни");
        save.Click += (_, _) => SaveSources();
        row.Controls.Add(add);
        row.Controls.Add(addFiles);
        row.Controls.Add(del);
        row.Controls.Add(save);
        top.Controls.Add(row);
        _lockWhileBusy.Add(save);

        // Автопошук: теки проєктів, у яких працювали Claude Code і Codex, самі ці агенти й сховища Obsidian.
        var autoRow = Ui.Row();
        _autoCheck.Text = "Самі додавати нові проєкти Claude / Codex і нотатки Obsidian";
        new ToolTip { AutoPopDelay = 20000 }.SetToolTip(_autoCheck,
            "Перед кожним бекапом і під час запуску програма дивиться, у яких теках працювали Claude Code і Codex,\n" +
            "і додає ці теки (профіль «Код»), теки самих агентів з розмовами й пам'яттю (профіль «Агент»)\n" +
            "та сховища нотаток Obsidian. Прибране вами зі списку саме не повертається.");
        _autoCheck.AutoSize = true;
        _autoCheck.Checked = _s.Settings.AutoDiscover.Enabled;
        _autoCheck.Margin = new Padding(0, 6, 12, 0);
        _autoCheck.CheckedChanged += (_, _) =>
        {
            _s.UpdateSettings(s => s.AutoDiscover.Enabled = _autoCheck.Checked);
            _phase.Text = _autoCheck.Checked ? "Автопошук увімкнено: нове додаватиметься перед кожним бекапом." : "Автопошук вимкнено.";
        };
        var findNow = Ui.Secondary("Знайти зараз");
        findNow.Click += (_, _) => DiscoverSources(manual: true);
        _forgetIgnored.Click += (_, _) =>
        {
            _s.UpdateSettings(s => s.AutoDiscover.Ignored.Clear());
            UpdateAutoTexts();
            DiscoverSources(manual: true);
        };
        autoRow.Controls.Add(_autoCheck);
        autoRow.Controls.Add(findNow);
        autoRow.Controls.Add(_forgetIgnored);
        top.Controls.Add(autoRow);
        _lockWhileBusy.AddRange([findNow, _forgetIgnored, _autoCheck]);
        UpdateAutoTexts();
        EnableDrop(_grid);
        EnableDrop(page);
        page.Controls.Add(_grid);
        page.Controls.Add(top);
        return page;
    }

    private readonly CheckBox _autoCheck = new();
    private readonly Button _forgetIgnored = Ui.Secondary("Повернути прибрані");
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
                var what = "Знайдено і додано у «Що зберігати»: " + string.Join(", ", added.Select(a => "«" + a.Name + "»")) + ". Прибрати зайве — права кнопка на рядку.";
                _phase.Text = what;
                AppendLog(what);
                RefreshOverview();
            }
            else if (manual) _phase.Text = "Нових проєктів, тек агентів чи сховищ Obsidian не знайдено — усе вже в списку або прибране вами.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write("Автопошук: " + ex);
            _phase.Text = "Автопошук не вдався: " + ex.Message;
        }
    }

    private static readonly Dictionary<SourceProfile, string> ProfileNames = new()
    {
        [SourceProfile.Documents] = "Документи (все)",
        [SourceProfile.Code] = "Код (без збірки)",
        [SourceProfile.Agent] = "Агент (без кешів)",
    };

    /// <summary>
    /// Вікно знову в фокусі: якщо налаштування змінив інший процес (агент через MCP, бекап з автопошуком) — підхопити,
    /// щоб наступне «Зберегти» не затерло чужого. Незбережених правок у таблиці не чіпаємо — лише попереджаємо.
    /// </summary>
    private void PickUpExternalSettings()
    {
        if (_busy) return;
        var gridClean = GridMatches(_s.Settings.Sources);
        if (!_s.ReloadSettingsIfChanged()) return;
        if (gridClean) FillGrid();
        else _phase.Text = "Список «Що зберігати» змінено ззовні, а у вас є незбережені правки — «Зберегти зміни» збереже ваші правки і додасть зовнішні.";
        UpdateAutoTexts();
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
                (r.Cells["excl"].Value as string ?? "") != string.Join("; ", s.ExtraExcludes))
                return false;
        }
        return true;
    }

    /// <summary>З чого заповнено таблицю — щоб при збереженні відрізнити правки людини від змін ззовні.</summary>
    private List<SourceSetting> _gridBase = [];

    private void FillGrid()
    {
        _gridBase = _s.Settings.Clone().Sources;
        _grid.Rows.Clear();
        foreach (var src in _s.Settings.Sources)
            AddRow(src.Enabled, src.Name, src.Path, src.Profile, string.Join("; ", src.ExtraExcludes));
    }

    /// <summary>Рядок джерела. Для окремого файлу «що пропускати» і винятки не мають сенсу — їх не редагують.</summary>
    private void AddRow(bool on, string name, string path, SourceProfile profile, string excl)
    {
        var i = _grid.Rows.Add(on, name, path, ProfileNames[profile], excl);
        if (File.Exists(path))
        {
            var r = _grid.Rows[i];
            r.Cells["profile"].ReadOnly = r.Cells["excl"].ReadOnly = true;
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
        var what = (dirs + files == 0 ? "Нічого нового не додано" : $"Додано: тек {dirs}, файлів {files}") +
                   (skipped > 0 ? $" (уже в списку чи недоступні: {skipped})" : "");
        // Додане одразу зберігається — щоб перетягнуте не загубилось, якщо забути «Зберегти зміни».
        // Під час бекапу налаштування не чіпаємо: зберегти можна буде після нього.
        if (dirs + files > 0 && !_busy) { if (SaveSources()) _phase.Text = what + " і збережено."; }
        else _phase.Text = what + (dirs + files > 0 ? " — натисніть «Зберегти зміни», коли операція завершиться." : ".");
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
        if (!_busy) { if (SaveSources()) _phase.Text = what + " і збережено. Уже зроблені версії лишаються в сховищі."; }
        else _phase.Text = what + " — натисніть «Зберегти зміни», коли операція завершиться.";
    }

    private void ShowSelectedInExplorer()
    {
        if (_grid.SelectedRows.Count != 1 || _grid.SelectedRows[0].Cells["path"].Value is not string path) return;
        if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
        else if (Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
        else Ui.Error(this, $"Шляху «{path}» зараз немає (диск від'єднано чи теку перенесено).");
    }

    /// <summary>Перетягування тек і файлів з Провідника прямо в таблицю «Що зберігати».</summary>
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
        FillGrid();
        UpdateAutoTexts();
        _phase.Text = $"Збережено: увімкнено джерел — {merged.Count(x => x.Enabled)}." +
                      (addedOutside.Count > 0 ? $" Збережено й додане тим часом ззовні: {string.Join(", ", addedOutside.Select(a => "«" + a.Name + "»"))}." : "");
        RefreshOverview();
        return true;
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
        var diff = Ui.Secondary("Що змінилось…");
        diff.Click += async (_, _) => await ShowSelectedDiff();
        row.Controls.AddRange([refresh, restoreSel, restoreAll, diff, errors]);
        _lockWhileBusy.AddRange([restoreSel, restoreAll]);
        top.Controls.Add(row);
        var row2 = Ui.Row();
        var find = Ui.Secondary("Знайти в усіх версіях");
        find.Click += async (_, _) => await SearchAllVersions();
        _search.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SearchAllVersions(); } };
        row2.Controls.AddRange([Ui.Text("Пошук файлу:"), _search, find,
            Ui.Text("— у якій версії файл ще цілий", color: Ui.Muted)]);
        top.Controls.Add(row2);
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
        var r4c = Ui.Row();
        _notify.Checked = _s.Settings.Schedule.Notify;
        _notify.Margin = new Padding(0, 6, 6, 0);
        var testNotify = Ui.Secondary("Показати пробне");
        testNotify.Click += (_, _) =>
        {
            // Окремим процесом — так само, як його покаже бекап за розкладом.
            if (Environment.ProcessPath is { } exe) Process.Start(exe, "notify-test");
        };
        r4c.Controls.AddRange([_notify, testNotify]);
        col.Controls.Add(r4c);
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
        var r3b = Ui.Row();
        _repackEvery.Value = Math.Clamp(_s.Settings.Schedule.RepackDays, 0, 365);
        r3b.Controls.Add(Ui.Text("Автоматична чистка ще й перепаковує раз на"));
        r3b.Controls.Add(_repackEvery);
        r3b.Controls.Add(Ui.Text("днів (0 — ніколи)"));
        col.Controls.Add(r3b);
        col.Controls.Add(Ui.Text("Перепаковка звільняє місце від видалених версій, але завантажує напівпорожні пакети з хмари — тому не щоразу.", color: Ui.Muted));

        // ── Шифрувальники ──
        col.Controls.Add(Ui.Text("Захист від вірусів-шифрувальників", 12f, FontStyle.Bold));
        col.Controls.Add(Ui.Text("Вірус шифрує файли на місці — і наступні бекапи збережуть уже зіпсовані копії, а чистка видалить добрі. " +
            "Тому, якщо за один бекап змінилась чи зникла велика частка файлів, програма піднімає тривогу і не видаляє старі версії, " +
            "доки ви не переглянете зміни.", color: Ui.Muted));
        var g1 = Ui.Row();
        _guardOn.Checked = _s.Settings.Guard.Enabled;
        _guardPct.Minimum = 1;
        _guardPct.Value = Math.Clamp(_s.Settings.Guard.ThresholdPercent, 1, 100);
        g1.Controls.AddRange([_guardOn, _guardPct, Ui.Text("% файлів")]);
        col.Controls.Add(g1);

        // ── Друга копія ──
        col.Controls.Add(Ui.Text("Друга копія (правило 3-2-1)", 12f, FontStyle.Bold));
        col.Controls.Add(Ui.Text("Повна зашифрована копія сховища на іншому носії: зовнішній диск, флешка, мережева тека. " +
            "Відкривається тим самим паролем, навіть якщо з Google щось трапиться. Кожен файл після копіювання звіряється з SHA-256. " +
            "Якщо носій не під'єднано — пропускається без помилки.", color: Ui.Muted));
        var m1 = Ui.Row();
        _mirrorOn.Checked = _s.Settings.Mirror.Enabled;
        _mirrorPath.Text = _s.Settings.Mirror.Path;
        var pick = Ui.Secondary("Обрати…");
        pick.Click += (_, _) => PickMirrorFolder();
        var mirrorNow = Ui.Secondary("Оновити копію зараз");
        mirrorNow.Click += (_, _) => StartMirror();
        m1.Controls.AddRange([_mirrorOn, _mirrorPath]);
        var m2 = Ui.Row();
        m2.Controls.AddRange([pick, mirrorNow]);
        _mirrorOn.CheckedChanged += (_, _) =>
        {
            if (!_mirrorOn.Checked || _mirrorPath.Text.Length > 0) return;
            PickMirrorFolder();
            if (_mirrorPath.Text.Length == 0) _mirrorOn.Checked = false;
        };
        col.Controls.Add(m1);
        col.Controls.Add(m2);
        col.Controls.Add(_mirrorStatus);
        _lockWhileBusy.Add(mirrorNow);

        // ── Перевірка ──
        col.Controls.Add(Ui.Text("Перевірка сховища", 12f, FontStyle.Bold));
        col.Controls.Add(Ui.Text("Швидка — чи всі файли бекапу на місці і (для Google Drive) чи збігаються з MD5, який порахував Google; без завантаження. " +
                                 "Повна — те саме, що відновлення, тільки без запису на диск: кожен файл кожної версії складається з блоків " +
                                 "і звіряється з Купиною-512 і розміром, записаними під час бекапу; кожен файл сховища — з SHA-256. " +
                                 "Кожен пакет завантажується один раз і тримається лише в пам'яті — на диску нічого не лишається. " +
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
        foreach (var n in new[] { _keepLast, _keepDaily, _keepWeekly, _keepMonthly, _fullEvery, _threads, _repackEvery, _guardPct })
            n.ValueChanged += (_, _) => { SaveMaintenanceSettings(); UpdateMaintenanceTexts(); };
        foreach (var c in new[] { _verifyHashes, _notify, _guardOn, _mirrorOn })
            c.CheckedChanged += (_, _) => { SaveMaintenanceSettings(); UpdateMaintenanceTexts(); };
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
        _retentionText.Text = _s.Settings.Retention.Describe() +
            (sched.RepackDays > 0 && _s.Local.LastRepackUtc.TryGetValue(_s.Repo.Config.RepoId, out var rp) ? $" Остання перепаковка — {Human(rp.ToLocalTime())}." : "");
        var m = _s.Settings.Mirror;
        _mirrorStatus.Text = m.Path.Length == 0 ? "Теку для другої копії не вибрано."
            : (Session.MirrorReachable(m.Path) ? "Носій під'єднано. " : "Носій зараз НЕ під'єднано. ") +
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
            { Ui.Error(this, "Друга копія не може бути в теці сховища чи містити її — оберіть інший носій."); return; }
            if (string.Equals(Path.GetPathRoot(full), Path.GetPathRoot(repo), StringComparison.OrdinalIgnoreCase) &&
                MessageBox.Show(this, "Ця тека на тому самому диску, що й сховище: якщо диск вийде з ладу, загинуть обидві копії. Усе одно обрати?",
                    "Друга копія", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        }
        _mirrorPath.Text = path;
        _mirrorOn.Checked = true;
        SaveMaintenanceSettings();
        UpdateMaintenanceTexts();
        RefreshOverview();
        if (MessageBox.Show(this, "Зробити другу копію зараз? Перший раз копіюється все сховище" +
                (StorageLocation.IsDrive(_s.Local.RepoPath) ? " (завантажується з Google Drive)" : "") + ", далі — лише нове.",
                "Друга копія", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            StartMirror();
    }

    private void StartMirror()
    {
        if (_s.Settings.Mirror.Path.Length == 0) { PickMirrorFolder(); return; }
        RunOp("Друга копія", (p, ct) =>
        {
            var r = _s.Mirror(p, ct);
            return r is null
                ? $"Носій {Path.GetPathRoot(_s.Settings.Mirror.Path)} не під'єднано — копію не оновлено."
                : $"Друга копія оновлена: скопійовано {r.Copied:N0} файлів ({Format.Bytes(r.BytesCopied)}), кожен звірено за SHA-256; видалено застарілих {r.Deleted:N0}.";
        });
    }

    private static string Summ(Core.Maintenance.CheckResult r) =>
        (r.Ok ? (r.FilesVerified > 0
                    ? $"Сховище в порядку: усі {r.FilesVerified:N0} файлів усіх {r.Snapshots} версій відновлюються — Купина-512 і розмір збіглися " +
                      $"({Format.Bytes(r.BytesVerified)}). Пакетів {r.Packs} (завантажень {r.PackDownloads}), блоків {r.Chunks:N0}, " +
                      $"файлів сховища за SHA-256: {r.FilesHashed:N0}."
                    : $"Сховище в порядку: знімків {r.Snapshots}, пакетів {r.Packs}, блоків {r.Chunks:N0}.")
              : $"Знайдено проблем: {r.Problems.Count}. Перша: {r.Problems[0]} (усі — у журналі).")
        + (r.Unrecorded > 0 ? $" Файлів без запису в SHA256SUMS: {r.Unrecorded} — «Записати суми наявних файлів»." : "");

    /// <summary>
    /// Зберегти числа й прапорці вкладки. День, час і ввімкнення розкладу — лише з <paramref name="withSchedule"/>
    /// (кнопка «Застосувати розклад»): інакше день почав би діяти, а задача у Windows лишилась старою.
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
                Time = withSchedule ? _schedAt.Value.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) : old.Time,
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

    internal void RefreshOverview()
    {
        // Бекап за розкладом міг відпрацювати, поки вікно відкрите: його дата й підсумок — у local.json.
        try { _s.Local.Sync(); }
        catch (IOException ex) { Log.Write("Огляд: стан із local.json не перечитано — " + ex.Message); }
        var sched = _s.Settings.Schedule;
        var schedOn = Scheduler.IsEnabled();
        var lastOk = _s.Local.LastBackupOk()?.ToLocalTime();
        var now = DateTime.Now;

        // Картка стану: одна відповідь на «чи все гаразд». Підозра на шифрувальник — найважливіше.
        var guard = _s.ActiveGuard;
        _guardRow.Visible = guard is not null;
        if (guard is not null)
            _status.Show(StatusLevel.Bad, "Підозріло багато змін у файлах",
                $"Бекап {Human(guard.TimeUtc.ToLocalTime())}: {guard.Summary}. Так буває, коли вірус-шифрувальник псує файли. " +
                "Старі версії не видалятимуться, доки ви не перевірите. Перегляньте зміни: якщо файли пошкоджено — відновіть їх з попередньої версії; " +
                "якщо зміни ваші — зніміть тривогу.");
        else if (_s.Local.LastRunUtc is { } t && !_s.Local.LastRunOk)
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
            ? $"Google Drive{(StorageLocation.Account is { } acc ? $" ({acc})" : "")}: Мій диск/{GoogleDriveStorage.RootNameOf(_s.Local.RepoPath)}"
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
        var files = _s.Settings.Sources.Count(x => x.Enabled && File.Exists(x.Path));
        _factSources.Text = on == 0 ? "нічого не вибрано — вкладка «Що зберігати»"
            : (on - files > 0 ? $"тек {on - files}" : "") + (on - files > 0 && files > 0 ? ", " : "") + (files > 0 ? $"окремих файлів {files}" : "") + " (вкладка «Що зберігати»)";
        _factSources.ForeColor = on == 0 ? Ui.Bad : SystemColors.ControlText;
        _factSchedule.Text = schedOn
            ? $"{sched.Describe()}; наступний — {HumanNext(sched.NextSlot(now))}" + (sched.VerifyHashes ? "; зі звіркою хешів усіх файлів" : "")
            : "вимкнено";
        _factCheck.Text = (_s.Local.LastFullCheck(_s.Repo.Config.RepoId)?.ToLocalTime() is { } fc ? $"повна — {Human(fc)}" : "повної ще не було") +
                          (sched.FullCheckDays > 0 ? $"; за розкладом раз на {sched.FullCheckDays} дн." : "");
        var mirror = _s.Settings.Mirror;
        _factMirror.Text = !mirror.Enabled || mirror.Path.Length == 0
            ? "немає — лише одна копія (вкладка «Обслуговування»)"
            : $"{mirror.Path}; " + (_s.LastMirror is { } lm ? $"оновлено {Human(lm.ToLocalTime())}" : "ще не оновлювалась") +
              (Session.MirrorReachable(mirror.Path) ? "" : "; носій зараз не під'єднано");
        _factMirror.ForeColor = !mirror.Enabled ? Ui.Muted
            : _s.LastMirror is { } m2 && DateTime.UtcNow - m2 < TimeSpan.FromDays(15) ? SystemColors.ControlText : Ui.Warn;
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
        int sourcesBefore = _s.Settings.Sources.Count;
        RunOp("Бекап", (p, ct) =>
        {
            var snap = _s.Backup(p, ct);
            return (snap.IsComplete
                ? $"Бекап готовий: {snap.FileCount:N0} файлів, нових даних {Format.Bytes(snap.NewBytes)}, записано {Format.Bytes(snap.UploadedBytes)}."
                : $"Бекап зроблено, але {snap.Errors.Count} файлів НЕ збережено (див. «Версії» → «Помилки знімка» або журнал).")
                + (_s.LastGuard is { Suspicious: true } ? " УВАГА: підозріло багато змін у файлах — див. «Огляд»." : "");
        }, afterOk: () =>
        {
            _snapList.Items.Clear();
            if (_s.Settings.Sources.Count != sourcesBefore) FillGrid(); // бекап сам додав знайдене автопошуком
        });
    }

    private void StartRestore(string filter)
    {
        if (_openSnap is null) { Ui.Error(this, "Спершу оберіть версію (дату) ліворуч."); return; }
        StartRestore(_openSnap, filter);
    }

    private void StartRestore(Snapshot snap, string filter)
    {
        if (_busy) { Ui.Error(this, "Зараз уже йде інша операція — дочекайтесь її завершення."); return; }
        var when = snap.TimeUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
        using var d = new FolderBrowserDialog { Description = $"Куди відновити з версії {when} (краще нова порожня тека)", UseDescriptionForTitle = true };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        var what = (filter.Length == 0 ? "увесь знімок" : $"«{filter}»") + $" з версії {when}";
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
            _cancel.Enabled = _cancel.Visible = false;
            _current.Text = ""; // рядок лишається на місці порожнім — висота панелі не стрибає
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
        long total = Math.Max(1, Interlocked.Read(ref p.BytesTotal));
        long done = Interlocked.Read(ref p.BytesDone), uploaded = Interlocked.Read(ref p.BytesUploaded);
        // Етапи без обсягу (наявність файлів сховища, заголовки пакетів) рухають смугу кількістю файлів —
        // інакше вона стоїть на нулі всю перевірку.
        long filesTotal = Interlocked.Read(ref p.FilesTotal);
        int bar = Interlocked.Read(ref p.BytesTotal) > 0 ? (int)(done * 1000 / total)
                : filesTotal > 0 ? (int)(Interlocked.Read(ref p.FilesDone) * 1000 / filesTotal) : 0;
        bar = Math.Clamp(bar, 0, 1000);
        if (_bar.Value != bar) _bar.Value = bar;
        // Завжди два рядки: перший — обсяг, другий — лічильники і швидкість. Короткі, щоб не переносились.
        var line1 = $"Файлів {Interlocked.Read(ref p.FilesDone):N0} з {Interlocked.Read(ref p.FilesTotal):N0}   •   " +
                    $"{Format.Bytes(done)} з {Format.Bytes(Interlocked.Read(ref p.BytesTotal))}   •   " +
                    $"нових {Format.Bytes(Interlocked.Read(ref p.BytesNew))}   •   записано {Format.Bytes(uploaded)}";
        var parts = new List<string> { $"без змін {Interlocked.Read(ref p.FromCache):N0}", $"помилок {Interlocked.Read(ref p.Errors)}" };
        if (_busy)
        {
            // Швидкість за останні 20 с і оцінка залишку. Під час першого бекапу читання впирається у вивантаження,
            // тож оцінка за швидкістю обробки чесно включає і час на хмару.
            var sec = _clock.Elapsed.TotalSeconds;
            _readRate.Add(sec, done);
            _upRate.Add(sec, uploaded);
            if (_readRate.PerSecond > 0) parts.Add("обробка " + RateMeter.Speed(_readRate.PerSecond));
            if (_upRate.PerSecond > 0) parts.Add("запис у сховище " + RateMeter.Speed(_upRate.PerSecond));
            if (RateMeter.Eta(Interlocked.Read(ref p.BytesTotal) - done, _readRate.PerSecond) is { } eta) parts.Add("залишилось " + RateMeter.Human(eta));
        }
        var text = line1 + Environment.NewLine + string.Join("   •   ", parts);
        if (_details.Text != text) _details.Text = text; // не перемальовувати, якщо нічого не змінилось
        var color = Interlocked.Read(ref p.Errors) > 0 ? Ui.Bad : Ui.Muted;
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
        try { snap = await LoadSnap(name); }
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
        if (_snapList.SelectedItems.Count == 0) { Ui.Error(this, "Оберіть версію ліворуч — її буде порівняно з попередньою."); return; }
        var name = (string)_snapList.SelectedItems[0].Tag!;
        List<string> names;
        try { names = Snapshot.List(_s.Repo); }
        catch (IOException ex) { Ui.Error(this, "Сховище недоступне: " + ex.Message); return; }
        var i = names.IndexOf(name);
        if (i <= 0) { Ui.Error(this, "Це найстаріша версія — порівнювати нема з чим."); return; }
        await ShowDiff(names[i - 1], name);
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
        if (all.Count == 0) { Ui.Error(this, "У сховищі ще немає версій."); return; }
        using var f = new SearchForm(all, _search.Text);
        if (f.ShowDialog(this) == DialogResult.OK && f.Selected is { } sel) StartRestore(sel.Snap, sel.Path);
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
                    : $"Доступна {_offer.Version.ToString(3)} — кнопка «Оновити» на вкладці «Огляд».";
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Показати (або сховати) пропозицію оновлення на «Огляді». Окремо — щоб її видно було і в знімках GUI.</summary>
    internal void ShowUpdateOffer(Core.Update.UpdateOffer? offer)
    {
        _offer = offer;
        _updateRow.Visible = offer is not null;
        if (offer is not null)
            _updateText.Text = $"Доступна нова версія Сховка — {offer.Version.ToString(3)}" +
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
