namespace Skhovok.App;

internal enum StatusLevel { Good, Info, Warn, Bad }

/// <summary>
/// Картка стану на головній: знак, заголовок, пояснення і кнопка «що робити далі» — відповідь одним поглядом.
/// Рівень видно не лише за кольором, а й за знаком і словами.
/// </summary>
internal sealed class StatusCard : Card
{
    private readonly Label _icon = new() { AutoSize = true, Font = Glyph.Font(26), Margin = new Padding(0, Ui.Px(5), Ui.Px(16), 0), UseMnemonic = false };
    private readonly Label _title = Ui.Text("", 16f, FontStyle.Bold);
    private readonly Label _text = Ui.Text("", 10.5f);
    private readonly FlowLayoutPanel _actions = Ui.Row();

    public StatusCard()
    {
        ColumnCount = 2;
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Padding = new Padding(Ui.Px(20), Ui.Px(16), Ui.Px(20), Ui.Px(16));
        var body = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0) };
        _title.MaximumSize = _text.MaximumSize = _actions.MaximumSize = new Size(Ui.ContentWidth - Ui.Px(110), 0);
        _actions.Margin = new Padding(0, Ui.Px(4), 0, 0);
        body.Controls.AddRange([_title, _text, _actions]);
        Controls.Add(_icon, 0, 0);
        Controls.Add(body, 1, 0);
    }

    public static (string Glyph, Color Strong, Color Soft) Look(StatusLevel level) => level switch
    {
        StatusLevel.Good => (Glyph.Good, Theme.Colors.Good, Theme.Colors.GoodSoft),
        StatusLevel.Info => (Glyph.Info, Theme.Colors.Accent, Theme.Colors.AccentSoft),
        StatusLevel.Warn => (Glyph.Warn, Theme.Colors.Warn, Theme.Colors.WarnSoft),
        _ => (Glyph.Bad, Theme.Colors.Bad, Theme.Colors.BadSoft),
    };

    public void Show(StatusLevel level, string title, string text, params Control[] actions)
    {
        SuspendLayout();
        var (glyph, strong, soft) = Look(level);
        Fill = soft;
        Edge = strong;
        _icon.Text = glyph;
        _icon.ForeColor = _title.ForeColor = strong;
        _title.Text = title;
        _text.Text = text;
        if (!_actions.Controls.Cast<Control>().SequenceEqual(actions))
        {
            _actions.Controls.Clear();
            _actions.Controls.AddRange(actions);
        }
        _actions.Visible = actions.Length > 0;
        ResumeLayout(true);
    }
}
