namespace Skhovok.App;

internal enum StatusLevel { Good, Warn, Bad }

/// <summary>Картка стану на «Огляді»: кольорова смуга ліворуч, заголовок і пояснення — відповідь одним поглядом.</summary>
internal sealed class StatusCard : TableLayoutPanel
{
    private readonly Panel _strip = new() { Width = 8, Dock = DockStyle.Fill, Margin = new Padding(0) };
    private readonly Label _title = new() { AutoSize = true, Font = new Font("Segoe UI", 16f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 2) };
    private readonly Label _text = new() { AutoSize = true, Font = new Font("Segoe UI", 10.5f), MaximumSize = new Size(760, 0), Margin = new Padding(0) };

    public StatusCard()
    {
        ColumnCount = 2;
        RowCount = 1;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimumSize = new Size(800, 0);
        Margin = new Padding(0, 0, 0, 10);
        ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 8));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var body = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false,
            Padding = new Padding(16, 12, 18, 14), Margin = new Padding(0), BackColor = Color.Transparent,
        };
        body.Controls.Add(_title);
        body.Controls.Add(_text);
        Controls.Add(_strip, 0, 0);
        Controls.Add(body, 1, 0);
    }

    public void Show(StatusLevel level, string title, string text)
    {
        var (strong, soft) = level switch
        {
            StatusLevel.Good => (Ui.Good, Color.FromArgb(232, 246, 237)),
            StatusLevel.Warn => (Ui.Warn, Color.FromArgb(254, 245, 225)),
            _ => (Ui.Bad, Color.FromArgb(253, 234, 234)),
        };
        var mark = level switch { StatusLevel.Good => "✔ ", StatusLevel.Warn => "⚠ ", _ => "✖ " };
        _strip.BackColor = strong;
        BackColor = soft;
        _title.ForeColor = strong;
        _title.Text = mark + title;
        _text.Text = text;
        _text.ForeColor = Color.FromArgb(40, 44, 52);
    }
}
