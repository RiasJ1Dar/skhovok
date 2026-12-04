using Skhovok.Core.Repo;
using Skhovok.Core.Storage;

namespace Skhovok.App;

internal static class Ui
{
    public static readonly Color Accent = Color.FromArgb(0, 87, 184);       // синій
    public static readonly Color AccentSoft = Color.FromArgb(232, 240, 251);
    public static readonly Color Good = Color.FromArgb(22, 128, 61);
    public static readonly Color Bad = Color.FromArgb(185, 28, 28);
    public static readonly Color Warn = Color.FromArgb(180, 95, 6);
    public static readonly Color Muted = Color.FromArgb(90, 98, 110);

    public static Label Text(string text, float size = 9.75f, FontStyle style = FontStyle.Regular, Color? color = null) => new()
    {
        Text = text, AutoSize = true, Font = new Font("Segoe UI", size, style), ForeColor = color ?? SystemColors.ControlText,
        Margin = new Padding(0, 4, 0, 4), MaximumSize = new Size(760, 0),
    };

    public static Button Primary(string text) => new()
    {
        Text = text, AutoSize = true, Padding = new Padding(14, 6, 14, 6), BackColor = Accent, ForeColor = Color.White,
        FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 10f, FontStyle.Bold), Margin = new Padding(0, 6, 8, 6),
        FlatAppearance = { BorderSize = 0 },
    };

    public static Button Secondary(string text) => new()
    {
        Text = text, AutoSize = true, Padding = new Padding(10, 4, 10, 4), Margin = new Padding(0, 6, 8, 6),
    };

    public static TableLayoutPanel Column() => new()
    {
        ColumnCount = 1, Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(20),
    };

    public static FlowLayoutPanel Row() => new()
    {
        FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, Margin = new Padding(0), Dock = DockStyle.Top,
    };

    public static string DefaultRepoPath()
    {
        foreach (var my in new[] { @"G:\Мій диск", @"G:\My Drive" })
            if (Directory.Exists(my)) return Path.Combine(my, "Skhovok");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Skhovok");
    }

    public static void Error(IWin32Window owner, string message) =>
        MessageBox.Show(owner, message, "Сховок", MessageBoxButtons.OK, MessageBoxIcon.Error);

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

/// <summary>Перший запуск: створити нове сховище або підключити наявне (новий ПК).</summary>
internal sealed class SetupForm : Form
{
    private readonly LocalState _local;
    private readonly RadioButton _create = new() { Text = "Створити нове сховище", AutoSize = true, Checked = true };
    private readonly RadioButton _connect = new() { Text = "Підключити наявне (новий ПК або після перевстановлення)", AutoSize = true };
    private readonly TextBox _path = new() { Width = 520 };
    private readonly TextBox _pass1 = new() { Width = 360, UseSystemPasswordChar = true };
    private readonly TextBox _pass2 = new() { Width = 360, UseSystemPasswordChar = true };
    private readonly Label _pass2Label = Ui.Text("Повторіть пароль:");
    private readonly CheckBox _useRecovery = new() { Text = "Пароль втрачено — увійти ключем відновлення", AutoSize = true, Visible = false };
    private readonly CheckBox _remember = new() { Text = "Пам'ятати ключ на цьому ПК (потрібно для автоматичного бекапу)", AutoSize = true, Checked = true };
    private readonly Label _status = Ui.Text("", color: Ui.Muted);
    private readonly Label _account = Ui.Text("", color: Ui.Good);
    private readonly Button _ok = Ui.Primary("Далі");

    public Session? Result { get; private set; }

    public SetupForm(LocalState local)
    {
        _local = local;
        Text = AppInfo.Title("налаштування сховища");
        Icon = AppIcon.Get();
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;

        var col = Ui.Column();
        col.Controls.Add(Ui.Text("Сховок", 16f, FontStyle.Bold, Ui.Accent));
        col.Controls.Add(Ui.Text("Зашифровані резервні копії: Калина-512 + AES-256. Без пароля чи ключа відновлення дані не прочитає ніхто.", color: Ui.Muted));
        col.Controls.Add(_create);
        col.Controls.Add(_connect);

        col.Controls.Add(Ui.Text("Де зберігати зашифровані копії:", style: FontStyle.Bold));
        var pathRow = Ui.Row();
        // Вхід у Google уже виконано — пропонуємо Google Drive напряму (рекомендовано), інакше теку.
        _path.Text = !string.IsNullOrEmpty(local.RepoPath) ? local.RepoPath
            : StorageLocation.HasClient ? GoogleDriveStorage.Scheme + StorageLocation.DefaultDriveFolder
            : Ui.DefaultRepoPath();
        var browse = Ui.Secondary("Огляд…");
        browse.Click += (_, _) =>
        {
            using var d = new FolderBrowserDialog { Description = "Тека сховища", UseDescriptionForTitle = true, SelectedPath = Directory.Exists(_path.Text) ? _path.Text : "" };
            if (d.ShowDialog(this) == DialogResult.OK) _path.Text = d.SelectedPath;
        };
        var signedIn = StorageLocation.LoadToken() is not null;
        var drive = Ui.Secondary(signedIn ? "Увійти іншим акаунтом Google…" : "Увійти через Google…");
        drive.Click += async (_, _) => { await DriveSignInAsync(); drive.Text = StorageLocation.LoadToken() is null ? "Увійти через Google…" : "Увійти іншим акаунтом Google…"; };
        pathRow.Controls.Add(_path);
        pathRow.Controls.Add(drive);
        pathRow.Controls.Add(browse);
        col.Controls.Add(pathRow);
        col.Controls.Add(_account);
        col.Controls.Add(Ui.Text("Рекомендовано: Google Drive напряму (gdrive://…) — через API, без Google Drive для ПК: кожен файл після завантаження " +
                                 "звіряється з MD5, який порахував Google, а бекап завершено — значить, усе вже в хмарі. Сховок бачить лише файли, створені ним самим, " +
                                 "і не бачить вашого пароля Google — вхід відбувається в браузері. " +
                                 "«Огляд…» — звичайна тека (зовнішній диск, мережева тека, тека Google Drive для ПК).", color: Ui.Muted));
        ShowAccount();

        col.Controls.Add(Ui.Text("Пароль (не коротший за 12 символів; краще фраза з кількох слів):", style: FontStyle.Bold));
        col.Controls.Add(_pass1);
        col.Controls.Add(_pass2Label);
        col.Controls.Add(_pass2);
        col.Controls.Add(_useRecovery);
        col.Controls.Add(_remember);
        col.Controls.Add(_status);
        col.Controls.Add(_ok);
        Controls.Add(col);
        AcceptButton = _ok;

        _create.CheckedChanged += (_, _) => UpdateMode();
        _useRecovery.CheckedChanged += (_, _) => UpdateMode();
        _ok.Click += async (_, _) => await GoAsync();
        if (!string.IsNullOrEmpty(local.RepoPath)) _connect.Checked = true;
        UpdateMode();
    }

    private void UpdateMode()
    {
        bool create = _create.Checked;
        _pass2.Visible = _pass2Label.Visible = create;
        _useRecovery.Visible = !create;
        _pass1.UseSystemPasswordChar = create || !_useRecovery.Checked;
        _pass1.Width = !create && _useRecovery.Checked ? 640 : 360;
        _ok.Text = create ? "Створити сховище" : "Підключити";
    }

    private void ShowAccount()
    {
        var signedIn = StorageLocation.LoadToken() is not null;
        _account.Visible = signedIn;
        _account.Text = "✓ Вхід у Google виконано" + (StorageLocation.Account is { } a ? ": " + a : "") + ".";
    }

    /// <summary>
    /// Вхід у Google: браузер → дозвіл → місце сховища стає «gdrive://Skhovok». Клієнт Google вшито в програму;
    /// файл client_secret….json питаємо лише у збірці без нього (зібраній з вихідних кодів без локального клієнта).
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
            _ok.Enabled = false;
            _status.Text = "У браузері відкрито вхід у Google — увійдіть і дозвольте доступ (до 5 хвилин)…";
            await this.OffUi(StorageLocation.SignIn);
            _path.Text = GoogleDriveStorage.Scheme + StorageLocation.DefaultDriveFolder;
            ShowAccount();
            _status.Text = "Сховище буде в «Мій диск/" + StorageLocation.DefaultDriveFolder + "».";
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            _status.Text = "";
            Ui.Error(this, ex.Message);
        }
        finally { _ok.Enabled = true; }
    }

    private async Task GoAsync()
    {
        var path = _path.Text.Trim();
        var secret = _pass1.Text;
        bool create = _create.Checked, recovery = _useRecovery.Checked, remember = _remember.Checked;
        if (path.Length == 0) { Ui.Error(this, "Вкажіть теку сховища."); return; }
        if (create && secret != _pass2.Text) { Ui.Error(this, "Паролі не збігаються."); return; }
        if (StorageLocation.IsDrive(path) && StorageLocation.LoadToken() is null)
        {
            await DriveSignInAsync(); // сховище в Google Drive, а входу ще не було — спершу вхід, далі як звичайно
            if (StorageLocation.LoadToken() is null) return;
        }

        _ok.Enabled = false;
        _status.Text = create ? "Створюю сховище (Argon2id, ~1 с)…" : "Перевіряю пароль…";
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
                if (!Repository.IsRepository(storage)) throw new FileNotFoundException("У цій теці немає сховища (немає файлу skhovok.config).");
                var repo = await this.OffUi(() => recovery ? Repository.OpenWithRecoveryCode(storage, secret) : Repository.OpenWithPassword(storage, secret));
                Result = Session.Start(_local, repo, remember);
                if (recovery)
                    MessageBox.Show(this, "Ви увійшли ключем відновлення. Задайте новий пароль: «Налаштування» → «Змінити пароль».", "Сховок", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ControlBox = false;

        var col = Ui.Column();
        col.Controls.Add(Ui.Text("Ключ відновлення", 14f, FontStyle.Bold, Ui.Accent));
        col.Controls.Add(Ui.Text("Якщо забудете пароль, відкрити сховище можна ЛИШЕ цим ключем. Його не зберігає ні програма, ні Google. " +
                                 "Перепишіть на папір або роздрукуйте і покладіть окремо від комп'ютера.", color: Ui.Bad));
        var groups = code.Split('-');
        var lines = string.Join(Environment.NewLine, Enumerable.Range(0, 4).Select(i => string.Join("-", groups.Skip(i * 4).Take(4))));
        var box = new TextBox
        {
            Text = lines, Multiline = true, ReadOnly = true, Font = new Font("Consolas", 18f, FontStyle.Bold),
            Width = 560, Height = 150, BackColor = Ui.AccentSoft, BorderStyle = BorderStyle.FixedSingle, TabStop = false,
        };
        col.Controls.Add(box);
        col.Controls.Add(Ui.Text("Сховище: " + repoPath, color: Ui.Muted));

        var row = Ui.Row();
        var copy = Ui.Secondary("Копіювати");
        copy.Click += (_, _) => Clipboard.SetText(code);
        var print = Ui.Secondary("Друкувати…");
        print.Click += (_, _) => Print(lines, repoPath);
        row.Controls.Add(copy);
        row.Controls.Add(print);
        col.Controls.Add(row);

        var confirm = new CheckBox { Text = "Я записав(ла) ключ відновлення і зберігатиму його окремо", AutoSize = true };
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
