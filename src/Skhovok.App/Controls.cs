using System.Drawing.Drawing2D;

namespace Skhovok.App;

internal enum BtnKind { Primary, Secondary, Danger, Link }

internal static class Draw
{
    public static GraphicsPath Round(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = Math.Max(1, radius * 2);
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void Box(Graphics g, RectangleF r, float radius, Color fill, Color? border, float width = 1)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        r.Inflate(-width / 2 - 0.5f, -width / 2 - 0.5f);
        using var path = Round(r, radius);
        using (var b = new SolidBrush(fill)) g.FillPath(b, path);
        if (border is not { } c) return;
        using var pen = new Pen(c, width);
        g.DrawPath(pen, path);
    }

    /// <summary>Колір під контролом: у прозорих панелей — колір найближчого непрозорого батька.</summary>
    public static Color Behind(Control c)
    {
        for (var p = c.Parent; p is not null; p = p.Parent)
        {
            if (p is Card card) return card.Fill;
            if (p.BackColor.A == 255) return p.BackColor;
        }
        return Theme.Colors.Back;
    }
}

/// <summary>Кнопка з кольорів теми: заокруглена, з наведенням, натисканням і видимим фокусом клавіатури.</summary>
internal class Btn : Button
{
    protected bool Hot, Down;
    private readonly string? _glyph;
    private readonly BtnKind _kind;

    public Btn(BtnKind kind, string text, string? glyph)
    {
        (_kind, _glyph) = (kind, glyph);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Font = new Font("Segoe UI", 9.75f, kind is BtnKind.Primary or BtnKind.Danger ? FontStyle.Bold : FontStyle.Regular);
        FlatStyle = FlatStyle.Flat; // зі Standard у темному режимі .NET віддає малювання Windows, і OnPaint не діє
        FlatAppearance.BorderSize = 0;
        UseMnemonic = false;
        Text = text;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Anchor = AnchorStyles.Left;
        Margin = new Padding(0, Ui.Px(5), Ui.Px(8), Ui.Px(5));
        Cursor = Cursors.Hand;
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new BtnAccessibleObject(this);

    /// <summary>
    /// Екранний диктор чекає, доки натискання «завершиться», а кнопка, що відкриває вікно, завершується лише разом із ним.
    /// Тому натискання від засобів доступності ставиться в чергу, а диктор одразу отримує відповідь.
    /// </summary>
    private sealed class BtnAccessibleObject(Btn owner) : ButtonBaseAccessibleObject(owner)
    {
        public override void DoDefaultAction()
        {
            if (owner.IsHandleCreated && owner.Enabled) owner.BeginInvoke(owner.PerformClick);
        }
    }

    private int GlyphWidth => _glyph is null ? 0 : (int)(Font.Height * 1.05f) + Ui.Px(6);
    private int PadX => _kind == BtnKind.Link ? Ui.Px(6) : Ui.Px(16);

    public override Size GetPreferredSize(Size proposed)
    {
        var t = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPrefix);
        return new Size(t.Width + GlyphWidth + PadX * 2, Math.Max(t.Height + Ui.Px(14), Ui.Px(36)));
    }

    protected override void OnMouseEnter(EventArgs e) { Hot = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { Hot = Down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { Down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { Down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected static Color Mix(Color a, Color b, float t) =>
        Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    protected override void OnPaint(PaintEventArgs e)
    {
        var c = Theme.Colors;
        var g = e.Graphics;
        var behind = Draw.Behind(this);
        g.Clear(behind);
        var (fill, fore, border) = _kind switch
        {
            BtnKind.Primary => (c.AccentFill, c.OnAccent, (Color?)null),
            BtnKind.Danger => (c.BadFill, c.OnBad, (Color?)null),
            BtnKind.Link => (behind, c.Accent, (Color?)null),
            _ => (c.Card, c.Text, (Color?)c.ControlBorder),
        };
        if (!Enabled) (fill, fore, border) = (_kind == BtnKind.Link ? behind : Mix(behind, c.ControlBorder, 0.18f), Mix(behind, c.Muted, 0.75f), null);
        else if (Hot || Down)
            fill = _kind is BtnKind.Primary or BtnKind.Danger ? Mix(fill, c.IsDark ? Color.White : Color.Black, Down ? 0.25f : 0.13f) : Down ? c.AccentSoft : c.Hover;
        Draw.Box(g, ClientRectangle, Ui.Px(6), fill, border);
        DrawContent(g, fore, new Rectangle(PadX, 0, Width - PadX * 2, Height), TextFormatFlags.HorizontalCenter);
        DrawFocus(g, _kind is BtnKind.Primary or BtnKind.Danger ? c.OnAccent : c.Accent);
    }

    protected void DrawFocus(Graphics g, Color color)
    {
        if (!Focused || !ShowFocusCues) return;
        using var path = Draw.Round(RectangleF.Inflate(ClientRectangle, -Ui.Px(3) - 0.5f, -Ui.Px(3) - 0.5f), Ui.Px(4));
        using var pen = new Pen(color, Math.Max(1.5f, Ui.Px(2)));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.DrawPath(pen, path);
    }

    protected void DrawContent(Graphics g, Color fore, Rectangle r, TextFormatFlags align)
    {
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
        if (_glyph is null) { TextRenderer.DrawText(g, Text, Font, r, fore, flags | align); return; }
        using var gf = Glyph.Font(Font.SizeInPoints + 1);
        var x = r.X;
        TextRenderer.DrawText(g, _glyph, gf, new Rectangle(x, r.Y, GlyphWidth, r.Height), fore, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(x + GlyphWidth, r.Y, r.Width - GlyphWidth, r.Height), fore, flags | TextFormatFlags.Left);
    }
}

/// <summary>Пункт бічного меню: знак, назва, смужка й тло у вибраного.</summary>
internal sealed class NavItem : Btn
{
    private bool _selected;
    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            Font = new Font("Segoe UI", 10.25f, value ? FontStyle.Bold : FontStyle.Regular);
            AccessibleDescription = value ? "вибрано" : null;
            Invalidate();
        }
    }

    public NavItem(string text, string glyph) : base(BtnKind.Link, text, glyph)
    {
        AutoSize = false;
        AccessibleRole = AccessibleRole.PageTab;
        Font = new Font("Segoe UI", 10.25f);
        Size = new Size(Ui.Px(196), Ui.Px(42));
        Margin = new Padding(0, 0, 0, Ui.Px(2));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var c = Theme.Colors;
        var g = e.Graphics;
        g.Clear(c.Side);
        if (_selected || Hot) Draw.Box(g, ClientRectangle, Ui.Px(7), _selected ? c.AccentSoft : c.Hover, null);
        if (_selected)
            Draw.Box(g, new RectangleF(0, Height * 0.26f, Ui.Px(5), Height * 0.48f), Ui.Px(2), c.Accent, null);
        DrawContent(g, _selected ? c.Accent : c.Text, new Rectangle(Ui.Px(15), 0, Width - Ui.Px(20), Height), TextFormatFlags.Left);
        DrawFocus(g, c.Accent);
    }
}

/// <summary>Картка: заголовок і вміст у рамці. Одна картка — одна тема.</summary>
internal class Card : TableLayoutPanel
{
    private Color? _fill, _edge;
    public Color Fill { get => _fill ?? Theme.Colors.Card; set { _fill = value; Invalidate(true); } }
    public Color Edge { get => _edge ?? Theme.Colors.Border; set { _edge = value; Invalidate(); } }

    public Card(string? title = null)
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        ColumnCount = 1;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(Ui.Px(18), Ui.Px(12), Ui.Px(18), Ui.Px(14));
        Margin = new Padding(0, 0, 0, Ui.Px(12));
        MinimumSize = new Size(Ui.ContentWidth, 0);
        MaximumSize = new Size(Ui.ContentWidth, 0);
        if (title is not null) Controls.Add(Ui.Text(title, 11.5f, FontStyle.Bold));
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Draw.Behind(this));
        Draw.Box(e.Graphics, ClientRectangle, Ui.Px(8), Fill, Edge);
    }
}

/// <summary>«Додатково»: рідкісні налаштування згорнуто, щоб не лякали того, кому вони не потрібні.</summary>
internal sealed class Expander : TableLayoutPanel
{
    private readonly TableLayoutPanel _body = new() { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Visible = false, Margin = new Padding(0) };
    private readonly Btn _toggle;
    private readonly string _title;

    public Expander(string title, params Control[] items)
    {
        _title = title;
        ColumnCount = 1;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Margin = new Padding(0);
        _toggle = Ui.Link(title + "  ▾");
        _toggle.Margin = new Padding(-Ui.Px(6), Ui.Px(4), 0, 0);
        _toggle.Click += (_, _) => Open = !Open;
        _toggle.AccessibleDescription = "згорнуто";
        Controls.Add(_toggle);
        _body.Controls.AddRange(items);
        Controls.Add(_body);
    }

    private bool _open;
    public event EventHandler? Toggled;
    public bool Open
    {
        get => _open;
        set
        {
            _open = value;
            _body.Visible = value;
            _toggle.Text = _title + (value ? "  ▴" : "  ▾");
            _toggle.AccessibleDescription = value ? "розгорнуто" : "згорнуто";
            Toggled?.Invoke(this, EventArgs.Empty);
        }
    }
}

/// <summary>Смуга прогресу в кольорах теми (рідна завжди зелена на сірому й у темній темі світиться).</summary>
internal sealed class Bar : Control
{
    private int _value;
    public int Maximum { get; init; } = 1000;
    public int Value { get => _value; set { value = Math.Clamp(value, 0, Maximum); if (_value == value) return; _value = value; Invalidate(); } }

    public Bar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        TabStop = false;
        AccessibleRole = AccessibleRole.ProgressBar;
        Height = Ui.Px(8);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Draw.Behind(this));
        Draw.Box(e.Graphics, ClientRectangle, Height / 2f - 1, Theme.Colors.Border, null);
        var w = (float)Width * _value / Maximum;
        if (w >= Height) Draw.Box(e.Graphics, new RectangleF(0, 0, w, Height), Height / 2f - 1, Theme.Colors.AccentFill, null);
    }
}

/// <summary>Повідомлення й питання в кольорах теми (рідний MessageBox завжди світлий) з кнопками-діями.</summary>
internal sealed class Dialog : Form
{
    private Dialog(StatusLevel level, string title, string text, (string Text, DialogResult Result, BtnKind Kind)[] buttons)
    {
        Text = "Сховок";
        Icon = AppIcon.Get();
        BackColor = Theme.Colors.Back;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        StartPosition = FormStartPosition.CenterParent;
        AccessibleRole = AccessibleRole.Alert;
        var (glyph, strong, _) = StatusCard.Look(level);

        var grid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(Ui.Px(22), Ui.Px(18), Ui.Px(22), Ui.Px(14)) };
        var icon = new Label { Text = glyph, Font = Glyph.Font(20), ForeColor = strong, AutoSize = true, Margin = new Padding(0, Ui.Px(4), Ui.Px(14), 0), UseMnemonic = false, AccessibleRole = AccessibleRole.Graphic };
        var body = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0) };
        var width = new Size(Ui.Px(460), 0);
        var h = Ui.Text(title, 12.5f, FontStyle.Bold);
        var t = Ui.Text(text, 10f);
        h.MaximumSize = t.MaximumSize = width;
        body.Controls.Add(h);
        body.Controls.Add(t);
        grid.Controls.Add(icon, 0, 0);
        grid.Controls.Add(body, 1, 0);

        var row = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, Ui.Px(12), 0, 0), WrapContents = false };
        foreach (var (label, result, kind) in buttons.Reverse())
        {
            var b = new Btn(kind, label, null) { DialogResult = result, Margin = new Padding(Ui.Px(8), 0, 0, 0) };
            row.Controls.Add(b);
            // Enter — головна дія, але не небезпечна: видалення має бути свідомим натисканням.
            if (kind == BtnKind.Primary) AcceptButton = b;
            if (result == DialogResult.Cancel || buttons.Length == 1) CancelButton = b;
        }
        grid.Controls.Add(row, 0, 1);
        grid.SetColumnSpan(row, 2);
        Controls.Add(grid);
        // Ctrl+C копіює текст, як у звичайному MessageBox: помилку можна переслати.
        KeyPreview = true;
        KeyDown += (_, e) => { if (e is { Control: true, KeyCode: Keys.C }) Clipboard.SetText(title + "\r\n" + text); };
        Shown += (_, _) => { if (CancelButton is Btn safe && AcceptButton is null) safe.Focus(); else (AcceptButton as Btn)?.Focus(); };
    }

    public static DialogResult Show(IWin32Window owner, StatusLevel level, string title, string text, params (string Text, DialogResult Result, BtnKind Kind)[] buttons)
    {
        using var d = new Dialog(level, title, text, buttons);
        return d.ShowDialog(owner);
    }

    /// <summary>Для знімків вікон.</summary>
    internal static Form Sample() => new Dialog(StatusLevel.Warn, "Видалити старі версії?", "Лишиться найновіша версія і по одній за кожен із 2 останніх тижнів. Решту буде видалено з хмари назавжди.",
        [("Видалити старі", DialogResult.Yes, BtnKind.Danger), ("Скасувати", DialogResult.Cancel, BtnKind.Secondary)]);
}
