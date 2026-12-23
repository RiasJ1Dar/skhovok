using System.Diagnostics;
using Skhovok.Core.Backup;
using Skhovok.Core.Repo;
using Skhovok.Core.Settings;

namespace Skhovok.App;

/// <summary>Сторінка «З іншого ПК»: які теки інших комп'ютерів з'являються тут, куди і як часто.</summary>
internal sealed partial class MainForm
{
    private readonly DataGridView _recv = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, AccessibleName = "Теки з інших комп'ютерів",
    };
    private readonly ComboBox _recvEvery = Ui.Choice(200);
    private readonly Card _recvHold = new("Отримання зупинено") { Visible = false };
    private readonly Label _recvHoldText = Ui.Text("");
    private static readonly (string Title, int Hours)[] ReceiveEvery = [("кожні 2 години", 2), ("раз на день", 24), ("лише кнопкою", 0)];
    private bool _recvFilling;

    private Control BuildReceive()
    {
        Ui.Style(_recv);
        _recv.Columns.Add(new DataGridViewCheckBoxColumn { Name = "on", HeaderText = "", AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = Ui.Px(44), ToolTipText = "Отримувати чи ні" });
        _recv.Columns.Add(new DataGridViewTextBoxColumn { Name = "what", HeaderText = "Тека", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = Ui.Px(150) });
        _recv.Columns.Add(new DataGridViewTextBoxColumn { Name = "from", HeaderText = "З комп'ютера", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = Ui.Px(130) });
        _recv.Columns.Add(new DataGridViewTextBoxColumn { Name = "to", HeaderText = "Куди", ReadOnly = true });
        _recv.Columns.Add(new DataGridViewTextBoxColumn { Name = "state", HeaderText = "Стан", ReadOnly = true });
        _recv.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_recv.IsCurrentCellDirty && _recv.CurrentCell is DataGridViewCheckBoxCell) _recv.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _recv.CellValueChanged += (_, e) =>
        {
            if (_recvFilling || e.RowIndex < 0) return;
            var on = _recv.Rows[e.RowIndex].Cells["on"].Value is true;
            ChangeReceive((ReceiveItem)_recv.Rows[e.RowIndex].Tag!, i => i.Enabled = on);
        };
        _recv.Paint += (_, e) =>
        {
            if (_recv.Rows.Count > 0) return;
            TextRenderer.DrawText(e.Graphics, "Тут поки порожньо.\nНа іншому комп'ютері Сховок має зробити бекап у це саме сховище.\nПотім натисніть «Додати теку…».",
                new Font("Segoe UI", 11f), _recv.ClientRectangle, Ui.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
        };

        var add = Ui.Primary("Додати теку…", Glyph.Add);
        add.Click += async (_, _) => await AddReceive();
        var now = Ui.Secondary("Отримати зараз", Glyph.Sync);
        now.Click += (_, _) => StartReceive();
        var open = Ui.Secondary("Відкрити теку");
        open.Click += (_, _) =>
        {
            if (SelectedReceive() is not { } i) return;
            if (Directory.Exists(i.Path)) Process.Start("explorer.exe", i.Path)?.Dispose();
            else Ui.Note(this, "Теки ще немає", "Вона з'явиться після першого отримання.");
        };
        var del = Ui.Secondary("Прибрати зі списку");
        del.Click += (_, _) =>
        {
            if (SelectedReceive() is not { } i) return;
            if (!Ui.Ask(this, $"Більше не отримувати «{i.Source}»?", $"Уже отримані файли лишаться в теці {i.Path}.", "Прибрати")) return;
            ChangeReceive(i, null);
            _phase.Text = $"«{i.Source}» більше не отримується. Файли лишилися на місці.";
        };
        _recv.SelectionChanged += (_, _) => open.Enabled = del.Enabled = SelectedReceive() is not null;
        open.Enabled = del.Enabled = false;

        _recvEvery.Items.AddRange(ReceiveEvery.Select(e => (object)e.Title).ToArray());
        _recvEvery.AccessibleName = "Як часто отримувати";
        _recvEvery.SelectedIndexChanged += (_, _) =>
        {
            if (_recvFilling || _recvEvery.SelectedIndex < 0) return;
            _s.UpdateSettings(s => s.Receive.EveryHours = ReceiveEvery[_recvEvery.SelectedIndex].Hours);
            ApplyReceiveTask();
            _phase.Text = "Збережено: отримувати " + ReceiveEvery[_recvEvery.SelectedIndex].Title + ".";
        };

        var allow = Ui.Danger("Це справжні зміни — отримати");
        allow.Click += (_, _) =>
        {
            var held = _s.HeldReceives().Select(h => h.Item).ToList();
            if (held.Count > 0 && Ui.Ask(this, "Файли на тому комп'ютері справді цілі?",
                    "Відкрийте там кілька з них. Якщо їх зіпсував вірус, після отримання зіпсуються і файли тут.", "Файли цілі — отримати", danger: true))
                StartReceive(held);
        };
        _recvHold.Controls.Add(_recvHoldText);
        _recvHold.Controls.Add(Ui.Row(allow));
        _lockWhileBusy.AddRange([add, now, del, allow, _recvEvery, _recv]);

        var bottom = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Margin = new Padding(0) };
        bottom.Controls.AddRange(
        [
            Ui.Row(Ui.Inline("Отримувати нове"), _recvEvery),
            Ui.Hint("Нове з'являється тут після бекапу на тому комп'ютері. Файл, який ви змінили тут, не перезаписується: версія звідти лягає поруч. " +
                    "Видалене там тут лишається, а стерте тут з'явиться знову."),
        ]);
        FillReceive();
        return Fill(_recv, bottom,
            Ui.Header("З іншого комп'ютера", "Теки, які зберігає інший ваш комп'ютер, можуть самі з'являтися й тут. Для цього обидва мають користуватися одним сховищем."),
            Ui.Row(add, now, open, del), _recvHold);
    }

    private ReceiveItem? SelectedReceive() => _recv.SelectedRows.Count > 0 ? _recv.SelectedRows[0].Tag as ReceiveItem : null;

    static bool Same(ReceiveItem a, ReceiveItem b) => a.Origin.Equals(b.Origin) && a.Source == b.Source && a.Path == b.Path;

    /// <summary>Змінити рядок у свіжих налаштуваннях; <paramref name="change"/> = null — прибрати.</summary>
    private void ChangeReceive(ReceiveItem item, Action<ReceiveItem>? change)
    {
        _s.UpdateSettings(s =>
        {
            if (s.Receive.Items.FirstOrDefault(i => Same(i, item)) is not { } i) return;
            if (change is null) s.Receive.Items.Remove(i);
            else change(i);
        });
        ApplyReceiveTask();
        BeginInvoke(() => { RefreshReceive(); RefreshOverview(); }); // не посеред події самої таблиці
    }

    /// <summary>Задача Windows відповідає налаштуванням; без збереженого ключа вона не відкрила б сховище.</summary>
    private void ApplyReceiveTask()
    {
        try
        {
            if (_s.Settings.Receive.Automatic && LocalState.TryLoadKey(_s.Repo.Config.RepoId) is null)
            {
                LocalState.StoreKey(_s.Repo.Config.RepoId, _s.Repo.ExportMasterKey());
                _s.Local.RememberKey = true;
                _s.Local.Save();
            }
            if (Scheduler.SyncReceive(_s.Settings.Receive) is { } done) Log.Write(done);
        }
        catch (InvalidOperationException ex) { Ui.Error(this, "Не вдалося змінити розклад отримання: " + ex.Message); }
    }

    private void RefreshReceive()
    {
        if (!_recvFilling) FillReceive();
    }

    private void FillReceive()
    {
        _recvFilling = true;
        try
        {
            var keep = SelectedReceive();
            _recv.Rows.Clear();
            foreach (var i in _s.Settings.Receive.Items)
            {
                var st = _s.ReceiveStatus(i);
                var row = _recv.Rows[_recv.Rows.Add(i.Enabled, i.Source, i.Host, i.Path,
                    !i.Enabled ? "вимкнено"
                    : st.LastUtc is not { } t ? "ще не отримували"
                    : st.LastOk ? $"отримано {Human(t.ToLocalTime())}" : st.LastSummary)];
                row.Tag = i;
                row.Cells["from"].ToolTipText = i.Origin.Title;
                row.Cells["to"].ToolTipText = i.Path;
                row.Cells["state"].ToolTipText = st.LastSummary;
                row.Cells["state"].Style.ForeColor = !i.Enabled || st.LastUtc is null ? Ui.Muted : st.LastOk ? Ui.Good : Ui.Warn;
            }
            _recv.ClearSelection();
            if (keep is not null)
                foreach (DataGridViewRow r in _recv.Rows)
                    if (Same((ReceiveItem)r.Tag!, keep)) r.Selected = true;
            var held = _s.HeldReceives();
            _recvHold.Visible = held.Count > 0;
            _recvHoldText.Text = string.Join("\n", held.Select(h => $"«{h.Item.Source}»: {h.State.Hold}.")) +
                                 "\nТак буває, коли вірус псує файли. Перевірте їх на тому комп'ютері. Тут поки нічого не змінено.";
            var every = Array.FindIndex(ReceiveEvery, e => e.Hours == _s.Settings.Receive.EveryHours);
            _recvEvery.SelectedIndex = every < 0 ? 0 : every;
        }
        finally { _recvFilling = false; }
    }

    private async Task AddReceive()
    {
        if (_busy) return;
        List<ReceiveSource> found;
        var was = Cursor;
        Cursor = Cursors.WaitCursor;
        _phase.Text = "Шукаю копії інших комп'ютерів…";
        try { found = await this.OffUi(FindOtherComputers); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or Core.Crypto.TamperedException or InvalidDataException)
        { Ui.Error(this, "Сховище недоступне: " + ex.Message); return; }
        finally { Cursor = was; if (!_busy) _phase.Text = "Готовий до роботи"; }
        if (found.Count == 0)
        {
            Ui.Note(this, "Копій інших комп'ютерів ще немає",
                "У цьому сховищі лежать копії лише цього комп'ютера.\n\nВстановіть Сховок на іншому комп'ютері, оберіть там «У мене вже є копії — під'єднатися до них», введіть той самий пароль, " +
                "позначте потрібні теки й зробіть бекап. Потім поверніться сюди.");
            return;
        }
        using var f = new ReceiveForm(found, _s.Settings.Receive.Items);
        if (f.ShowDialog(this) != DialogResult.OK) return;
        var forbidden = Session.ServiceFolders(_s.Local).Append(AppContext.BaseDirectory)
            .Append(Environment.GetFolderPath(Environment.SpecialFolder.Windows)).ToList();
        try
        {
            _s.UpdateSettings(s =>
            {
                foreach (var c in f.Chosen) s.Receive.Add(c.Origin, c.Source, Path.Combine(f.Folder, SafeName(c.Source)), forbidden);
            });
        }
        catch (ArgumentException ex) { Ui.Error(this, ex.Message); return; }
        ApplyReceiveTask();
        RefreshReceive();
        RefreshOverview();
        if (Ui.Ask(this, "Отримати зараз?", $"Файли ляжуть у {f.Folder}. Перший раз завантажується все ({Format.Bytes(f.Chosen.Sum(c => c.Bytes))}), далі — лише нове.", "Отримати зараз", "Пізніше"))
            StartReceive();
    }

    /// <summary>Теки з найновішої версії кожного іншого ПК.</summary>
    private List<ReceiveSource> FindOtherComputers()
    {
        _s.Repo.Storage.Refresh();
        var list = new List<ReceiveSource>();
        foreach (var (origin, latest) in Origins.All(_s.Repo).Where(o => !o.Origin.Equals(Origin.Here)))
        {
            var snap = Snapshot.Load(_s.Repo, latest);
            foreach (var src in snap.Sources)
            {
                var files = snap.Entries.Where(e => e.Type == EntryType.File && e.Path.StartsWith(src.Name + "/", StringComparison.Ordinal)).ToList();
                list.Add(new(origin, src.Name, files.Count, files.Sum(e => e.Size), snap.TimeUtc));
            }
        }
        _s.SaveOrigins();
        return list;
    }

    internal void StartReceive(IReadOnlyCollection<ReceiveItem>? allowMass = null)
    {
        if (!_s.Settings.Receive.Items.Any(i => i.Enabled)) { Ui.Note(this, "Нічого отримувати", "Спершу додайте теку з іншого комп'ютера."); return; }
        RunOp("Отримання", (p, ct) =>
        {
            var got = _s.Receive(p, ct, allowMass: allowMass);
            var ok = got.Where(g => g.Result is not null).Select(g => g.Result!).ToList();
            long files = ok.Sum(r => (long)r.Created + r.Updated), beside = ok.Sum(r => (long)r.Beside), bad = ok.Sum(r => (long)r.Errors.Count);
            var text = files + beside == 0 ? "Нового немає: усе вже тут." : $"Отримано {files + beside:N0} {Plural(files + beside, "файл", "файли", "файлів")}, кожен звірено з копією.";
            if (beside > 0) text += $" Поруч зі зміненими тут — {beside:N0}.";
            if (ok.FirstOrDefault(r => r.Hold is not null) is not null) text = "Отримання зупинено: змінилося підозріло багато файлів. Подробиці — на сторінці «З іншого ПК».";
            if (bad > 0) text += $" Не вдалося — {bad:N0}, які саме — у журналі.";
            if (got.FirstOrDefault(g => g.Problem is not null) is { } fail) text = $"«{fail.Item.Source}»: {fail.Problem}";
            return text;
        });
    }
}

/// <summary>Тека іншого ПК, яку можна отримувати.</summary>
internal sealed record ReceiveSource(Origin Origin, string Source, int Files, long Bytes, DateTime TimeUtc);

/// <summary>Вибір: з якого комп'ютера, які теки, куди класти.</summary>
internal sealed class ReceiveForm : Form
{
    private readonly ComboBox _pc = Ui.Choice(320);
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, MultiSelect = false, HeaderStyle = ColumnHeaderStyle.Nonclickable, AccessibleName = "Теки того комп'ютера" };
    private readonly TextBox _to = Ui.Field(360);
    private readonly Btn _ok = Ui.Primary("Додати");
    private readonly List<ReceiveSource> _all;
    private bool _folderChosen;

    public List<ReceiveSource> Chosen => _list.CheckedItems.Cast<ListViewItem>().Select(i => (ReceiveSource)i.Tag!).ToList();
    public string Folder => _to.Text;

    public ReceiveForm(List<ReceiveSource> all, List<ReceiveItem> have)
    {
        _all = all.Where(a => !have.Any(h => h.Origin.Equals(a.Origin) && h.Source == a.Source)).ToList();
        Text = "Теки з іншого комп'ютера";
        Icon = AppIcon.Get();
        BackColor = Theme.Colors.Back;
        ForeColor = Theme.Colors.Text;
        Font = new Font("Segoe UI", 9.75f);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = ShowInTaskbar = false;
        ClientSize = new Size(Ui.Px(600), Ui.Px(500));
        MinimumSize = Size;

        Ui.Style(_list);
        _list.Columns.Add("Тека", Ui.Px(300));
        _list.Columns.Add("Файлів", Ui.Px(90), HorizontalAlignment.Right);
        _list.Columns.Add("Обсяг", Ui.Px(110), HorizontalAlignment.Right);
        _list.ItemChecked += (_, _) => _ok.Enabled = _list.CheckedItems.Count > 0;

        var pcs = _all.Select(a => a.Origin).Distinct().ToList();
        _pc.AccessibleName = "Комп'ютер";
        foreach (var o in pcs) _pc.Items.Add($"{o.Title} — копія від {_all.First(a => a.Origin.Equals(o)).TimeUtc.ToLocalTime():dd.MM.yyyy HH:mm}");
        _pc.SelectedIndexChanged += (_, _) => Fill(pcs[_pc.SelectedIndex]);

        _to.ReadOnly = true;
        _to.AccessibleName = "Куди класти";
        var pick = Ui.Secondary("Обрати…");
        pick.Click += (_, _) =>
        {
            using var d = new FolderBrowserDialog { Description = "Куди класти теки з іншого комп'ютера", UseDescriptionForTitle = true };
            if (d.ShowDialog(this) != DialogResult.OK) return;
            _to.Text = d.SelectedPath;
            _folderChosen = true;
        };
        _ok.Enabled = false;
        _ok.Click += (_, _) => DialogResult = DialogResult.OK;
        var cancel = Ui.Secondary("Скасувати");
        cancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
        CancelButton = cancel;

        var pad = new Padding(Ui.Px(20), Ui.Px(14), Ui.Px(20), Ui.Px(8));
        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = pad };
        top.Controls.Add(Ui.Row(Ui.Inline("З комп'ютера"), _pc));
        top.Controls.Add(Ui.Text(_all.Count == 0 ? "Усі теки інших комп'ютерів уже отримуються." : "Позначте теки, які мають з'явитися тут:"));
        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 1, Padding = pad };
        bottom.Controls.Add(Ui.Row(Ui.Inline("Класти в"), _to, pick));
        var note = Ui.Hint("Для кожної теки там з'явиться своя, з такою самою назвою. Файли, що вже там лежать, не перезаписуються.");
        note.MaximumSize = new Size(ClientSize.Width - pad.Horizontal, 0);
        bottom.Controls.Add(note);
        bottom.Controls.Add(Ui.Row(_ok, cancel));
        var frame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(Ui.Px(20), 0, Ui.Px(20), 0) };
        frame.Controls.Add(_list);
        Controls.Add(frame);
        Controls.Add(bottom);
        Controls.Add(top);
        if (pcs.Count > 0) _pc.SelectedIndex = 0;
    }

    /// <summary>Для знімків вікон.</summary>
    internal void CheckFirst() { if (_list.Items.Count > 0) _list.Items[0].Checked = true; }

    private void Fill(Origin pc)
    {
        _list.Items.Clear();
        foreach (var s in _all.Where(a => a.Origin.Equals(pc)))
            _list.Items.Add(new ListViewItem([s.Source, s.Files.ToString("N0"), Format.Bytes(s.Bytes)]) { Tag = s });
        _ok.Enabled = false;
        if (!_folderChosen)
            _to.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Сховок — з " + string.Concat(pc.Host.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)));
    }
}
