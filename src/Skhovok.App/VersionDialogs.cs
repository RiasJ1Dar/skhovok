using Skhovok.Core.Backup;
using Skhovok.Core.Repo;

namespace Skhovok.App;

/// <summary>Що змінилося між двома версіями: додані, змінені (інший хеш) і видалені файли.</summary>
internal sealed class DiffForm : Form
{
    private readonly SnapshotDiff _diff;
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, MultiSelect = false };
    private readonly ComboBox _filter = Ui.Choice(150);
    private const int MaxRows = 20_000;

    /// <summary>Вибраний файл для відновлення з <see cref="Older"/> (null — нічого не вибрано).</summary>
    public string? RestorePath { get; private set; }
    public Snapshot Older { get; }

    public DiffForm(Snapshot older, Snapshot newer)
    {
        Older = older;
        _diff = SnapshotDiff.Compare(older, newer);
        Text = "Що змінилося між копіями";
        BackColor = Theme.Colors.Back;
        Ui.Style(_list);
        Icon = AppIcon.Get();
        Size = new Size(Ui.Px(960), Ui.Px(640));
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Segoe UI", 9.75f);

        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(Ui.Px(16), Ui.Px(12), Ui.Px(16), Ui.Px(8)) };
        top.Controls.Add(Ui.Text($"{When(older)}  →  {When(newer)}", 11f, FontStyle.Bold));
        top.Controls.Add(Ui.Text($"Додано {_diff.Added:N0}, змінено {_diff.Changed:N0}, видалено {_diff.Removed:N0}; без змін {_diff.Unchanged:N0}.", color: Ui.Muted));
        if (_diff.Sources.Count < newer.Sources.Count)
            top.Controls.Add(Ui.Text("Порівнюються лише теки, які є в обох копіях.", color: Ui.Muted));
        var row = Ui.Row();
        _filter.Items.AddRange(["Усі зміни", "Змінені", "Видалені", "Додані"]);
        _filter.SelectedIndex = 0;
        _filter.SelectedIndexChanged += (_, _) => Fill();
        var restore = Ui.Primary("Повернути файл, яким він був…");
        restore.Click += (_, _) =>
        {
            if (_list.SelectedItems.Count == 0 || _list.SelectedItems[0].Tag is not FileChange c) { Ui.Note(this, "Оберіть файл", "Спершу оберіть файл у списку."); return; }
            if (c.Old is null) { Ui.Note(this, "Повертати нічого", "Цей файл з'явився лише в новішій копії — раніше його не було."); return; }
            RestorePath = c.Path;
            DialogResult = DialogResult.OK;
        };
        row.Controls.AddRange([Ui.Inline("Показати:"), _filter, restore]);
        top.Controls.Add(row);

        _list.Columns.Add("Що", Ui.Px(85));
        _list.Columns.Add("Файл", Ui.Px(440));
        _list.Columns.Add("Було", Ui.Px(180), HorizontalAlignment.Right);
        _list.Columns.Add("Стало", Ui.Px(180), HorizontalAlignment.Right);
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
    private readonly TextBox _query = Ui.Field(320);
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, MultiSelect = false };
    private readonly Label _count = Ui.Inline("", Ui.Muted);
    private const int MaxRows = 5_000;

    public (Snapshot Snap, string Path)? Selected { get; private set; }

    /// <param name="snaps">Усі версії, від найстарішої до найновішої.</param>
    public SearchForm(IReadOnlyList<Snapshot> snaps, string query)
    {
        _snaps = snaps;
        Text = "Пошук файлу в усіх копіях";
        BackColor = Theme.Colors.Back;
        Ui.Style(_list);
        Icon = AppIcon.Get();
        Size = new Size(Ui.Px(960), Ui.Px(640));
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Segoe UI", 9.75f);

        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(Ui.Px(16), Ui.Px(12), Ui.Px(16), Ui.Px(8)) };
        top.Controls.Add(Ui.Text("Введіть частину назви («звіт») або шаблон («*.docx»). Стовпець «Вміст» показує, у якій копії файл змінився.", color: Ui.Muted));
        var row = Ui.Row();
        var find = Ui.Primary("Знайти", Glyph.Search);
        find.Click += (_, _) => Fill();
        var restore = Ui.Secondary("Відновити вибраний…");
        restore.Click += (_, _) =>
        {
            if (_list.SelectedItems.Count == 0 || _list.SelectedItems[0].Tag is not (Snapshot s, string p)) { Ui.Note(this, "Оберіть файл", "Спершу оберіть файл у списку."); return; }
            Selected = (s, p);
            DialogResult = DialogResult.OK;
        };
        row.Controls.AddRange([_query, find, restore, _count]);
        top.Controls.Add(row);
        AcceptButton = find;

        _list.Columns.Add("Копія", Ui.Px(130));
        _list.Columns.Add("Файл", Ui.Px(410));
        _list.Columns.Add("Розмір", Ui.Px(90), HorizontalAlignment.Right);
        _list.Columns.Add("Змінено", Ui.Px(145));
        _list.Columns.Add("Вміст", Ui.Px(140));
        _list.DoubleClick += (_, _) => restore.PerformClick();
        Controls.Add(_list);
        Controls.Add(top);
        _query.Text = query;
        Shown += (_, _) => { _query.Focus(); if (query.Length > 0) Fill(); };
    }

    private void Fill()
    {
        if (_query.Text.Trim().Length == 0) { Ui.Note(this, "Що шукати?", "Введіть частину назви файлу."); return; }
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
                    h.AsSpan().SequenceEqual(e.Kupyna512) ? "без змін" : "змінився";
                var item = new ListViewItem([s.TimeUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm"), e.Path, Format.Bytes(e.Size),
                    e.ModifiedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm"), state]) { Tag = (s, e.Path) };
                if (state == "змінився") item.ForeColor = Ui.Warn;
                rows.Add(item);
            }
            prev = cur;
        }
        // Найновіші версії зверху — зазвичай шукають саме їх.
        rows.Reverse();
        foreach (var r in rows.Take(MaxRows)) _list.Items.Add(r);
        _list.EndUpdate();
        _count.Text = found == 0 ? "нічого не знайдено" : found > MaxRows ? $"знайдено {found:N0}, показано {MaxRows:N0} — уточніть запит" : $"знайдено: {found:N0} (переглянуто копій: {_snaps.Count})";
    }
}
