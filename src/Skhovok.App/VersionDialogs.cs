using Skhovok.Core.Backup;
using Skhovok.Core.Repo;

namespace Skhovok.App;

/// <summary>Що змінилося між двома версіями: додані, змінені (інший хеш) і видалені файли.</summary>
internal sealed class DiffForm : Form
{
    private readonly SnapshotDiff _diff;
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false };
    private readonly ComboBox _filter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private const int MaxRows = 20_000;

    /// <summary>Вибраний файл для відновлення з <see cref="Older"/> (null — нічого не вибрано).</summary>
    public string? RestorePath { get; private set; }
    public Snapshot Older { get; }

    public DiffForm(Snapshot older, Snapshot newer)
    {
        Older = older;
        _diff = SnapshotDiff.Compare(older, newer);
        Text = "Що змінилось між версіями";
        Icon = AppIcon.Get();
        Size = new Size(1000, 640);
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Segoe UI", 9.75f);

        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(12, 10, 12, 6) };
        top.Controls.Add(Ui.Text($"{When(older)}  →  {When(newer)}", 11f, FontStyle.Bold));
        top.Controls.Add(Ui.Text($"Додано {_diff.Added:N0}, змінено {_diff.Changed:N0}, видалено {_diff.Removed:N0}; без змін {_diff.Unchanged:N0}. " +
                                 "Змінений — інший вміст (хеш Купина-512), а не лише дата.", color: Ui.Muted));
        if (_diff.Sources.Count < newer.Sources.Count)
            top.Controls.Add(Ui.Text("Порівнюються лише теки, що є в обох версіях і були доступні під час новішого бекапу.", color: Ui.Muted));
        var row = Ui.Row();
        _filter.Items.AddRange(["Усі зміни", "Змінені", "Видалені", "Додані"]);
        _filter.SelectedIndex = 0;
        _filter.SelectedIndexChanged += (_, _) => Fill();
        var restore = Ui.Primary("Відновити вибраний файл з попередньої версії…");
        restore.Click += (_, _) =>
        {
            if (_list.SelectedItems.Count == 0 || _list.SelectedItems[0].Tag is not FileChange c) { Ui.Error(this, "Оберіть файл у списку."); return; }
            if (c.Old is null) { Ui.Error(this, "Цей файл з'явився лише в новішій версії — у попередній його немає."); return; }
            RestorePath = c.Path;
            DialogResult = DialogResult.OK;
        };
        row.Controls.AddRange([Ui.Text("Показати:"), _filter, restore]);
        top.Controls.Add(row);

        _list.Columns.Add("Що", 85);
        _list.Columns.Add("Файл", 480);
        _list.Columns.Add("Було", 180, HorizontalAlignment.Right);
        _list.Columns.Add("Стало", 180, HorizontalAlignment.Right);
        _list.DoubleClick += (_, _) => restore.PerformClick();
        Controls.Add(_list);
        Controls.Add(top);
        Fill();
    }

    static string When(Snapshot s) => s.TimeUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    static string Info(SnapshotEntry? e) => e is null ? "—" : $"{Format.Bytes(e.Size)}, {e.ModifiedUtc.ToLocalTime():dd.MM HH:mm}";

    private void Fill()
    {
        ChangeKind? only = _filter.SelectedIndex switch { 1 => ChangeKind.Changed, 2 => ChangeKind.Removed, 3 => ChangeKind.Added, _ => null };
        var rows = _diff.Changes.Where(c => only is null || c.Kind == only).ToList();
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var c in rows.Take(MaxRows))
        {
            var (what, color) = c.Kind switch
            {
                ChangeKind.Added => ("додано", Ui.Good),
                ChangeKind.Removed => ("видалено", Ui.Bad),
                _ => ("змінено", Ui.Warn),
            };
            _list.Items.Add(new ListViewItem([what, c.Path, Info(c.Old), Info(c.New)]) { Tag = c, ForeColor = color });
        }
        if (rows.Count == 0) _list.Items.Add(new ListViewItem(["", "Змін немає."]));
        else if (rows.Count > MaxRows) _list.Items.Add(new ListViewItem(["…", $"показано {MaxRows:N0} з {rows.Count:N0}"]));
        _list.EndUpdate();
    }
}

/// <summary>Пошук файлу за назвою в усіх версіях: коли файл з'явився, коли змінювався, у якій версії він ще цілий.</summary>
internal sealed class SearchForm : Form
{
    private readonly IReadOnlyList<Snapshot> _snaps;
    private readonly TextBox _query = new() { Width = 360 };
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false };
    private readonly Label _count = Ui.Text("", color: Ui.Muted);
    private const int MaxRows = 5_000;

    public (Snapshot Snap, string Path)? Selected { get; private set; }

    /// <param name="snaps">Усі версії, від найстарішої до найновішої.</param>
    public SearchForm(IReadOnlyList<Snapshot> snaps, string query)
    {
        _snaps = snaps;
        Text = "Пошук файлу в усіх версіях";
        Icon = AppIcon.Get();
        Size = new Size(1050, 640);
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Segoe UI", 9.75f);

        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(12, 10, 12, 6) };
        top.Controls.Add(Ui.Text("Частина назви чи шляху («звіт», «Тека-1/акт») або шаблон імені («*.docx», «акт ??.pdf»). " +
                                 "Стовпець «Вміст»: чи відрізняється файл від того самого шляху в попередній версії.", color: Ui.Muted));
        var row = Ui.Row();
        var find = Ui.Primary("Знайти");
        find.Click += (_, _) => Fill();
        var restore = Ui.Secondary("Відновити вибраний…");
        restore.Click += (_, _) =>
        {
            if (_list.SelectedItems.Count == 0 || _list.SelectedItems[0].Tag is not (Snapshot s, string p)) { Ui.Error(this, "Оберіть файл у списку."); return; }
            Selected = (s, p);
            DialogResult = DialogResult.OK;
        };
        row.Controls.AddRange([_query, find, restore, _count]);
        top.Controls.Add(row);
        AcceptButton = find;

        _list.Columns.Add("Версія", 145);
        _list.Columns.Add("Файл", 470);
        _list.Columns.Add("Розмір", 90, HorizontalAlignment.Right);
        _list.Columns.Add("Змінено", 145);
        _list.Columns.Add("Вміст", 140);
        _list.DoubleClick += (_, _) => restore.PerformClick();
        Controls.Add(_list);
        Controls.Add(top);
        _query.Text = query;
        Shown += (_, _) => { _query.Focus(); if (query.Length > 0) Fill(); };
    }

    private void Fill()
    {
        if (_query.Text.Trim().Length == 0) { Ui.Error(this, "Введіть частину назви файлу."); return; }
        var match = PathMatch.Create(_query.Text);
        _list.BeginUpdate();
        _list.Items.Clear();
        int found = 0;
        Dictionary<string, byte[]>? prev = null;
        var rows = new List<ListViewItem>();
        foreach (var s in _snaps) // від найстарішої: «вміст змінився» рахується відносно попередньої
        {
            var cur = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var e in s.Entries.Where(e => e.Type == EntryType.File && match(e.Path)))
            {
                cur[e.Path] = e.Kupyna512;
                found++;
                var state = prev is null ? "" :
                    !prev.TryGetValue(e.Path, out var h) ? "новий" :
                    h.AsSpan().SequenceEqual(e.Kupyna512) ? "як у попередній" : "ІНШИЙ";
                var item = new ListViewItem([s.TimeUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm"), e.Path, Format.Bytes(e.Size),
                    e.ModifiedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm"), state]) { Tag = (s, e.Path) };
                if (state == "ІНШИЙ") item.ForeColor = Ui.Warn;
                rows.Add(item);
            }
            prev = cur;
        }
        // Найновіші версії зверху — зазвичай шукають саме їх.
        rows.Reverse();
        foreach (var r in rows.Take(MaxRows)) _list.Items.Add(r);
        _list.EndUpdate();
        _count.Text = found == 0 ? "нічого не знайдено" : found > MaxRows ? $"знайдено {found:N0}, показано {MaxRows:N0} — уточніть запит" : $"знайдено {found:N0} у {_snaps.Count} версіях";
    }
}
