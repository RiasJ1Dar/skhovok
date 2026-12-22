namespace Skhovok.App;

/// <summary>Знаки зі шрифту Windows (Segoe Fluent Icons у Windows 11, MDL2 Assets у Windows 10) — однакові коди в обох.</summary>
internal static class Glyph
{
    public const string Home = "\uE80F", Folder = "\uE8B7", File = "\uE8A5", Restore = "\uE81C", Settings = "\uE713", Hash = "\uE928",
        Log = "\uE8FD", Info = "\uE946", Good = "\uE73E", Warn = "\uE7BA", Bad = "\uE711", Cloud = "\uE753", Refresh = "\uE72C",
        Down = "\uE70D", Up = "\uE70E", Search = "\uE721", Lock = "\uE72E", Pc = "\uE977", Sync = "\uE895", Add = "\uE710";

    static readonly string Family = FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
    public static Font Font(float size) => new(Family, size);

    public static Bitmap Draw(string glyph, int size, Color color)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        using var f = new Font(Family, size * 0.86f, GraphicsUnit.Pixel);
        using var b = new SolidBrush(color);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(glyph, f, b, new RectangleF(0, 0, size, size), sf);
        return bmp;
    }
}

internal static class Ui
{
    public static Color Accent => Theme.Colors.Accent;
    public static Color AccentSoft => Theme.Colors.AccentSoft;
    public static Color Good => Theme.Colors.Good;
    public static Color Bad => Theme.Colors.Bad;
    public static Color Warn => Theme.Colors.Warn;
    public static Color Muted => Theme.Colors.Muted;
    public static Color Fore => Theme.Colors.Text;

    static readonly float Scale = GetScale();
    static float GetScale() { using var g = Graphics.FromHwnd(0); return g.DpiX / 96f; }
    /// <summary>Розмір у «логічних» пікселях (як за масштабу 100 %) → у справжніх.</summary>
    public static int Px(int logical) => (int)Math.Round(logical * Scale);

    /// <summary>Ширина колонки з вмістом: довші рядки важко читати.</summary>
    public static int ContentWidth => Px(740);

    public static Label Text(string text, float size = 9.75f, FontStyle style = FontStyle.Regular, Color? color = null) => new()
    {
        Text = text, AutoSize = true, Font = new Font("Segoe UI", size, style), ForeColor = color ?? Fore, UseMnemonic = false,
        Margin = new Padding(0, Px(3), 0, Px(3)), MaximumSize = new Size(ContentWidth - Px(40), 0),
    };

    /// <summary>Пояснення під налаштуванням — тихішим кольором.</summary>
    public static Label Hint(string text) => Text(text, 9.25f, color: Muted);

    /// <summary>Підпис у рядку поруч із полем: по висоті — посередині поля.</summary>
    public static Label Inline(string text, Color? color = null)
    {
        var l = Text(text, color: color);
        l.Anchor = AnchorStyles.Left;
        l.Margin = new Padding(0, Px(2), Px(8), Px(2));
        return l;
    }

    public static Btn Primary(string text, string? glyph = null) => new(BtnKind.Primary, text, glyph);
    public static Btn Secondary(string text, string? glyph = null) => new(BtnKind.Secondary, text, glyph);
    public static Btn Danger(string text) => new(BtnKind.Danger, text, null);
    /// <summary>Другорядна дія — виглядом як посилання.</summary>
    public static Btn Link(string text, string? glyph = null) => new(BtnKind.Link, text, glyph);

    public static CheckBox Check(string text) => new()
    {
        Text = text, AutoSize = true, ForeColor = Fore, UseMnemonic = false, Anchor = AnchorStyles.Left, Margin = new Padding(0, Px(5), Px(8), Px(5)),
    };

    public static RadioButton Radio(string text) => new()
    {
        Text = text, AutoSize = true, ForeColor = Fore, UseMnemonic = false, Margin = new Padding(0, Px(5), Px(8), Px(5)),
    };

    public static TextBox Field(int width) => new()
    {
        Width = Px(width), BackColor = Theme.Colors.Field, ForeColor = Fore, BorderStyle = BorderStyle.FixedSingle,
        Anchor = AnchorStyles.Left, Margin = new Padding(0, Px(5), Px(8), Px(5)),
    };

    public static ComboBox Choice(int width) => new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Width = Px(width), Anchor = AnchorStyles.Left, Margin = new Padding(0, Px(5), Px(8), Px(5)),
        BackColor = Theme.Colors.Field, ForeColor = Fore, FlatStyle = Theme.Colors.IsDark ? FlatStyle.Flat : FlatStyle.Standard,
    };

    public static NumericUpDown Number(int max) => new()
    {
        Minimum = 0, Maximum = max, Width = Px(64), BackColor = Theme.Colors.Field, ForeColor = Fore, BorderStyle = BorderStyle.FixedSingle,
        Anchor = AnchorStyles.Left, Margin = new Padding(0, Px(5), Px(8), Px(5)),
    };

    public static TableLayoutPanel Column() => new()
    {
        ColumnCount = 1, Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(Px(24), Px(18), Px(24), Px(20)),
    };

    /// <summary>Рядок контролів. У вузькому вікні кнопки переносяться, а не ховаються за край.</summary>
    public static FlowLayoutPanel Row(params Control[] items)
    {
        var r = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true,
            Margin = new Padding(0), MaximumSize = new Size(ContentWidth - Px(36), 0),
        };
        r.Controls.AddRange(items);
        return r;
    }

    /// <summary>Заголовок сторінки і одне речення, що тут роблять.</summary>
    public static Control Header(string title, string? about)
    {
        var col = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 0, Px(8)) };
        var t = Text(title, 18f, FontStyle.Bold);
        t.AccessibleRole = AccessibleRole.TitleBar;
        col.Controls.Add(t);
        if (about is not null) col.Controls.Add(Text(about, 10f, color: Muted));
        return col;
    }

    public static void Style(ListView v)
    {
        v.BackColor = Theme.Colors.Card;
        v.ForeColor = Fore;
        v.BorderStyle = BorderStyle.None;
        v.FullRowSelect = true;
        v.HideSelection = false;
        // Рядки вищі за текст: у щільному списку легко схибити мишею. Висоту задає список значків.
        v.SmallImageList = new ImageList { ImageSize = new Size(1, Px(24)) };
    }

    public static void Style(DataGridView g)
    {
        var c = Theme.Colors;
        g.EnableHeadersVisualStyles = false;
        g.BackgroundColor = c.Card;
        g.GridColor = c.Border;
        g.BorderStyle = BorderStyle.None;
        g.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        g.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        g.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        g.ColumnHeadersHeight = Px(34);
        g.RowTemplate.Height = Px(34);
        g.AllowUserToResizeRows = false;
        g.ColumnHeadersDefaultCellStyle = new() { BackColor = c.Side, ForeColor = c.Muted, SelectionBackColor = c.Side, SelectionForeColor = c.Muted, Font = new Font("Segoe UI", 9.25f, FontStyle.Bold), Alignment = DataGridViewContentAlignment.MiddleLeft };
        g.DefaultCellStyle = new() { BackColor = c.Card, ForeColor = c.Text, SelectionBackColor = c.AccentSoft, SelectionForeColor = c.Text, Alignment = DataGridViewContentAlignment.MiddleLeft };
    }

    public static string DefaultRepoPath()
    {
        foreach (var my in new[] { @"G:\Мій диск", @"G:\My Drive" })
            if (Directory.Exists(my)) return Path.Combine(my, "Skhovok");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Skhovok");
    }

    public static void Error(IWin32Window owner, string message) => Dialog.Show(owner, StatusLevel.Bad, "Не вийшло", message, ("Зрозуміло", DialogResult.OK, BtnKind.Primary));
    /// <summary>Не помилка, а підказка: чогось не вибрано, нема з чим порівняти.</summary>
    public static void Note(IWin32Window owner, string title, string message) => Dialog.Show(owner, StatusLevel.Info, title, message, ("Зрозуміло", DialogResult.OK, BtnKind.Primary));

    /// <summary>Питання з кнопками-діями («Видалити» / «Скасувати»), а не «Так» / «Ні»: видно, що саме станеться.</summary>
    public static bool Ask(IWin32Window owner, string title, string message, string yes, string no = "Скасувати", bool danger = false) =>
        Dialog.Show(owner, danger ? StatusLevel.Warn : StatusLevel.Info, title, message,
            (yes, DialogResult.Yes, danger ? BtnKind.Danger : BtnKind.Primary), (no, DialogResult.Cancel, BtnKind.Secondary)) == DialogResult.Yes;

    /// <summary>
    /// Виконати роботу у фоні і повернути результат У ПОТІК ВІКНА — явно через BeginInvoke,
    /// не покладаючись на SynchronizationContext (без нього продовження після await іде в пул потоків,
    /// і будь-яке звернення до контролу падає «called from the wrong thread»).
    /// </summary>
    public static Task<T> OffUi<T>(this Control owner, Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>();
        Task.Run(() =>
        {
            try
            {
                var r = work();
                owner.BeginInvoke(() => tcs.SetResult(r));
            }
            catch (Exception ex)
            {
                owner.BeginInvoke(() => tcs.SetException(ex));
            }
        });
        return tcs.Task;
    }
}
