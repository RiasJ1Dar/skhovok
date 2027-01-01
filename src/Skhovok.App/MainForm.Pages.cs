using System.Diagnostics;
using System.Globalization;
using Skhovok.Core.Settings;

namespace Skhovok.App;

/// <summary>Сторінки меню, крім «Головної»: файли, відновлення, налаштування, журнал, про програму.</summary>
internal sealed partial class MainForm
{
    // мої файли
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, AccessibleName = "Теки й файли, які зберігаються",
    };
    private bool _filling, _batch;
    private readonly CheckBox _autoCheck = Ui.Check("Самі додавати нові проєкти Claude / Codex і нотатки Obsidian");
    private readonly Btn _forgetIgnored = Ui.Link("Повернути прибрані");

    // відновлення
    private readonly ListView _snapList = new() { Dock = DockStyle.Fill, View = System.Windows.Forms.View.Details, MultiSelect = false, AccessibleName = "Версії за датою" };
    private readonly TreeView _tree = new() { Dock = DockStyle.Fill, HideSelection = false, ShowLines = false, FullRowSelect = true, BorderStyle = BorderStyle.None, AccessibleName = "Файли вибраної версії" };
    private readonly TextBox _search = Ui.Field(260);
    private readonly Btn _restoreSel = Ui.Primary("Відновити вибране…");
    private readonly Btn _snapErrors = Ui.Link("Пропущені файли");
    private bool _splitPlaced;

    // налаштування
    private readonly NumericUpDown _keepLast = Ui.Number(999), _keepDaily = Ui.Number(999), _keepWeekly = Ui.Number(999), _keepMonthly = Ui.Number(999), _threads = Ui.Number(64);
    private readonly NumericUpDown _fullEvery = Ui.Number(90), _repackEvery = Ui.Number(365), _guardPct = Ui.Number(100);
    private readonly CheckBox _schedOn = Ui.Check("Робити бекап автоматично");
    private readonly ComboBox _schedDay = Ui.Choice(140), _schedAt = Ui.Choice(84), _keepPreset = Ui.Choice(460);
    private readonly Btn _schedSave = Ui.Primary("Зберегти розклад");
    private readonly CheckBox _verifyHashes = Ui.Check("Перечитувати всі файли, а не лише змінені за датою (довше, зате помітить будь-яку зміну)");
    private readonly CheckBox _notify = Ui.Check("Сповіщати, якщо автоматичний бекап не вдався");
    private readonly CheckBox _guardOn = Ui.Check("Попереджати, якщо за один бекап змінилося або зникло понад");
    private readonly CheckBox _mirrorOn = Ui.Check("Тримати другу копію в теці:");
    private readonly TextBox _mirrorPath = Ui.Field(330);
    private readonly Label _mirrorStatus = Ui.Hint(""), _schedStatus = Ui.Hint(""), _retentionText = Ui.Hint("");
    private static readonly (DayOfWeek? Day, string Title)[] ScheduleDays =
    [
        (null, "щодня"), (DayOfWeek.Monday, "щопонеділка"), (DayOfWeek.Tuesday, "щовівторка"), (DayOfWeek.Wednesday, "щосереди"),
        (DayOfWeek.Thursday, "щочетверга"), (DayOfWeek.Friday, "щоп'ятниці"), (DayOfWeek.Saturday, "щосуботи"), (DayOfWeek.Sunday, "щонеділі"),
    ];
    private static readonly (string Title, int Last, int Daily, int Weekly, int Monthly)[] KeepPresets =
    [
        ("Ощадно — найновіша і по одній за 2 тижні", 1, 0, 2, 0),
        ("Звичайно — 3 останні, по одній за 7 днів і за 4 тижні", 3, 7, 4, 0),
        ("Довга історія — ще й по одній за 12 місяців", 3, 7, 4, 12),
    ];

    // журнал
    private readonly TextBox _log = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None,
        Font = new Font("Consolas", 9.5f), BackColor = Theme.Colors.Card, ForeColor = Theme.Colors.Text, AccessibleName = "Журнал",
    };

    /// <summary>Сторінка без прокрутки: шапка згори, вміст на все місце, що лишилось, і (якщо є) рядок дій унизу.</summary>
    private static Panel Fill(Control body, Control? bottom, params Control[] top)
    {
        var page = new Panel { BackColor = Theme.Colors.Back };
        var head = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(Ui.Px(24), Ui.Px(18), Ui.Px(24), Ui.Px(8)) };
        head.Controls.AddRange(top);
        var frame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(Ui.Px(24), 0, Ui.Px(24), bottom is null ? Ui.Px(16) : 0) };
        frame.Controls.Add(body);
        page.Controls.Add(frame);
        if (bottom is not null)
        {
            var foot = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 1, Padding = new Padding(Ui.Px(24), Ui.Px(8), Ui.Px(24), Ui.Px(12)) };
            foot.Controls.Add(bottom);
            page.Controls.Add(foot);
        }
        page.Controls.Add(head);
        return page;
    }

    // ───────────── мої файли ─────────────

    private readonly CheckBox _sourceDetails = Ui.Check("Показати, що саме зберігається в кожній теці (для досвідчених)");
    internal void ShowSourceDetails(bool on) => _sourceDetails.Checked = on; // для знімків вікон (UiRender)

    private Control BuildSources()
    {
        Ui.Style(_grid);
        _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "on", HeaderText = "", AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = Ui.Px(44), ToolTipText = "Зберігати чи ні" });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "name", HeaderText = "Назва", AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = Ui.Px(180) });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "path", HeaderText = "Де лежить", ReadOnly = true });
        var prof = new DataGridViewComboBoxColumn { Name = "profile", HeaderText = "Що зберігати", AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = Ui.Px(140), FlatStyle = FlatStyle.Flat, DisplayStyle = DataGridViewComboBoxDisplayStyle.ComboBox, Visible = false };
        prof.Items.AddRange(ProfileNames.Values.Cast<object>().ToArray());
        _grid.Columns.Add(prof);
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "excl", HeaderText = "Не зберігати (через ;)", AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = Ui.Px(170), Visible = false });
        _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "github", HeaderText = "GitHub", AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = Ui.Px(76), Visible = false,
            ToolTipText = "Проєкти, які є на GitHub, не зберігати цілком: лише адресу і те, чого там немає" });
        FillGrid();
        // Зміна зберігається одразу. Галочка й список — у мить вибору, а не коли людина перейде на інший рядок.
        _grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_grid.IsCurrentCellDirty && _grid.CurrentCell is DataGridViewCheckBoxCell or DataGridViewComboBoxCell) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _grid.CellValueChanged += (_, _) => { if (!_filling && IsHandleCreated) BeginInvoke(SaveIfEdited); };
        _grid.Paint += (_, e) =>
        {
            if (_grid.Rows.Count > 0) return;
            TextRenderer.DrawText(e.Graphics, "Тут поки порожньо.\nПеретягніть сюди теку з Провідника або натисніть «Додати теку…».", new Font("Segoe UI", 11f),
                _grid.ClientRectangle, Ui.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
        };

        var add = Ui.Primary("Додати теку…", Glyph.Add);
        add.Click += (_, _) => AddSource();
        var addFiles = Ui.Secondary("Додати файли…");
        addFiles.Click += (_, _) => AddFiles();
        var del = Ui.Secondary("Прибрати зі списку");
        del.Click += (_, _) => RemoveSelected();
        del.Enabled = false;
        _grid.SelectionChanged += (_, _) => del.Enabled = _grid.SelectedRows.Count > 0;
        BuildSourcesMenu();

        // Автопошук: теки проєктів, у яких працювали Claude Code і Codex, самі ці агенти й сховища Obsidian.
        new ToolTip { AutoPopDelay = 20000 }.SetToolTip(_autoCheck,
            "Перед кожним бекапом і під час запуску програма дивиться, у яких теках працювали Claude Code і Codex,\n" +
            "і додає ці теки, теки самих агентів з розмовами й пам'яттю та сховища нотаток Obsidian.\n" +
            "Прибране вами зі списку саме не повертається.");
        _autoCheck.Checked = _s.Settings.AutoDiscover.Enabled;
        _autoCheck.CheckedChanged += (_, _) =>
        {
            _s.UpdateSettings(s => s.AutoDiscover.Enabled = _autoCheck.Checked);
            _phase.Text = _autoCheck.Checked ? "Нові проєкти й нотатки додаватимуться самі перед кожним бекапом." : "Нові проєкти самі не додаються.";
        };
        var findNow = Ui.Link("Знайти зараз");
        findNow.Click += (_, _) => DiscoverSources(manual: true);
        _forgetIgnored.Click += (_, _) =>
        {
            _s.UpdateSettings(s => s.AutoDiscover.Ignored.Clear());
            UpdateAutoTexts();
            DiscoverSources(manual: true);
        };
        _lockWhileBusy.AddRange([findNow, _forgetIgnored, _autoCheck]);
        UpdateAutoTexts();

        var details = _sourceDetails;
        var help = Ui.Hint("«Усе підряд» — без винятків. «Проєкт з кодом» — без проміжних файлів збірки (node_modules, bin, obj, target, .venv). " +
                           "«ШІ-агент» — без кешів, замків і файлів входу. Свої винятки: ім'я («*.tmp») або шлях від теки («vendor/winapi*»).\n" +
                           "«GitHub»: від проєктів, які там є, зберігаються лише адреса, ваші коміти поза GitHub, змінені файли й файли поза git — решту дасть GitHub. " +
                           "Це звіряється під час кожного бекапу; за будь-якого сумніву проєкт зберігається цілком. Але якщо проєкт зникне і з комп'ютера, і з GitHub, незмінених файлів у такій копії не буде.");
        help.Visible = false;
        details.CheckedChanged += (_, _) => _grid.Columns["profile"]!.Visible = _grid.Columns["excl"]!.Visible = _grid.Columns["github"]!.Visible = help.Visible = details.Checked;

        var bottom = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Margin = new Padding(0) };
        bottom.Controls.AddRange([Ui.Row(_autoCheck, findNow, _forgetIgnored), details, help]);
        var page = Fill(_grid, bottom,
            Ui.Header("Мої файли", "Усе з галочкою потрапляє в кожен бекап. Теки й файли можна просто перетягнути сюди з Провідника. Зміни зберігаються самі."),
            Ui.Row(add, addFiles, del));
        EnableDrop(_grid);
        EnableDrop(page);
        return page;
    }

    /// <summary>Зберегти правки в таблиці. Під час операції — не зараз: збережеться, щойно вона завершиться (див. RunOp).</summary>
    private void SaveIfEdited()
    {
        if (IsDisposed || GridMatches(_s.Settings.Sources)) return;
        if (_busy) return;
        if (!SaveSources()) FillGrid(); // хибна назва: показано чому, у таблиці — знову збережене
    }

    // ───────────── відновлення ─────────────

    private Control BuildVersions()
    {
        Ui.Style(_snapList);
        _snapList.Columns.Add("Дата", Ui.Px(160));
        _snapList.Columns.Add("Файлів", Ui.Px(70), HorizontalAlignment.Right);
        _snapList.Columns.Add("Обсяг", Ui.Px(80), HorizontalAlignment.Right);
        _snapList.Columns.Add("Комп'ютер", 0);
        _snapList.SelectedIndexChanged += async (_, _) => await OpenSelectedSnapshot();
        _tree.BackColor = Theme.Colors.Card;
        _tree.ForeColor = Theme.Colors.Text;
        _tree.ItemHeight = Ui.Px(26);
        _tree.ImageList = new ImageList { ImageSize = new Size(Ui.Px(18), Ui.Px(18)), ColorDepth = ColorDepth.Depth32Bit };
        _tree.ImageList.Images.Add(Glyph.Draw(Glyph.Folder, Ui.Px(18), Theme.Colors.Accent));
        _tree.ImageList.Images.Add(Glyph.Draw(Glyph.File, Ui.Px(18), Theme.Colors.Muted));
        _tree.BeforeExpand += (_, e) => ExpandNode(e.Node!);
        _tree.AfterSelect += (_, _) => UpdateRestoreButton();
        _tree.NodeMouseDoubleClick += (_, e) => { if (e.Node is { Nodes.Count: 0, Tag: string path }) StartRestore(path); };

        var split = new SplitContainer { Dock = DockStyle.Fill, SplitterWidth = Ui.Px(12), BackColor = Theme.Colors.Back };
        // SplitterDistance можна ставити лише коли контейнер уже має справжню ширину.
        split.SizeChanged += (_, _) => { if (split.Width > Ui.Px(500) && !_splitPlaced) { split.SplitterDistance = Ui.Px(330); _splitPlaced = true; } };
        static Control Step(string title, Control body)
        {
            var box = new Panel { Dock = DockStyle.Fill };
            var frame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(1), BackColor = Theme.Colors.Border };
            frame.Controls.Add(body);
            var t = Ui.Text(title, 10f, FontStyle.Bold);
            t.Dock = DockStyle.Top;
            t.Padding = new Padding(0, 0, 0, Ui.Px(5));
            box.Controls.Add(frame);
            box.Controls.Add(t);
            return box;
        }
        split.Panel1.Controls.Add(Step("1. Оберіть дату", _snapList));
        split.Panel2.Controls.Add(Step("2. Оберіть файл або теку", _tree));

        _restoreSel.Click += (_, _) => { if (_tree.SelectedNode?.Tag is string path) StartRestore(path); };
        var restoreAll = Ui.Secondary("Відновити все за цю дату…");
        restoreAll.Click += (_, _) => StartRestore("");
        var diff = Ui.Link("Що змінилося…");
        diff.Click += async (_, _) => await ShowSelectedDiff();
        _snapErrors.Visible = false;
        _snapErrors.Click += (_, _) => ShowSnapErrors();
        _lockWhileBusy.AddRange([_restoreSel, restoreAll]);

        _search.PlaceholderText = "назва файлу або *.docx";
        _search.AccessibleName = "Пошук файлу в усіх версіях";
        _search.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SearchAllVersions(); } };
        var find = Ui.Secondary("Знайти", Glyph.Search);
        find.Click += async (_, _) => await SearchAllVersions();
        var refresh = Ui.Link("Оновити список", Glyph.Refresh);
        refresh.Click += (_, _) => LoadSnapshots();
        UpdateRestoreButton();
        return Fill(split, Ui.Row(Ui.Inline("3."), _restoreSel, restoreAll, diff, _snapErrors),
            Ui.Header("Відновити", "Поверніть файл таким, яким він був у день бекапу. Теперішні файли не перезаписуються: ви оберете, у яку теку покласти відновлене."),
            Ui.Row(Ui.Inline("Не знаєте дати?"), _search, find, refresh));
    }

    /// <summary>Колонка «Комп'ютер» — лише коли їх кілька; місце їй дає кількість файлів.</summary>
    private void ShowOriginColumn(bool on)
    {
        var w = on ? new[] { 122, 0, 76, 112 } : [160, 70, 80, 0];
        for (int i = 0; i < w.Length; i++) _snapList.Columns[i].Width = Ui.Px(w[i]);
    }

    private void UpdateRestoreButton()
    {
        var path = _tree.SelectedNode?.Tag as string;
        var name = path?[(path.LastIndexOf('/') + 1)..];
        if (name is { Length: > 28 }) name = name[..26] + "…";
        _restoreSel.Text = name is null ? "Відновити вибране…" : $"Відновити «{name}»…";
        _restoreSel.Enabled = path is not null && !_busy;
    }

    // ───────────── налаштування ─────────────

    private Control BuildSettings()
    {
        // ── Вигляд ──
        var look = new Card("Вигляд");
        var themes = Ui.Row();
        foreach (var (mode, title) in Theme.Choices)
        {
            var r = Ui.Radio(title);
            r.Margin = new Padding(0, Ui.Px(5), Ui.Px(20), Ui.Px(5));
            r.Checked = Theme.Mode == mode;
            r.CheckedChanged += (_, _) => { if (r.Checked && Theme.Mode != mode) BeginInvoke(() => SwitchTheme(mode)); };
            themes.Controls.Add(r);
            _lockWhileBusy.Add(r);
        }
        look.Controls.Add(themes);
        look.Controls.Add(Ui.Hint("AMOLED — справжній чорний фон: на OLED-екранах він не світиться."));

        // ── Розклад ──
        var auto = new Card("Автоматичний бекап");
        _schedOn.Checked = Scheduler.IsEnabled();
        _schedDay.Items.AddRange(ScheduleDays.Select(d => (object)d.Title).ToArray());
        _schedDay.SelectedIndex = Math.Max(0, Array.FindIndex(ScheduleDays, d => d.Day == _s.Settings.Schedule.Day));
        var at = _s.Settings.Schedule.At.ToString("HH:mm", CultureInfo.InvariantCulture);
        _schedAt.Items.AddRange(Enumerable.Range(0, 48).Select(i => TimeOnly.MinValue.AddMinutes(i * 30).ToString("HH:mm", CultureInfo.InvariantCulture))
            .Append(at).Distinct().Order(StringComparer.Ordinal).Cast<object>().ToArray());
        _schedAt.SelectedItem = at;
        _schedDay.AccessibleName = "День бекапу";
        _schedAt.AccessibleName = "Час бекапу";
        _schedSave.Click += (_, _) => ApplySchedule();
        _schedOn.CheckedChanged += (_, _) => UpdateScheduleButton();
        _schedDay.SelectedIndexChanged += (_, _) => UpdateScheduleButton();
        _schedAt.SelectedIndexChanged += (_, _) => UpdateScheduleButton();
        auto.Controls.Add(Ui.Row(_schedOn, _schedDay, Ui.Inline("о"), _schedAt, _schedSave));
        auto.Controls.Add(_schedStatus);
        auto.Controls.Add(Ui.Hint("Якщо комп'ютер у цей час вимкнено або немає інтернету, бекап зробиться пізніше сам."));
        _notify.Checked = _s.Settings.Schedule.Notify;
        var testNotify = Ui.Link("Показати пробне сповіщення");
        testNotify.Click += (_, _) => { if (Environment.ProcessPath is { } exe) Process.Start(exe, "notify-test")?.Dispose(); }; // окремим процесом — як бекап за розкладом
        auto.Controls.Add(Ui.Row(_notify, testNotify));

        // ── Версії ──
        var keep = new Card("Скільки старих версій зберігати");
        var ret = _s.Settings.Retention;
        _keepLast.Value = ret.KeepLast; _keepDaily.Value = ret.KeepDaily; _keepWeekly.Value = ret.KeepWeekly; _keepMonthly.Value = ret.KeepMonthly;
        var custom = Ui.Row(Ui.Inline("останніх"), _keepLast, Ui.Inline("за днями"), _keepDaily, Ui.Inline("за тижнями"), _keepWeekly, Ui.Inline("за місяцями"), _keepMonthly);
        _keepPreset.Items.AddRange([.. KeepPresets.Select(k => (object)k.Title), "Власні числа"]);
        _keepPreset.AccessibleName = "Скільки старих версій зберігати";
        var preset = Array.FindIndex(KeepPresets, k => (k.Last, k.Daily, k.Weekly, k.Monthly) == (ret.KeepLast, ret.KeepDaily, ret.KeepWeekly, ret.KeepMonthly));
        _keepPreset.SelectedIndex = preset < 0 ? KeepPresets.Length : preset;
        custom.Visible = preset < 0;
        _keepPreset.SelectedIndexChanged += (_, _) =>
        {
            custom.Visible = _keepPreset.SelectedIndex == KeepPresets.Length;
            if (custom.Visible) return;
            var k = KeepPresets[_keepPreset.SelectedIndex];
            _batch = true; // чотири числа — один запис
            (_keepLast.Value, _keepDaily.Value, _keepWeekly.Value, _keepMonthly.Value) = (k.Last, k.Daily, k.Weekly, k.Monthly);
            _batch = false;
            SaveMaintenanceSettings();
            UpdateMaintenanceTexts();
        };
        var prune = Ui.Secondary("Видалити зайві версії зараз…");
        prune.Click += (_, _) =>
        {
            SaveMaintenanceSettings();
            if (Ui.Ask(this, "Видалити зайві версії?", $"{_s.Settings.Retention.Describe()}\n\nПовернути видалене буде неможливо.", "Видалити", danger: true))
                RunOp("Видалення старих версій", (p, ct) => { var r = _s.Prune(p, ct); return $"Готово: видалено версій {r.SnapshotsRemoved}, звільнено {Core.Backup.Format.Bytes(r.BytesFreed)}."; });
        };
        keep.Controls.Add(_keepPreset);
        keep.Controls.Add(custom);
        keep.Controls.Add(_retentionText);
        keep.Controls.Add(Ui.Row(prune));

        // ── Друга копія ──
        var second = new Card("Друга копія");
        second.Controls.Add(Ui.Hint("Така сама зашифрована копія на зовнішньому диску, флешці чи в мережевій теці — на випадок, якщо щось станеться з першою. " +
                                    "Оновлюється після кожного бекапу. Якщо диск не під'єднано, просто пропускається."));
        _mirrorOn.Checked = _s.Settings.Mirror.Enabled;
        _mirrorPath.ReadOnly = true;
        _mirrorPath.AccessibleName = "Тека другої копії";
        _mirrorPath.Text = _s.Settings.Mirror.Path;
        var pick = Ui.Secondary("Обрати…");
        pick.Click += (_, _) => PickMirrorFolder();
        var mirrorNow = Ui.Link("Оновити другу копію зараз");
        mirrorNow.Margin = new Padding(-Ui.Px(6), 0, 0, 0);
        mirrorNow.Click += (_, _) => StartMirror();
        _mirrorOn.CheckedChanged += (_, _) =>
        {
            if (!_mirrorOn.Checked || _mirrorPath.Text.Length > 0) return;
            PickMirrorFolder();
            if (_mirrorPath.Text.Length == 0) _mirrorOn.Checked = false;
        };
        second.Controls.AddRange([Ui.Row(_mirrorOn, _mirrorPath, pick), _mirrorStatus, mirrorNow]);

        // ── Захист ──
        var guard = new Card("Захист від вірусів, що псують файли");
        _guardOn.Checked = _s.Settings.Guard.Enabled;
        _guardPct.Minimum = 1;
        _guardPct.Value = Math.Clamp(_s.Settings.Guard.ThresholdPercent, 1, 100);
        guard.Controls.Add(Ui.Row(_guardOn, _guardPct, Ui.Inline("% файлів")));
        guard.Controls.Add(Ui.Hint("Тоді старі, ще цілі версії не видаляються, доки ви не подивитесь, що сталося."));

        // ── Пароль ──
        var security = new Card("Пароль");
        var changePw = Ui.Secondary("Змінити пароль…");
        changePw.Click += (_, _) => ChangePassword();
        var forget = Ui.Secondary("Питати пароль щоразу…");
        forget.Click += (_, _) =>
        {
            if (!Ui.Ask(this, "Забути ключ на цьому комп'ютері?",
                    "Сховок питатиме пароль під час кожного запуску, а автоматичний бекап не працюватиме. Переконайтеся, що пам'ятаєте пароль або маєте ключ відновлення.",
                    "Забути ключ", danger: true)) return;
            LocalState.ForgetKey(_s.Repo.Config.RepoId);
            _s.Local.RememberKey = false;
            _s.Local.Save();
            _phase.Text = "Ключ видалено з цього комп'ютера. Наступного разу програма спитає пароль.";
        };
        security.Controls.Add(Ui.Row(changePw, forget));

        // ── Додатково ──
        var more = new Card();
        _fullEvery.Value = Math.Clamp(_s.Settings.Schedule.FullCheckDays, 0, 90);
        _repackEvery.Value = Math.Clamp(_s.Settings.Schedule.RepackDays, 0, 365);
        _threads.Value = Math.Clamp(_s.Settings.Threads, 0, 64);
        _verifyHashes.Checked = _s.Settings.Schedule.VerifyHashes;
        var full = Ui.Secondary("Повна перевірка копій");
        full.Click += (_, _) => RunOp("Повна перевірка", (p, ct) => Summ(_s.Check(true, p, ct)));
        var record = Ui.Link("Записати суми наявних файлів");
        record.Click += (_, _) => RunOp("Запис сум", (p, ct) => $"Додано в SHA256SUMS/MD5SUMS файлів: {_s.RecordSums(p, ct):N0}.");
        var ex = new Expander("Додатково",
            Ui.Row(full, record),
            Ui.Hint("Повна перевірка завантажує всі копії й переконується, що кожен файл відновиться. Потребує стільки ж трафіку, скільки займає сховище."),
            Ui.Row(Ui.Inline("Робити повну перевірку автоматично раз на"), _fullEvery, Ui.Inline("днів (0 — ніколи)")),
            _verifyHashes,
            Ui.Row(Ui.Inline("Ущільнювати сховище раз на"), _repackEvery, Ui.Inline("днів (0 — ніколи)")),
            Ui.Hint("Ущільнення звільняє місце після видалених версій, але завантажує частину даних із хмари, тому не робиться щоразу."),
            Ui.Row(Ui.Inline("Скільки ядер процесора використовувати"), _threads, Ui.Inline("(0 — усі)")));
        more.Controls.Add(ex);

        // Числа й прапорці зберігаються одразу; розклад у Windows — лише кнопкою «Зберегти розклад».
        foreach (var n in new[] { _keepLast, _keepDaily, _keepWeekly, _keepMonthly, _fullEvery, _threads, _repackEvery, _guardPct })
            n.ValueChanged += (_, _) => { if (_batch) return; SaveMaintenanceSettings(); UpdateMaintenanceTexts(); };
        foreach (var c in new[] { _verifyHashes, _notify, _guardOn, _mirrorOn })
            c.CheckedChanged += (_, _) => { SaveMaintenanceSettings(); UpdateMaintenanceTexts(); };
        UpdateMaintenanceTexts();
        UpdateScheduleButton();
        _lockWhileBusy.AddRange([full, record, prune, changePw, mirrorNow, _schedSave]);
        return PageOf("Налаштування", "Зміни зберігаються одразу. Лише розклад треба підтвердити кнопкою.", look, auto, keep, second, guard, security, more);
    }

    /// <summary>Кнопка розкладу з'являється, лише коли є що зберігати.</summary>
    private void UpdateScheduleButton()
    {
        var s = _s.Settings.Schedule;
        var changed = _schedOn.Checked != Scheduler.IsEnabled() ||
                      _schedOn.Checked && (ScheduleDays[Math.Max(0, _schedDay.SelectedIndex)].Day != s.Day ||
                                           _schedAt.SelectedItem as string != s.At.ToString("HH:mm", CultureInfo.InvariantCulture));
        _schedDay.Enabled = _schedAt.Enabled = _schedOn.Checked;
        _schedSave.Visible = changed;
    }

    // ───────────── журнал ─────────────

    private Control BuildLog()
    {
        var reload = Ui.Secondary("Оновити", Glyph.Refresh);
        reload.Click += (_, _) => { _log.Clear(); LoadLogTail(); };
        var openFile = Ui.Secondary("Відкрити файл журналу");
        openFile.Click += (_, _) =>
        {
            if (File.Exists(Log.CurrentFile)) OpenUrl(Log.CurrentFile);
            else Ui.Note(this, "Журнал порожній", "За цей місяць записів ще немає.");
        };
        var folder = Ui.Link("Тека журналів");
        folder.Click += (_, _) => { Directory.CreateDirectory(LocalState.LogDir); Process.Start("explorer.exe", LocalState.LogDir); };
        var frame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(1), BackColor = Theme.Colors.Border };
        frame.Controls.Add(_log);
        return Fill(frame, null, Ui.Header("Журнал", "Що робила програма, зокрема й автоматичні бекапи без вікна. Найновіше — внизу."), Ui.Row(reload, openFile, folder));
    }

    // ───────────── про програму ─────────────

    private Control BuildAbout()
    {
        var update = new Card("Оновлення");
        var checkUpd = Ui.Secondary("Перевірити оновлення", Glyph.Refresh);
        checkUpd.Click += (_, _) => CheckForUpdates(manual: true);
        var autoUpd = Ui.Check("Перевіряти нові версії автоматично");
        autoUpd.Checked = _s.Settings.Updates.AutoCheck;
        autoUpd.CheckedChanged += (_, _) =>
        {
            _s.UpdateSettings(s => s.Updates.AutoCheck = autoUpd.Checked);
            if (autoUpd.Checked && UpdateFlow.AutoCheckAllowed) _updateTimer.Start(); else _updateTimer.Stop();
        };
        _updateStatus.MaximumSize = new Size(Ui.Px(420), 0);
        update.Controls.AddRange([Ui.Row(checkUpd, _updateStatus), autoUpd, Ui.Hint("Нова версія ставиться, лише коли ви натиснете «Оновити». Кожне оновлення підписане й перевіряється перед встановленням.")]);

        var safety = new Card("Як захищено ваші файли");
        safety.Controls.Add(Ui.Text("Файли шифруються на цьому комп'ютері ще до відправлення. Без пароля або ключа відновлення їх не прочитає ніхто — ні Google, ні автор програми."));
        safety.Controls.Add(Ui.Text("Програма звертається лише до Google (вхід і ваш Диск, де бачить тільки створені нею файли) та до GitHub по оновлення. Пароль Google ви вводите в браузері, програма його не бачить."));
        safety.Controls.Add(new Expander("Технічні подробиці", Ui.Hint(
            "Шифрування: ДСТУ 7624 «Калина-512», поверх — AES-256; автентичність — HMAC-SHA512.\n" +
            "Пароль перетворюється на ключ через Argon2id. Цілісність кожного файлу — ДСТУ 7564 «Купина-512».\n" +
            "Кожен файл після завантаження в Google Drive звіряється з MD5, який порахував Google.\n" +
            "Сховок не є сертифікованим засобом криптографічного захисту інформації: він для особистих резервних копій, а не для службової чи державної інформації.")));

        var here = new Card("На цьому комп'ютері");
        var signedIn = StorageLocation.LoadToken() is not null;
        here.Controls.Add(Ui.Hint($"Програма: {Application.ExecutablePath}\nНалаштування і журнал: {LocalState.Dir}\nСховище: {_s.Local.RepoPath}\n" +
                                  "Google: " + (signedIn ? "вхід виконано" + (StorageLocation.Account is { } a ? $" ({a})" : "") : "вхід не виконано")));
        var openDir = Ui.Secondary("Відкрити теку налаштувань");
        openDir.Click += (_, _) => { Directory.CreateDirectory(LocalState.Dir); Process.Start("explorer.exe", LocalState.Dir); };
        var copy = Ui.Secondary("Копіювати відомості для звернення");
        copy.Click += (_, _) =>
        {
            // Для повідомлення про помилку: версія і система, без пароля, ключа, адреси акаунта й шляхів до ваших тек.
            Clipboard.SetText($"Сховок {AppInfo.Informational}\n{System.Runtime.InteropServices.RuntimeInformation.OSDescription}\n" +
                              $".NET {Environment.Version}\nСховище: {(StorageLocation.IsDrive(_s.Local.RepoPath) ? "Google Drive (API)" : "тека")}");
            _phase.Text = "Відомості про версію скопійовано — без пароля, ключа і ваших шляхів.";
        };
        here.Controls.Add(Ui.Row(openDir, copy));

        var license = new Card("Ліцензія");
        license.Controls.Add(Ui.Hint("Вільна програма під GNU GPL версії 3: її можна використовувати, змінювати й поширювати, але змінені версії мають лишатися відкритими " +
                                     "під тією ж ліцензією. Без жодних гарантій. Тексти ліцензій лежать поруч із програмою."));
        var site = Ui.Link("Сайт програми");
        site.Click += (_, _) => OpenUrl(AppInfo.Site);
        var source = Ui.Link("Вихідний код");
        source.Click += (_, _) => OpenUrl(AppInfo.Source);
        license.Controls.Add(Ui.Row(site, source));
        license.Controls.Add(Ui.Text($"© 2026 Tertipliatsky. .NET {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}.", 8.75f, color: Ui.Muted));

        return PageOf("Сховок " + AppInfo.Version, "Зашифровані резервні копії ваших файлів. Безкоштовно, без реклами й без збору даних." +
                      (AppInfo.Commit.Length > 0 ? $" Збірка {AppInfo.Commit}." : ""), update, safety, here, license);
    }
}
