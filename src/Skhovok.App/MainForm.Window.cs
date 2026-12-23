using System.Diagnostics;
using System.Text.RegularExpressions;
using Skhovok.Core.Backup;
using Skhovok.Core.Repo;
using Skhovok.Core.Settings;
using Skhovok.Core.Storage;

namespace Skhovok.App;

internal enum PageId { Home, Files, Restore, Receive, Settings, Hash, Log, About }

/// <summary>Каркас головного вікна: бічне меню, сторінки, смуга прогресу і «Головна».</summary>
internal sealed partial class MainForm : Form
{
    private readonly Session _s;

    // меню і сторінки
    private readonly Panel _host = new() { Dock = DockStyle.Fill };
    private readonly Dictionary<PageId, Control> _pages = [];
    private readonly Dictionary<PageId, NavItem> _nav = [];
    public PageId Page { get; private set; } = PageId.Home;

    /// <summary>Де було вікно — щоб після зміни теми нове відкрилося там само й на тій самій сторінці.</summary>
    internal sealed record View(PageId Page, Rectangle Bounds, bool Maximized, Core.Update.UpdateOffer? Offer);
    /// <summary>Не null — вікно закрилося лише для того, щоб відкритися в іншій темі.</summary>
    internal View? Reopen { get; private set; }

    /// <summary>Просить <see cref="Shell"/> замінити це вікно новим із тим самим виглядом (<see cref="Reopen"/>).</summary>
    internal event Action? Reopening;

    // нижня панель прогресу
    private readonly Bar _bar = new() { Dock = DockStyle.Top, Margin = new Padding(0, Ui.Px(4), 0, Ui.Px(4)), Visible = false };
    private readonly Label _phase = Ui.Text("Готовий до роботи", 9.75f, FontStyle.Bold);
    private readonly Label _details = Ui.Hint("");
    private readonly Label _current = Ui.Text("", 8.5f, color: Ui.Muted);
    private readonly Btn _cancel = Ui.Secondary("Зупинити");
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private BackupProgress? _progress;
    private CancellationTokenSource? _cts;
    private bool _busy;
    private readonly List<Control> _lockWhileBusy = [];

    // головна
    private readonly StatusCard _status = new();
    private readonly Label _factStorage = Fact(), _factVersions = Fact(), _factSources = Fact(), _factSchedule = Fact(), _factCheck = Fact(), _factLast = Fact(), _factMirror = Fact();
    private readonly Label _gdriveHint = Ui.Hint("");
    private readonly Btn _goSchedule = Ui.Primary("Налаштувати автоматичний бекап");
    private readonly Btn _goFiles = Ui.Primary("Обрати теки й файли");
    private readonly Btn _goLog = Ui.Secondary("Показати журнал");
    private readonly Btn _goReceive = Ui.Primary("Подивитися");
    private readonly Btn _guardDiff = Ui.Primary("Переглянути зміни…");
    private readonly Btn _guardOk = Ui.Secondary("Це мої зміни — усе гаразд");

    // оновлення програми
    private readonly Card _updateCard = new() { Visible = false };
    private readonly Label _updateText = Ui.Text("", 10.5f, FontStyle.Bold, Ui.Accent);
    private readonly Btn _updateGo = Ui.Primary("Оновити");
    private readonly Btn _updateNotes = Ui.Link("Що нового");
    private readonly Label _updateStatus = Ui.Inline("", Ui.Muted);
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 12 * 3600 * 1000 };
    private Core.Update.UpdateOffer? _offer;
    private bool _checkingUpdate;

    // швидкість і скільки лишилось
    private readonly Stopwatch _clock = new();
    private RateMeter _readRate = new(), _upRate = new();

    static Label Fact() { var l = Ui.Text(""); l.MaximumSize = new Size(Ui.ContentWidth - Ui.Px(220), 0); return l; }

    // У режимі знімків GUI (SKHOVOK_HOME) справжню задачу Windows і мережу не чіпаємо.
    static bool Isolated => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SKHOVOK_HOME"));

    public MainForm(Session session, View? view = null)
    {
        _s = session;
        Text = AppInfo.Title("зашифровані резервні копії");
        Icon = AppIcon.Get();
        Font = new Font("Segoe UI", 9.75f);
        BackColor = Theme.Colors.Back;
        ForeColor = Theme.Colors.Text;
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        MinimumSize = new Size(Math.Min(area.Width, Ui.ContentWidth + Ui.Px(300)), Math.Min(area.Height, Ui.Px(520)));
        Size = new Size(MinimumSize.Width, Math.Min(area.Height, Ui.Px(720)));
        StartPosition = FormStartPosition.CenterScreen;
        if (view is not null)
        {
            StartPosition = FormStartPosition.Manual;
            Bounds = view.Bounds;
            if (view.Maximized) WindowState = FormWindowState.Maximized;
        }

        _pages[PageId.Home] = BuildHome();
        _pages[PageId.Files] = BuildSources();
        _pages[PageId.Restore] = BuildVersions();
        _pages[PageId.Receive] = BuildReceive();
        _pages[PageId.Settings] = BuildSettings();
        _pages[PageId.Hash] = new HashPanel(_s);
        _pages[PageId.Log] = BuildLog();
        _pages[PageId.About] = BuildAbout();
        foreach (var p in _pages.Values)
        {
            p.Dock = DockStyle.Fill;
            p.Visible = false;
            _host.Controls.Add(p);
        }
        Controls.Add(_host);
        Controls.Add(BuildProgressPanel());
        Controls.Add(BuildNav());
        Go(view?.Page ?? PageId.Home);

        _timer.Tick += (_, _) => PumpProgress();
        FormClosing += OnClosing;
        FormClosed += (_, _) => { _timer.Dispose(); _updateTimer.Dispose(); };
        Activated += (_, _) =>
        {
            PickUpExternalSettings();
            if (Theme.IsStale && !_busy) BeginInvoke(() => SwitchTheme(Theme.Mode)); // Windows перемкнули на темну чи світлу
        };
        Shown += (_, _) => OnFirstShown(view);
    }

    private void OnFirstShown(View? view)
    {
        LoadLogTail();
        if (view is not null) ShowUpdateOffer(view.Offer);
        else
        {
            try
            {
                if (!Isolated && Scheduler.Repair(_s.Settings.Schedule) is { } done) Log.Write(done);
                if (Scheduler.SyncReceive(_s.Settings.Receive) is { } got) Log.Write(got);
            }
            catch (InvalidOperationException ex) { Log.Write("Не вдалося оновити задачу розкладу: " + ex.Message); }
            if (_s.Settings.AutoDiscover.Enabled) DiscoverSources(manual: false);
            _ = Task.Run(UpdateFlow.AfterStart);
        }
        RefreshOverview();
        _updateTimer.Tick += (_, _) => { if (_s.Settings.Updates.AutoCheck) CheckForUpdates(manual: false); };
        if (UpdateFlow.AutoCheckAllowed && _s.Settings.Updates.AutoCheck)
        {
            // Не одразу: спершу вікно, автопошук тек і огляд. Далі — раз на 12 годин, поки вікно відкрите.
            var first = new System.Windows.Forms.Timer { Interval = 5000 };
            first.Tick += (_, _) => { first.Stop(); first.Dispose(); if (!IsDisposed) CheckForUpdates(manual: false); };
            first.Start();
            _updateTimer.Start();
        }
        // Вхід зроблено версією, що ще не запам'ятовувала адресу акаунта, — дізнатись один раз у фоні.
        if (StorageLocation.IsDrive(_s.Local.RepoPath) && StorageLocation.Account is null && !Isolated)
            _ = this.OffUi(StorageLocation.RefreshAccount).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && t.Result is not null && !IsDisposed) RefreshOverview();
            }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // ───────────── меню ─────────────

    private Control BuildNav()
    {
        var side = new TableLayoutPanel
        {
            Dock = DockStyle.Left, Width = Ui.Px(216), ColumnCount = 1, BackColor = Theme.Colors.Side,
            Padding = new Padding(Ui.Px(10), Ui.Px(16), Ui.Px(10), Ui.Px(12)), AccessibleRole = AccessibleRole.PageTabList, AccessibleName = "Меню",
        };
        side.Paint += (_, e) => // тонка межа: в AMOLED меню і сторінка однаково чорні
        {
            using var pen = new Pen(Theme.Colors.Border);
            e.Graphics.DrawLine(pen, side.Width - 1, 0, side.Width - 1, side.Height);
        };
        void Add(PageId id, string text, string glyph)
        {
            var item = new NavItem(text, glyph);
            item.Click += (_, _) => Go(id);
            _nav[id] = item;
            side.Controls.Add(item);
        }
        Add(PageId.Home, "Головна", Glyph.Home);
        Add(PageId.Files, "Мої файли", Glyph.Folder);
        Add(PageId.Restore, "Відновити", Glyph.Restore);
        Add(PageId.Receive, "З іншого ПК", Glyph.Pc);
        Add(PageId.Settings, "Налаштування", Glyph.Settings);
        side.Controls.Add(new Label { Text = "Інструменти", AutoSize = true, Font = new Font("Segoe UI", 8.75f), ForeColor = Theme.Colors.Muted, Margin = new Padding(Ui.Px(14), Ui.Px(20), 0, Ui.Px(6)) });
        Add(PageId.Hash, "Перевірка файлу", Glyph.Hash);
        Add(PageId.Log, "Журнал", Glyph.Log);
        var gap = side.Controls.Count; // порожній рядок, що розтягується: «Про програму» завжди внизу
        side.Controls.Add(new Panel { Size = Size.Empty, Margin = Padding.Empty, BackColor = Theme.Colors.Side });
        Add(PageId.About, "Про програму", Glyph.Info);
        side.RowStyles.Clear();
        for (int i = 0; i < side.Controls.Count; i++)
            side.RowStyles.Add(i == gap ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
        return side;
    }

    internal void Go(PageId id)
    {
        Page = id;
        var show = _pages[id];
        show.Visible = true;
        show.BringToFront();
        foreach (var (k, p) in _pages) if (k != id) p.Visible = false;
        foreach (var (k, n) in _nav) n.Selected = k == id;
        if (id == PageId.Receive) RefreshReceive();
        if (id == PageId.Restore && _snapList.Items.Count == 0 && IsHandleCreated) LoadSnapshots();
    }

    /// <summary>Ctrl+1…8 — сторінки меню по порядку.</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if ((key & Keys.Modifiers) == Keys.Control && (key & Keys.KeyCode) is >= Keys.D1 and <= Keys.D8 and var k)
        {
            Go((PageId)(k - Keys.D1));
            return true;
        }
        return base.ProcessCmdKey(ref msg, key);
    }

    /// <summary>Застосувати тему: кольори рідних контролів Windows задаються під час створення, тож вікно перевідкривається на тому ж місці.</summary>
    internal void SwitchTheme(ThemeMode mode)
    {
        if (_busy || Reopen is not null) return;
        if (_s.Settings.Appearance.Theme != mode) _s.UpdateSettings(s => s.Appearance.Theme = mode);
        Theme.Apply(mode);
        Reopen = new View(Page, WindowState == FormWindowState.Normal ? Bounds : RestoreBounds, WindowState == FormWindowState.Maximized, _offer);
        Reopening?.Invoke();
    }

    /// <summary>Сторінка з прокруткою: заголовок і картки одна під одною.</summary>
    internal static Panel PageOf(string title, string? about, params Control[] items)
    {
        var page = new Panel { BackColor = Theme.Colors.Back, AutoScroll = true };
        var col = Ui.Column();
        col.Dock = DockStyle.Top; // з Fill сторінка не прокручується і нижні рядки обрізаються
        col.Controls.Add(Ui.Header(title, about));
        col.Controls.AddRange(items);
        page.Controls.Add(col);
        return page;
    }

    // ───────────── прогрес ─────────────

    private Control BuildProgressPanel()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 2, BackColor = Theme.Colors.Side,
            Padding = new Padding(Ui.Px(24), Ui.Px(8), Ui.Px(20), Ui.Px(8)),
        };
        panel.Paint += (_, e) => { using var pen = new Pen(Theme.Colors.Border); e.Graphics.DrawLine(pen, 0, 0, panel.Width, 0); };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var col = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, Margin = new Padding(0) };
        col.Controls.AddRange([_phase, _bar, _details, _current]);
        // Рядки підсумку — завжди рівно два і фіксованої висоти. Інакше рядок швидкості то з'являвся, то зникав,
        // а довгий рядок переносився: панель міняла висоту кілька разів на секунду, і все вікно над нею блимало.
        foreach (var l in new[] { _details, _current })
        {
            l.AutoSize = false;
            l.MaximumSize = Size.Empty;
            l.AutoEllipsis = true;
            l.Dock = DockStyle.Fill;
            l.Visible = false; // порожні рядки не займають місця, поки нічого не йде
        }
        _details.Height = _details.Font.Height * 2 + 6;
        _current.Height = _current.Font.Height + 4;
        panel.Controls.Add(col, 0, 0);
        _cancel.Enabled = false;
        _cancel.Visible = false; // видно лише під час операції
        _cancel.Click += (_, _) => { _cts?.Cancel(); _cancel.Enabled = false; _phase.Text = "Зупиняю…"; };
        panel.Controls.Add(_cancel, 1, 0);
        return panel;
    }

    // ───────────── головна ─────────────

    private Control BuildHome()
    {
        _guardDiff.Click += async (_, _) => await ShowGuardDiff();
        _guardOk.Click += (_, _) =>
        {
            if (!Ui.Ask(this, "Ви впевнені, що це ваші зміни?",
                    "Після цього програма знову видалятиме старі версії за розкладом.\n\nЯкщо файли зашифровано вірусом — не підтверджуйте: спершу відновіть їх з попередньої версії.",
                    "Так, зміни мої", danger: true)) return;
            _s.AcknowledgeGuard();
            RefreshOverview();
        };
        _goSchedule.Click += (_, _) => Go(PageId.Settings);
        _goFiles.Click += (_, _) => Go(PageId.Files);
        _goLog.Click += (_, _) => Go(PageId.Log);
        _goReceive.Click += (_, _) => Go(PageId.Receive);

        _updateGo.Click += (_, _) => StartUpdate();
        _updateNotes.Click += (_, _) => { if (_offer is not null) OpenUrl(_offer.Page.AbsoluteUri); };
        _updateCard.Controls.Add(_updateText);
        _updateCard.Controls.Add(Ui.Row(_updateGo, _updateNotes));
        _lockWhileBusy.Add(_updateGo);

        var backup = Ui.Primary("Зробити бекап зараз", Glyph.Cloud);
        backup.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
        backup.Click += (_, _) => StartBackup();
        var restore = Ui.Secondary("Відновити файл…", Glyph.Restore);
        restore.Click += (_, _) => Go(PageId.Restore);
        var quick = Ui.Secondary("Перевірити копії", Glyph.Good);
        quick.Click += (_, _) => RunOp("Перевірка копій", (p, ct) => Summ(_s.Check(false, p, ct)));
        foreach (var b in new[] { restore, quick }) b.MinimumSize = new Size(0, backup.GetPreferredSize(Size.Empty).Height);
        _lockWhileBusy.AddRange([backup, quick]);
        var row = Ui.Row(backup, restore, quick);
        row.Margin = new Padding(0, 0, 0, Ui.Px(10));

        var card = new Card("Коротко");
        var facts = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, Margin = new Padding(0) };
        facts.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Ui.Px(170)));
        facts.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foreach (var (name, value) in new (string, Label)[]
        {
            ("Востаннє", _factLast), ("Автоматично", _factSchedule), ("Що зберігається", _factSources), ("Де лежать копії", _factStorage),
            ("Версії", _factVersions), ("Друга копія", _factMirror), ("Повна перевірка", _factCheck),
        })
        {
            facts.Controls.Add(Ui.Text(name, color: Ui.Muted));
            facts.Controls.Add(value);
        }
        card.Controls.Add(facts);
        card.Controls.Add(_gdriveHint);
        var open = Ui.Link(StorageLocation.IsDrive(_s.Local.RepoPath) ? "Відкрити Google Drive" : "Відкрити теку з копіями");
        open.Margin = new Padding(-Ui.Px(6), 0, 0, 0);
        open.Click += (_, _) =>
        {
            if (StorageLocation.IsDrive(_s.Local.RepoPath)) OpenUrl("https://drive.google.com/drive/my-drive");
            else Process.Start("explorer.exe", _s.Local.RepoPath);
        };
        card.Controls.Add(open);
        return PageOf("Головна", null, _status, _updateCard, row, card,
            Ui.Hint("Копії зашифровано ще на цьому комп'ютері. Без вашого пароля чи ключа відновлення їх не прочитає ніхто, навіть Google."));
    }

    static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();

    /// <summary>
    /// Бекап зроблено, перевірки пройшли, але кілька файлів не прочитались (їх тримала інша програма): скільки саме.
    /// Це не «бекап не вдався», і лякати червоним не треба. 0 — справжній збій або все гаразд.
    /// </summary>
    internal static int OnlySkippedFiles(bool ok, string kind, string summary)
    {
        if (ok || !kind.StartsWith("Бекап", StringComparison.Ordinal) || !summary.StartsWith("знімок ", StringComparison.Ordinal)) return 0;
        if (summary.Contains("ПЕРЕВІРКА:") || summary.Contains("ДРУГА КОПІЯ НЕ") || summary.Contains("ПІДОЗРІЛО")) return 0;
        return Regex.Match(summary, @", помилок (\d+)") is { Success: true } m && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
    }

    internal static string Plural(long n, string one, string few, string many) =>
        n % 10 == 1 && n % 100 != 11 ? one : n % 10 is >= 2 and <= 4 && (n % 100 is < 12 or > 14) ? few : many;

    // ── для знімків вікон (UiRender) ──
    internal Control PageControl(PageId id) => _pages[id];
    internal string PhaseText => _phase.Text;
    internal bool Busy => _busy;
    internal bool ProgressShown => _bar.Visible || _cancel.Visible;
    internal void ClickStop() => _cancel.PerformClick();
    internal void SetRow(int row, bool on) { _grid.Rows[row].Cells["on"].Value = on; SaveIfEdited(); }
    internal void ShowState(StatusLevel level, string title, string text) => _status.Show(level, title, text);
    internal void ExpandFirst() { if (_tree.Nodes.Count > 0) { _tree.Nodes[0].Expand(); _tree.SelectedNode = _tree.Nodes[0].FirstNode ?? _tree.Nodes[0]; } }

    internal void RefreshOverview()
    {
        // Бекап за розкладом міг відпрацювати, поки вікно відкрите: його дата й підсумок — у local.json.
        try { _s.Local.Sync(); }
        catch (IOException ex) { Log.Write("Головна: стан із local.json не перечитано — " + ex.Message); }
        var sched = _s.Settings.Schedule;
        var schedOn = Scheduler.IsEnabled();
        var lastOk = _s.Local.LastBackupOk()?.ToLocalTime();
        var now = DateTime.Now;
        var on = _s.Settings.Sources.Count(x => x.Enabled);
        var skipped = OnlySkippedFiles(_s.Local.LastRunOk, _s.Local.LastRunKind, _s.Local.LastRunSummary);

        var cancelled = _s.Local.LastRunSummary == "скасовано"; // людина зупинила сама — це не збій

        // Картка стану: одна відповідь на «чи все гаразд» і одна дія. Підозра на шифрувальник — найважливіше.
        var guard = _s.ActiveGuard;
        if (guard is not null)
            _status.Show(StatusLevel.Bad, "Змінилося підозріло багато файлів",
                $"Бекап {Human(guard.TimeUtc.ToLocalTime())}: {guard.Summary}.\nТак буває, коли вірус псує файли. Перегляньте зміни. Якщо файли пошкоджено — " +
                "відновіть їх з попередньої версії. Старі версії до вашої відповіді не видаляються.", _guardDiff, _guardOk);
        else if (_s.HeldReceives() is [var held, ..])
            _status.Show(StatusLevel.Warn, "Отримання теки з іншого комп'ютера зупинено",
                $"«{held.Item.Source}»: {held.State.Hold}. Так буває, коли файли там зіпсував вірус. Файли тут не змінено.", _goReceive);
        else if (on == 0 && _s.Settings.Receive.Items.Any(i => i.Enabled))
            _status.Show(StatusLevel.Info, "Цей комп'ютер лише отримує теки з іншого",
                "Власні файли він не зберігає. Щоб зберігав — оберіть теки в «Моїх файлах».", _goFiles);
        else if (on == 0)
            _status.Show(StatusLevel.Info, "Крок 1 з 3: оберіть, що зберігати", "Додайте теки й файли, які шкода втратити: документи, фото, проєкти.", _goFiles);
        else if (_s.Local.LastRunUtc is { } t && !_s.Local.LastRunOk && skipped == 0 && !cancelled)
            _status.Show(StatusLevel.Bad, _s.Local.LastRunKind.StartsWith("Бекап") ? "Останній бекап не вдався" : "Остання дія не вдалася",
                $"{_s.Local.LastRunKind}, {Human(t.ToLocalTime())}: {_s.Local.LastRunSummary}.\n" +
                (lastOk is null ? "" : "Попередні копії на місці. ") + "Спробуйте ще раз; якщо повториться — подробиці в журналі.", _goLog);
        else if (lastOk is null)
            _status.Show(StatusLevel.Info, "Крок 2 з 3: зробіть перший бекап",
                "Натисніть «Зробити бекап зараз». Перший раз копіюється все, і це може тривати довго; далі — лише зміни.");
        else if (schedOn && sched.BackupDue(lastOk, now))
            _status.Show(StatusLevel.Warn, "Бекап запізнюється",
                $"Останній — {Human(lastOk.Value)}. Він почнеться сам, щойно буде змога, або натисніть «Зробити бекап зараз».");
        else if (!schedOn)
            _status.Show(StatusLevel.Warn, "Крок 3 з 3: увімкніть автоматичний бекап",
                $"Останній бекап — {Human(lastOk.Value)}. Увімкніть розклад, і копії робитимуться самі.", _goSchedule);
        else if (skipped > 0)
            _status.Show(StatusLevel.Warn, $"Бекап зроблено, але {skipped:N0} {Plural(skipped, "файл", "файли", "файлів")} пропущено",
                $"Решту збережено {Human(lastOk.Value)}. Зазвичай такий файл саме тримала відкритим інша програма, і наступного разу він збережеться. Назва — в журналі.", _goLog);
        else
            _status.Show(StatusLevel.Good, "Усе гаразд", $"Останній бекап — {Human(lastOk.Value)}. Наступний — {HumanNext(sched.NextSlot(now))}.");

        _factStorage.Text = StorageLocation.IsDrive(_s.Local.RepoPath)
            ? $"Google Drive{(StorageLocation.Account is { } acc ? $" ({acc})" : "")}, тека «{GoogleDriveStorage.RootNameOf(_s.Local.RepoPath)}»"
            : _s.Local.RepoPath;
        _factLast.Text = _s.Local.LastRunUtc is { } lr
            ? $"{_s.Local.LastRunKind}, {Human(lr.ToLocalTime())} — {(_s.Local.LastRunOk ? "успішно" : skipped > 0 ? "зроблено, є пропущені файли" : cancelled ? "зупинено" : "не вдалося")}"
            : "ще нічого не робили";
        _factLast.ForeColor = _s.Local.LastRunUtc is null ? Ui.Muted : _s.Local.LastRunOk ? Ui.Good : skipped > 0 || cancelled ? Ui.Warn : Ui.Bad;
        try
        {
            var snaps = Snapshot.List(_s.Repo);
            _factVersions.Text = snaps.Count == 0 ? "ще немає"
                : $"{snaps.Count}, найновіша — {Human(Snapshot.TimeFromName(snaps[^1]).ToLocalTime())}";
            _factVersions.ForeColor = Ui.Fore;
        }
        catch (IOException ex) { _factVersions.Text = "сховище недоступне: " + ex.Message; _factVersions.ForeColor = Ui.Bad; }
        var files = _s.Settings.Sources.Count(x => x.Enabled && File.Exists(x.Path));
        var dirs = on - files;
        _factSources.Text = on == 0 ? "нічого не вибрано"
            : string.Join(" і ", new[] { dirs > 0 ? $"{dirs} {Plural(dirs, "тека", "теки", "тек")}" : "", files > 0 ? $"{files} {Plural(files, "окремий файл", "окремі файли", "окремих файлів")}" : "" }.Where(x => x.Length > 0));
        _factSources.ForeColor = on == 0 ? Ui.Bad : Ui.Fore;
        _factSchedule.Text = schedOn ? $"{sched.Describe()}; наступний — {HumanNext(sched.NextSlot(now))}" : "вимкнено";
        _factSchedule.ForeColor = schedOn ? Ui.Fore : Ui.Warn;
        _factCheck.Text = (_s.Local.LastFullCheck(_s.Repo.Config.RepoId)?.ToLocalTime() is { } fc ? Human(fc) : "ще не було") +
                          (schedOn && sched.FullCheckDays > 0 ? $"; сама — раз на {sched.FullCheckDays} {Plural(sched.FullCheckDays, "день", "дні", "днів")}" : "");
        var mirror = _s.Settings.Mirror;
        _factMirror.Text = !mirror.Enabled || mirror.Path.Length == 0
            ? "немає (можна ввімкнути в налаштуваннях)"
            : $"{mirror.Path}; " + (_s.LastMirror is { } lm ? $"оновлено {Human(lm.ToLocalTime())}" : "ще не оновлювалась") +
              (Session.MirrorReachable(mirror.Path) ? "" : "; диск зараз не під'єднано");
        _factMirror.ForeColor = !mirror.Enabled ? Ui.Muted
            : _s.LastMirror is { } m2 && DateTime.UtcNow - m2 < TimeSpan.FromDays(15) ? Ui.Fore : Ui.Warn;
        _gdriveHint.Text = StorageLocation.IsDrive(_s.Local.RepoPath) ? ""
            : _s.Local.RepoPath.StartsWith("G:", StringComparison.OrdinalIgnoreCase)
            ? "У хмару файли вивантажує Google Drive для ПК. Після великого бекапу не вимикайте комп'ютер, доки його значок біля годинника не покаже, що синхронізацію завершено."
            : "Копії лежать лише в цій теці. Якщо вона на тому самому диску, що й файли, поломка диска знищить і те, і те.";
        _gdriveHint.Visible = _gdriveHint.Text.Length > 0;
    }
}

/// <summary>Тримає програму, поки головне вікно перевідкривається в іншій темі.</summary>
internal sealed class Shell : ApplicationContext
{
    private readonly Session _s;
    public Shell(Session s, MainForm.View? view = null) { _s = s; Open(view); }

    /// <summary>
    /// Старе вікно закривається лише після того, як нове намальоване на його місці: побудова триває відчутний час,
    /// і без цього програма на мить зникала з екрана, ніби впала.
    /// </summary>
    private void Open(MainForm.View? view)
    {
        var old = MainForm;
        var next = new MainForm(_s, view);
        next.Reopening += () => Open(next.Reopen);
        MainForm = next; // до закриття старого: інакше його закриття завершило б програму
        next.Show();
        next.Update();
        old?.Close();
    }
}
