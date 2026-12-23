using System.Diagnostics;
using Skhovok.Core.Backup;
using Skhovok.Core.Hashing;
using Skhovok.Core.Repo;

namespace Skhovok.App;

/// <summary>
/// Перевірка хешу файлу — самостійно, без зовнішніх програм. Працює і як сторінка головного вікна
/// (тоді вміє ще звірити файл з його версією в бекапі), і як окреме вікно: <c>Skhovok.exe hash</c>.
/// </summary>
internal sealed class HashPanel : UserControl
{
    private readonly Session? _s;
    private readonly TextBox _path = Ui.Field(500);
    private readonly TextBox _expected = Ui.Field(690);
    private readonly FlowLayoutPanel _algos = Ui.Row();
    private readonly Btn _checkSums = Ui.Secondary("Перевірити за файлом сум…");
    private readonly Btn _makeSums = Ui.Secondary("Створити файл сум для теки…");
    private readonly Btn _run = Ui.Primary("Перевірити");
    private readonly Btn _fromBackup = Ui.Secondary("Порівняти з бекапом");
    private readonly Btn _copy = Ui.Link("Копіювати результат");
    private readonly Card _result = new("Результат") { Visible = false };
    private readonly Bar _bar = new() { Width = Ui.ContentWidth - Ui.Px(40), Margin = new Padding(0, Ui.Px(4), 0, Ui.Px(4)) };
    private readonly Label _verdict = Ui.Text("", 11f, FontStyle.Bold);
    private readonly TextBox _out = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = Ui.ContentWidth - Ui.Px(40), Height = Ui.Px(210),
        Font = new Font("Consolas", 9f), BackColor = Theme.Colors.Field, ForeColor = Theme.Colors.Text, BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Подробиці",
    };
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 200 };
    private readonly Panel _page;
    private CancellationTokenSource? _cts;
    private long _done, _total;

    public HashPanel(Session? session)
    {
        _s = session;
        Dock = DockStyle.Fill;
        BackColor = Theme.Colors.Back;
        AllowDrop = true;

        var browse = Ui.Secondary("Обрати файл…");
        browse.Click += (_, _) =>
        {
            using var d = new OpenFileDialog { Title = "Файл для перевірки", CheckFileExists = true };
            if (d.ShowDialog(this) == DialogResult.OK) _path.Text = d.FileName;
        };
        _path.PlaceholderText = "перетягніть сюди файл або натисніть «Обрати файл…»";
        _path.AccessibleName = "Файл";
        _expected.PlaceholderText = "вставте хеш із сайту чи листа, якщо він є";
        _expected.AccessibleName = "Хеш для звірки";
        _expected.Font = new Font("Consolas", 10f);

        var tips = new ToolTip();
        foreach (var a in FileHasher.All)
        {
            var cb = Ui.Check(a.Id);
            cb.Tag = a.Id;
            cb.Margin = new Padding(0, Ui.Px(3), Ui.Px(14), Ui.Px(3));
            cb.Checked = FileHasher.DefaultIds.Contains(a.Id);
            tips.SetToolTip(cb, a.Title);
            _algos.Controls.Add(cb);
        }
        _run.Click += (_, _) => { if (_cts is null) Compute(); else _cts.Cancel(); };
        _fromBackup.Click += async (_, _) => await CompareWithBackup();
        _fromBackup.Visible = _s is not null;
        _copy.Click += (_, _) => { if (_out.TextLength > 0) Clipboard.SetText(_out.Text); };
        _checkSums.Click += (_, _) => CheckSumsFile();
        _makeSums.Click += (_, _) => MakeSumsFiles();

        var file = new Card("Який файл перевірити?");
        file.Controls.AddRange([Ui.Row(_path, browse), Ui.Text("Хеш, який має вийти (необов'язково)"), _expected,
            Ui.Hint("Сховок сам розпізнає, яким алгоритмом пораховано цей хеш."), Ui.Row(_run, _fromBackup)]);
        file.Controls.Add(new Expander("Додатково", Ui.Text("Які хеші рахувати"), _algos,
            Ui.Text("Багато файлів одразу"), Ui.Row(_checkSums, _makeSums)));
        _result.Controls.AddRange([_bar, _verdict, _out, _copy]);
        Controls.Add(_page = MainForm.PageOf("Перевірка файлу",
            _s is null ? "Чи не зіпсувався файл і чи справжній він: порівняйте його хеш із тим, що вказав автор."
                       : "Чи не зіпсувався файл і чи справжній він: порівняйте його з копією в бекапі або з хешем, який вказав автор.", file, _result));
        _page.Dock = DockStyle.Fill;

        _tick.Tick += (_, _) => { if (_total > 0) _bar.Value = (int)Math.Min(1000, 1000 * Interlocked.Read(ref _done) / _total); };
        DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) => { if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } f) _path.Text = f[0]; };
    }

    /// <summary>Підставити файл ззовні (аргумент командного рядка).</summary>
    public void SetFile(string path) => _path.Text = path;

    private List<string> Chosen() => _algos.Controls.OfType<CheckBox>().Where(c => c.Checked).Select(c => (string)c.Tag!).ToList();

    private bool Begin(string what)
    {
        var path = _path.Text.Trim().Trim('"');
        if (!File.Exists(path)) { Ui.Note(this, "Оберіть файл", path.Length == 0 ? "Спершу оберіть файл, який перевірити." : $"Файлу «{path}» немає."); return false; }
        _path.Text = path;
        BeginWork(what, new FileInfo(path).Length);
        return true;
    }

    private void BeginWork(string what, long total)
    {
        _cts = new CancellationTokenSource();
        _result.Visible = true;
        _done = 0;
        _total = Math.Max(1, total);
        _bar.Value = 0;
        _verdict.Text = what;
        _verdict.ForeColor = Ui.Muted;
        _out.Clear();
        _run.Text = "Зупинити";
        _fromBackup.Enabled = _checkSums.Enabled = _makeSums.Enabled = false;
        _tick.Start();
    }

    private void End()
    {
        _tick.Stop();
        _cts?.Dispose();
        _cts = null;
        _run.Text = "Перевірити";
        _fromBackup.Enabled = _checkSums.Enabled = _makeSums.Enabled = true;
    }

    /// <summary>Перевірка файлу контрольних сум (.md5, .sha256, … або BSD-формат) — усі файли зі списку.</summary>
    private async void CheckSumsFile()
    {
        using var d = new OpenFileDialog
        {
            Title = "Файл контрольних сум",
            Filter = "Файли сум|" + string.Join(";", ChecksumFile.Extensions.Keys.Select(e => "*" + e)) + ";*.hash;*.txt;*SUMS*|Усі файли|*.*",
        };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        await RunSumsCheck(d.FileName);
    }

    internal async Task RunSumsCheck(string sumsFile)
    {
        List<ChecksumEntry> entries;
        try { entries = ChecksumFile.Read(sumsFile); }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException) { Ui.Error(this, ex.Message); return; }
        var dir = Path.GetDirectoryName(Path.GetFullPath(sumsFile))!;
        long total = entries.Sum(e => { var f = new FileInfo(Path.Combine(dir, e.RelPath)); return f.Exists ? f.Length : 0; });
        BeginWork($"Перевіряю {entries.Count:N0} файлів зі списку…", total);
        var ct = _cts!.Token;
        long before = 0;
        try
        {
            var res = await this.OffUi(() => ChecksumFile.Verify(sumsFile, f =>
            {
                Interlocked.Exchange(ref _done, before);
                before += File.Exists(f) ? new FileInfo(f).Length : 0;
            }, ct));
            _bar.Value = _bar.Maximum;
            int ok = res.Count(r => r.IsOk), bad = res.Count - ok;
            _verdict.ForeColor = bad == 0 ? Ui.Good : Ui.Bad;
            _verdict.Text = bad == 0
                ? $"✓ Усі {ok:N0} файлів збігаються."
                : $"✗ Збігається {ok:N0}, ПРОБЛЕМ: {bad:N0} (не збігається {res.Count(r => r.Status == ChecksumStatus.Mismatch)}, відсутні {res.Count(r => r.Status == ChecksumStatus.Missing)}, помилки {res.Count(r => r.Status == ChecksumStatus.Error)}).";
            var lines = new List<string> { sumsFile, $"Алгоритм: {string.Join(", ", res.Select(r => r.Entry.AlgorithmId).Distinct())}", "" };
            // Спершу проблеми — щоб їх не довелося шукати серед тисяч «OK».
            foreach (var r in res.OrderBy(r => r.IsOk))
                lines.Add(r.Status switch
                {
                    ChecksumStatus.Ok => "OK          ",
                    ChecksumStatus.OkReversed => "OK (зворот.)",
                    ChecksumStatus.Mismatch => "НЕ ЗБІГ.    ",
                    ChecksumStatus.Missing => "ВІДСУТНІЙ   ",
                    _ => "ПОМИЛКА     ",
                } + "  " + r.Entry.RelPath + (r.Error is null ? "" : "  — " + r.Error));
            _out.Text = string.Join("\r\n", lines);
        }
        catch (Exception ex) { Fail(ex); }
        finally { End(); }
    }

    /// <summary>Створює в обраній теці файл сум для кожного позначеного алгоритму: «&lt;тека&gt;.sha256» тощо.</summary>
    private async void MakeSumsFiles()
    {
        var algos = Chosen().Where(a => ChecksumFile.Extensions.Values.Contains(a)).ToList();
        if (algos.Count == 0) { Ui.Note(this, "Не вибрано жодного хешу", "Позначте хоча б один у «Додатково», наприклад SHA-256."); return; }
        using var d = new FolderBrowserDialog { Description = "Тека, для файлів якої створити контрольні суми", UseDescriptionForTitle = true };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        var folder = d.SelectedPath;
        var name = new DirectoryInfo(folder).Name.TrimEnd(':', '\\');
        var targets = algos.Select(a => Path.Combine(folder, name + ChecksumFile.ExtensionFor(a))).ToList();
        var existing = targets.Where(File.Exists).ToList();
        if (existing.Count > 0 && !Ui.Ask(this, "Замінити наявні файли сум?", string.Join("\n", existing), "Замінити", danger: true)) return;
        long total;
        try { total = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) * algos.Count; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Ui.Error(this, ex.Message); return; }
        BeginWork("Рахую контрольні суми…", total);
        var ct = _cts!.Token;
        long done = 0;
        try
        {
            var lines = new List<string> { folder, "" };
            for (int i = 0; i < algos.Count; i++)
            {
                var (a, t) = (algos[i], targets[i]);
                var n = await this.OffUi(() => ChecksumFile.Create(folder, a, t, f =>
                {
                    Interlocked.Exchange(ref _done, done);
                    done += new FileInfo(f).Length;
                }, ct, alsoSkip: targets)); // файли сум одного запуску не потрапляють один в одного
                lines.Add($"{a,-11} {n:N0} файлів → {t}");
            }
            _bar.Value = _bar.Maximum;
            _verdict.ForeColor = Ui.Good;
            _verdict.Text = "✓ Файли сум створено. Перевірити їх можна тут же — «Перевірити за файлом сум…».";
            _out.Text = string.Join("\r\n", lines);
        }
        catch (Exception ex) { Fail(ex); }
        finally { End(); }
    }

    private void Fail(Exception ex)
    {
        _bar.Value = 0;
        _verdict.ForeColor = Ui.Bad;
        _verdict.Text = ex is OperationCanceledException ? "Зупинено." : "Помилка: " + ex.Message;
        if (ex is not OperationCanceledException) Log.Write("Перевірка хешу: " + ex);
    }

    /// <summary>Хеш для звірки (для рендеру сторінки в тестах).</summary>
    internal void SetExpected(string hex) => _expected.Text = hex;

    internal async void Compute()
    {
        var algos = Chosen();
        if (algos.Count == 0) { Ui.Note(this, "Не вибрано жодного хешу", "Позначте хоча б один у «Додатково», наприклад SHA-256."); return; }
        if (!Begin("Рахую…")) return;
        var path = _path.Text;
        var ct = _cts!.Token;
        var sw = Stopwatch.StartNew();
        try
        {
            var res = await this.OffUi(() => FileHasher.ComputeFile(path, algos, (d, _) => Interlocked.Exchange(ref _done, d), ct));
            _bar.Value = _bar.Maximum;
            var len = new FileInfo(path).Length;
            var lines = new List<string> { path, $"Розмір: {len:N0} байт ({Format.Bytes(len)}), час: {sw.Elapsed.TotalSeconds:F1} с", "" };
            lines.AddRange(res.Select(r => $"{r.AlgorithmId,-11} {r.Hex}"));
            var exp = _expected.Text.Trim();
            if (exp.Length > 0)
            {
                var (hit, how) = FileHasher.FindMatch(exp, res);
                if (hit is null)
                {
                    _verdict.ForeColor = Ui.Bad;
                    _verdict.Text = "✗ Не збігається: файл інший або пошкоджений.";
                    lines.Add("");
                    lines.Add("Очікувався: " + FileHasher.Normalize(exp));
                    lines.Add("Якщо це хеш іншого алгоритму, позначте його в «Додатково» і перевірте ще раз.");
                }
                else
                {
                    _verdict.ForeColor = Ui.Good;
                    _verdict.Text = how == HashMatch.Match
                        ? $"✓ Збігається ({hit.AlgorithmId}). Файл справжній і цілий."
                        : $"✓ Збігається ({hit.AlgorithmId}, байти у зворотному порядку — як у .hash-файлах).";
                }
            }
            else
            {
                _verdict.ForeColor = Ui.Good;
                _verdict.Text = "Готово. Щоб звірити, вставте хеш у поле вище й натисніть «Перевірити» ще раз.";
            }
            if (res.Any(r => r.AlgorithmId.StartsWith("GOST", StringComparison.Ordinal)))
                lines.Add("\r\nГОСТ показано у стандартному порядку байтів; зворотний порядок теж розпізнається при звірці.");
            _out.Text = string.Join("\r\n", lines);
        }
        catch (Exception ex) { Fail(ex); }
        finally { End(); }
    }

    /// <summary>Звіряє файл на диску з його найновішою версією в бекапі (за Купиною-512 зі знімка).</summary>
    internal async Task CompareWithBackup()
    {
        if (_s is null) return;
        if (!Begin("Шукаю файл у версіях бекапу…")) return;
        var path = Path.GetFullPath(_path.Text);
        var ct = _cts!.Token;
        try
        {
            var found = await this.OffUi<(Snapshot Snap, SnapshotEntry Entry)?>(() =>
            {
                // Той самий шлях на іншому ПК — інший файл. Чужі версії — лише якщо у своїх його немає (напр. ПК перейменували).
                foreach (var mine in new[] { true, false })
                    foreach (var name in Enumerable.Reverse(Snapshot.List(_s.Repo)))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Origin.Here.Equals(Origins.Of(_s.Repo, name)) != mine) continue;
                        var snap = Snapshot.Load(_s.Repo, name);
                        if (FileHasher.FindInSnapshot(snap, path) is { } e) return (snap, e);
                    }
                return null;
            });
            if (found is not { } f)
            {
                _verdict.ForeColor = Ui.Bad;
                _verdict.Text = "Цього файлу немає в жодній копії: він не в тих теках, що зберігаються.";
                return;
            }
            _verdict.Text = "Рахую Купину-512 файлу на диску…";
            var res = await this.OffUi(() => FileHasher.ComputeFile(path, ["KUPINA-512"], (d, _) => Interlocked.Exchange(ref _done, d), ct));
            _bar.Value = _bar.Maximum;
            var inBackup = Convert.ToHexString(f.Entry.Kupyna512);
            var same = inBackup == res[0].Hex;
            _verdict.ForeColor = same ? Ui.Good : Ui.Bad;
            _verdict.Text = same
                ? "✓ Файл на диску такий самий, як у бекапі."
                : "✗ Файл на диску відрізняється від копії в бекапі: його змінили або пошкодили.";
            var disk = new FileInfo(path);
            _out.Text = string.Join("\r\n",
                path,
                $"Версія бекапу: {f.Snap.TimeUtc.ToLocalTime():dd.MM.yyyy HH:mm}",
                "",
                $"           {"розмір, байт",15}  змінено",
                $"у бекапі:  {f.Entry.Size,15:N0}  {f.Entry.ModifiedUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss}",
                $"на диску:  {disk.Length,15:N0}  {disk.LastWriteTime:dd.MM.yyyy HH:mm:ss}",
                "",
                "KUPINA-512 у бекапі: " + inBackup,
                "KUPINA-512 на диску: " + res[0].Hex,
                same ? "" : "\r\nПотрібна версія з бекапу? «Відновити» → оберіть дату → файл.");
        }
        catch (Exception ex) { Fail(ex); }
        finally { End(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _cts?.Cancel(); _tick.Dispose(); }
        base.Dispose(disposing);
    }
}

/// <summary>Окреме вікно перевірки хешу — без сховища і ключа.</summary>
internal sealed class HashForm : Form
{
    public HashForm(string? file)
    {
        Text = AppInfo.Title("перевірка файлу");
        Icon = AppIcon.Get();
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Colors.Back;
        Size = new Size(Ui.ContentWidth + Ui.Px(90), Ui.Px(700));
        Font = new Font("Segoe UI", 9.75f);
        var p = new HashPanel(null);
        if (file is not null) p.SetFile(file);
        Controls.Add(p);
    }
}
