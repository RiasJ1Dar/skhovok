using Skhovok.Core.Repo;
using Skhovok.Core.Storage;

namespace Skhovok.App;

/// <summary>Поле пароля: показати, повторити, і одразу під полем — чого бракує.</summary>
internal sealed class PasswordFields : TableLayoutPanel
{
    public const int MinLength = 12;
    private readonly TextBox _one = Ui.Field(360), _two = Ui.Field(360);
    private readonly Label _twoLabel = Ui.Text("Ще раз той самий пароль");
    private readonly Label _hint = Ui.Hint("");
    private readonly CheckBox _show = Ui.Check("Показати");
    private bool _confirm = true, _code;

    public PasswordFields()
    {
        ColumnCount = 1;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Margin = new Padding(0);
        _one.UseSystemPasswordChar = _two.UseSystemPasswordChar = true;
        _one.AccessibleName = "Пароль";
        _two.AccessibleName = "Повторення пароля";
        _show.CheckedChanged += (_, _) => Refresh(null, EventArgs.Empty);
        _one.TextChanged += Refresh;
        _two.TextChanged += Refresh;
        Controls.AddRange([Ui.Row(_one, _show), _twoLabel, _two, _hint]);
        Refresh(null, EventArgs.Empty);
    }

    /// <summary>Новий пароль (з повторенням і вимогою до довжини) чи вже наявний.</summary>
    public bool Confirm { set { _confirm = value; Refresh(null, EventArgs.Empty); } }
    /// <summary>Замість пароля — ключ відновлення: довший і видимий.</summary>
    public bool RecoveryCode { set { _code = value; _one.Width = Ui.Px(value ? 620 : 360); Refresh(null, EventArgs.Empty); } }

    public string Value => _one.Text;
    /// <summary>Чому такий пароль не годиться, або null.</summary>
    public string? Problem =>
        Value.Length == 0 ? (_code ? "Введіть ключ відновлення." : "Введіть пароль.")
        : _confirm && Value.Length < MinLength ? $"Закороткий: треба ще {MinLength - Value.Length} {MainForm.Plural(MinLength - Value.Length, "символ", "символи", "символів")}."
        : _confirm && Value != _two.Text ? (_two.TextLength == 0 ? "Введіть той самий пароль ще раз." : "Паролі не збігаються.")
        : null;

    public new void Focus() => _one.Focus();

    private void Refresh(object? sender, EventArgs e)
    {
        _one.UseSystemPasswordChar = !_code && !_show.Checked;
        _two.UseSystemPasswordChar = !_show.Checked;
        _show.Visible = !_code;
        _twoLabel.Visible = _two.Visible = _hint.Visible = _confirm;
        var empty = Value.Length == 0;
        _hint.Text = empty ? $"Щонайменше {MinLength} символів. Найпростіше — фраза з кількох слів, яку ви не забудете." : Problem ?? "Пароль годиться.";
        _hint.ForeColor = empty ? Ui.Muted : Problem is null ? Ui.Good : Ui.Warn;
    }
}

/// <summary>Змінити пароль сховища.</summary>
internal sealed class PasswordForm : Form
{
    public PasswordForm(Action<string> change)
    {
        Text = "Новий пароль";
        Icon = AppIcon.Get();
        BackColor = Theme.Colors.Back;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        var fields = new PasswordFields();
        var ok = Ui.Primary("Змінити пароль");
        var cancel = Ui.Secondary("Скасувати");
        cancel.DialogResult = DialogResult.Cancel;
        ok.Click += (_, _) =>
        {
            if (fields.Problem is { } why) { Ui.Note(this, "Пароль ще не готовий", why); return; }
            try { change(fields.Value); DialogResult = DialogResult.OK; }
            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException) { Ui.Error(this, ex.Message); }
        };
        var col = Ui.Column();
        col.Controls.AddRange([Ui.Text("Новий пароль", 13f, FontStyle.Bold), fields, Ui.Row(ok, cancel)]);
        Controls.Add(col);
        AcceptButton = ok;
        CancelButton = cancel;
    }
}

/// <summary>Вікно зі списком, який можна прокрутити й скопіювати.</summary>
internal sealed class TextForm : Form
{
    public TextForm(string title, string about, string text)
    {
        Text = title;
        Icon = AppIcon.Get();
        BackColor = Theme.Colors.Back;
        Size = new Size(Ui.Px(820), Ui.Px(460));
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = ShowInTaskbar = false;
        var head = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(Ui.Px(16), Ui.Px(12), Ui.Px(16), Ui.Px(8)) };
        head.Controls.Add(Ui.Text(about));
        var box = new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Text = text, BorderStyle = BorderStyle.None,
            Font = new Font("Consolas", 9.5f), BackColor = Theme.Colors.Card, ForeColor = Ui.Fore,
        };
        Controls.Add(box);
        Controls.Add(head);
        Shown += (_, _) => box.Select(0, 0);
    }
}

/// <summary>Перший запуск: створити нове сховище або підключити наявне (новий ПК).</summary>
internal sealed class SetupForm : Form
{
    private readonly LocalState _local;
    private readonly RadioButton _create = Ui.Radio("Почати з нуля — на цьому комп'ютері Сховок ще не робив копій");
    private readonly RadioButton _connect = Ui.Radio("У мене вже є копії — під'єднатися до них (новий комп'ютер)");
    private readonly RadioButton _toDrive = Ui.Radio("У моєму Google Drive (радимо)");
    private readonly RadioButton _toFolder = Ui.Radio("В іншій теці — зовнішній диск, флешка, мережа");
    private readonly TextBox _folder = Ui.Field(430);
    private readonly TextBox _driveName = Ui.Field(220);
    private readonly TableLayoutPanel _drivePart = Part(), _folderPart = Part();
    private readonly Label _passTitle = Step("");
    private readonly PasswordFields _pass = new();
    private readonly CheckBox _useRecovery = Ui.Check("Не пам'ятаю пароль — увійти ключем відновлення");
    private readonly CheckBox _remember = Ui.Check("Не питати пароль на цьому комп'ютері (потрібно для автоматичного бекапу)");
    private readonly Label _status = Ui.Hint("");
    private readonly Label _account = Ui.Inline("", Ui.Good);
    private readonly Btn _signIn = Ui.Secondary("");
    private readonly Btn _ok = Ui.Primary("Далі");

    public Session? Result { get; private set; }

    static TableLayoutPanel Part() => new() { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(Ui.Px(22), 0, 0, Ui.Px(4)) };

    static Label Step(string text)
    {
        var l = Ui.Text(text, 11f, FontStyle.Bold);
        l.Margin = new Padding(l.Margin.Left, Ui.Px(14), 0, Ui.Px(4));
        return l;
    }

    /// <summary>Перемикачі однієї групи мусять мати спільного батька — інакше вибір «де» скидав би вибір «що».</summary>
    static TableLayoutPanel Group(params Control[] items)
    {
        var g = Part();
        g.Margin = new Padding(0);
        g.Controls.AddRange(items);
        return g;
    }

    public SetupForm(LocalState local)
    {
        _local = local;
        Text = AppInfo.Title("перший запуск");
        Icon = AppIcon.Get();
        BackColor = Theme.Colors.Back;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;

        // Де: збережене місце, інакше Google Drive (якщо збірка вміє вхід), інакше тека.
        var saved = local.RepoPath ?? "";
        var drive = saved.Length > 0 ? StorageLocation.IsDrive(saved) : StorageLocation.HasClient;
        _driveName.Text = saved.Length > 0 && drive ? GoogleDriveStorage.RootNameOf(saved) : StorageLocation.DefaultDriveFolder;
        _driveName.AccessibleName = "Назва теки в Google Drive";
        _folder.Text = saved.Length > 0 && !drive ? saved : Ui.DefaultRepoPath();
        _folder.AccessibleName = "Тека для копій";
        (_toDrive.Checked, _toFolder.Checked) = (drive, !drive);
        (_connect.Checked, _create.Checked) = (saved.Length > 0, saved.Length == 0);
        _remember.Checked = true;

        _signIn.Click += async (_, _) => await DriveSignInAsync();
        _drivePart.Controls.Add(Ui.Row(_signIn, _account));
        _drivePart.Controls.Add(Ui.Hint("Вхід відбувається в браузері. Сховок не бачить вашого пароля Google та інших файлів на Диску — лише ті, які створив сам."));
        _drivePart.Controls.Add(new Expander("Інша назва теки", Ui.Row(Ui.Inline("Тека на Диску:"), _driveName)));
        var browse = Ui.Secondary("Обрати…");
        browse.Click += (_, _) =>
        {
            using var d = new FolderBrowserDialog { Description = "Тека для копій", UseDescriptionForTitle = true, SelectedPath = Directory.Exists(_folder.Text) ? _folder.Text : "" };
            if (d.ShowDialog(this) == DialogResult.OK) _folder.Text = d.SelectedPath;
        };
        _folderPart.Controls.Add(Ui.Row(_folder, browse));

        var col = Ui.Column();
        col.Controls.AddRange(
        [
            Ui.Header("Вітаємо у Сховку", "Сховок робить зашифровані копії ваших файлів. Без вашого пароля їх не прочитає ніхто."),
            Step("1. Що робимо?"), Group(_create, _connect),
            Step("2. Де зберігати копії?"), Group(_toDrive, _drivePart, _toFolder, _folderPart),
            _passTitle, _pass, _useRecovery, _remember, _status, _ok,
        ]);
        Controls.Add(col);
        AcceptButton = _ok;

        _create.CheckedChanged += (_, _) => UpdateMode();
        _toDrive.CheckedChanged += (_, _) => UpdateMode();
        _useRecovery.CheckedChanged += (_, _) => UpdateMode();
        _ok.Click += async (_, _) => await GoAsync();
        ShowAccount();
        UpdateMode();
    }

    /// <summary>Місце сховища з вибору у вікні.</summary>
    private string Location_ => _toDrive.Checked
        ? GoogleDriveStorage.Scheme + (_driveName.Text.Trim() is { Length: > 0 } n ? n : StorageLocation.DefaultDriveFolder)
        : _folder.Text.Trim();

    private void UpdateMode()
    {
        bool create = _create.Checked, code = !create && _useRecovery.Checked;
        SuspendLayout();
        _drivePart.Visible = _toDrive.Checked;
        _folderPart.Visible = !_toDrive.Checked;
        _useRecovery.Visible = !create;
        _pass.Confirm = create;
        _pass.RecoveryCode = code;
        _passTitle.Text = create ? "3. Придумайте пароль" : code ? "3. Ключ відновлення" : "3. Пароль від ваших копій";
        _ok.Text = create ? "Почати" : "Під'єднатися";
        ResumeLayout(true);
    }

    private void ShowAccount()
    {
        var signedIn = StorageLocation.LoadToken() is not null;
        _account.Visible = signedIn;
        _account.Text = "Вхід виконано" + (StorageLocation.Account is { } a ? ": " + a : "");
        _signIn.Text = signedIn ? "Увійти іншим акаунтом…" : "Увійти через Google…";
    }

    /// <summary>
    /// Вхід у Google: браузер → дозвіл. Клієнт Google вшито в програму; файл client_secret….json питаємо
    /// лише у збірці без нього (зібраній з вихідних кодів без локального клієнта).
    /// </summary>
    private async Task DriveSignInAsync()
    {
        try
        {
            if (!StorageLocation.HasClient)
            {
                using var d = new OpenFileDialog
                {
                    Title = "Файл OAuth-клієнта Google (client_secret_….json з Google Cloud Console)",
                    Filter = "Клієнт Google|client_secret*.json;*.json",
                };
                if (d.ShowDialog(this) != DialogResult.OK) return;
                StorageLocation.ImportClient(d.FileName);
            }
            _ok.Enabled = _signIn.Enabled = false;
            _status.Text = "У браузері відкрито вхід у Google. Увійдіть і дозвольте доступ (чекаю до 5 хвилин)…";
            await this.OffUi(StorageLocation.SignIn);
            ShowAccount();
            _status.Text = "";
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            _status.Text = "";
            Ui.Error(this, ex.Message);
        }
        finally { _ok.Enabled = _signIn.Enabled = true; }
    }

    private async Task GoAsync()
    {
        var path = Location_;
        bool create = _create.Checked, recovery = !create && _useRecovery.Checked, remember = _remember.Checked;
        if (path.Length == 0) { Ui.Note(this, "Оберіть теку", "Вкажіть теку, де лежатимуть копії."); return; }
        if (_pass.Problem is { } why) { Ui.Note(this, recovery ? "Потрібен ключ" : "Потрібен пароль", why); _pass.Focus(); return; }
        var secret = _pass.Value;
        if (StorageLocation.IsDrive(path) && StorageLocation.LoadToken() is null)
        {
            await DriveSignInAsync(); // сховище в Google Drive, а входу ще не було — спершу вхід, далі як звичайно
            if (StorageLocation.LoadToken() is null) return;
        }

        _ok.Enabled = false;
        _status.Text = create ? "Готую місце для копій…" : "Перевіряю…";
        try
        {
            if (create)
            {
                var (repo, code) = await this.OffUi(() => Repository.Create(StorageLocation.Open(path), secret));
                using (var rc = new RecoveryCodeForm(code, path)) rc.ShowDialog(this);
                Result = Session.Start(_local, repo, remember);
            }
            else
            {
                var storage = await this.OffUi(() => StorageLocation.Open(path));
                if (!Repository.IsRepository(storage))
                    throw new FileNotFoundException("Тут немає копій Сховку. Перевірте, чи та сама тека і чи той самий акаунт Google.");
                var repo = await this.OffUi(() => recovery ? Repository.OpenWithRecoveryCode(storage, secret) : Repository.OpenWithPassword(storage, secret));
                Result = Session.Start(_local, repo, remember);
                if (recovery)
                    Ui.Note(this, "Ви увійшли ключем відновлення", "Тепер задайте новий пароль: «Налаштування» → «Змінити пароль…».");
            }
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex) when (ex is WrongPasswordException or ArgumentException or FileNotFoundException or InvalidOperationException or FormatException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _status.Text = "";
            Ui.Error(this, ex.Message);
        }
        finally { _ok.Enabled = true; }
    }
}

/// <summary>Ключ відновлення показується один раз. Закрити вікно можна, лише підтвердивши, що його записано.</summary>
internal sealed class RecoveryCodeForm : Form
{
    public RecoveryCodeForm(string code, string repoPath)
    {
        Text = "Ключ відновлення — запишіть його";
        Icon = AppIcon.Get();
        BackColor = Theme.Colors.Back;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ControlBox = false;

        var col = Ui.Column();
        col.Controls.Add(Ui.Header("Запишіть ключ відновлення", null));
        col.Controls.Add(Ui.Text("Якщо забудете пароль, відкрити копії можна буде лише цим ключем. Його не зберігає ні програма, ні Google, і вдруге він не покажеться.", 10.5f, color: Ui.Warn));
        col.Controls.Add(Ui.Text("Перепишіть на папір або надрукуйте і покладіть окремо від комп'ютера."));
        var groups = code.Split('-');
        var lines = string.Join(Environment.NewLine, Enumerable.Range(0, 4).Select(i => string.Join("-", groups.Skip(i * 4).Take(4))));
        var font = new Font("Consolas", 18f, FontStyle.Bold);
        var size = TextRenderer.MeasureText(lines, font);
        var box = new TextBox
        {
            Text = lines, Multiline = true, ReadOnly = true, Font = font, TextAlign = HorizontalAlignment.Center,
            Width = Math.Max(Ui.Px(560), size.Width + Ui.Px(30)), Height = size.Height + Ui.Px(14), BackColor = Ui.AccentSoft, ForeColor = Ui.Fore,
            BorderStyle = BorderStyle.FixedSingle, TabStop = false, AccessibleName = "Ключ відновлення", Margin = new Padding(0, Ui.Px(8), 0, Ui.Px(8)),
        };
        col.Controls.Add(box);

        var copy = Ui.Secondary("Копіювати");
        copy.Click += (_, _) => Clipboard.SetText(code);
        var print = Ui.Secondary("Друкувати…");
        print.Click += (_, _) => Print(lines, repoPath);
        col.Controls.Add(Ui.Row(print, copy));

        var confirm = Ui.Check("Ключ записано, зберігатиму його окремо від комп'ютера");
        var done = Ui.Primary("Готово");
        done.Enabled = false;
        confirm.CheckedChanged += (_, _) => done.Enabled = confirm.Checked;
        done.Click += (_, _) => { Clipboard.Clear(); Close(); };
        col.Controls.Add(confirm);
        col.Controls.Add(done);
        Controls.Add(col);
    }

    private void Print(string lines, string repoPath)
    {
        using var doc = new System.Drawing.Printing.PrintDocument { DocumentName = "Сховок — ключ відновлення" };
        doc.PrintPage += (_, e) =>
        {
            var g = e.Graphics!;
            using var title = new Font("Segoe UI", 16f, FontStyle.Bold);
            using var body = new Font("Segoe UI", 11f);
            using var mono = new Font("Consolas", 20f, FontStyle.Bold);
            float y = 80;
            g.DrawString("Сховок — ключ відновлення", title, Brushes.Black, 80, y); y += 50;
            g.DrawString($"Сховище: {repoPath}\nСтворено: {DateTime.Now:dd.MM.yyyy HH:mm}\nЗберігати окремо від комп'ютера. Хто має цей ключ — читає всі копії.", body, Brushes.Black, new RectangleF(80, y, 680, 100)); y += 110;
            g.DrawString(lines, mono, Brushes.Black, 80, y);
        };
        using var dlg = new PrintDialog { Document = doc, UseEXDialog = true };
        if (dlg.ShowDialog(this) == DialogResult.OK) doc.Print();
    }
}
