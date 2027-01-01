using Skhovok.Core.Backup;
using Skhovok.Core.Repo;
using Skhovok.Core.Settings;
using Skhovok.Core.Storage;

namespace Skhovok.App;

/// <summary>
/// Діагностика розмітки: малює всі сторінки й вікна в PNG без участі людини, у кожній темі — окрема тека.
/// Теми перемикаються так само, як це робить людина (вікно перевідкривається), тож перевіряється і саме перемикання.
/// Працює ЛИШЕ з SKHOVOK_HOME (ізольований стан) і тимчасовим сховищем — справжні налаштування і дані не зачіпаються.
/// </summary>
internal static class UiRender
{
    public static int Run(string outDir)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SKHOVOK_HOME")))
        {
            Console.Error.WriteLine("--render-ui потребує SKHOVOK_HOME (ізольований стан).");
            return 2;
        }
        Directory.CreateDirectory(outDir);
        var weak = Theme.ContrastProblems().ToList();
        File.WriteAllLines(Path.Combine(outDir, "contrast.txt"), weak.Count == 0 ? ["усі пари кольорів читаються"] : weak);
        Assert(weak.Count == 0, "замало контрасту: " + string.Join("; ", weak));
        Assert(MainForm.OnlySkippedFiles(false, "Бекап за розкладом", "знімок 2026-12-20: файлів 145 764, нових 1,2 ГБ, помилок 3; повна перевірка OK") == 3 &&
               MainForm.OnlySkippedFiles(false, "Бекап", "знімок x: файлів 5, нових 0 Б, помилок 1; ШВИДКА ПЕРЕВІРКА: проблем 2") == 0 &&
               MainForm.OnlySkippedFiles(false, "Бекап", "Немає мережі") == 0, "пропущені файли розпізнано хибно");

        var work = Path.Combine(Path.GetTempPath(), "skhovok-ui-" + Guid.NewGuid().ToString("N")[..8]);
        var data = Path.Combine(work, "Документи");
        Directory.CreateDirectory(Path.Combine(data, "Тека-1"));
        File.WriteAllText(Path.Combine(data, "Тека-1", "акт.txt"), "тест");
        File.WriteAllBytes(Path.Combine(data, "звіт.pdf"), new byte[200_000]);

        var (repo, code) = Repository.Create(new FolderStorage(Path.Combine(work, "сховище")), "тестовий пароль для розмітки");
        var blank = LocalState.Load();
        using var session = Session.Start(LocalState.Load(), repo, rememberKey: false);
        // Інший ПК у тому самому сховищі: одну його теку отримуємо, другу лишаємо вибрати в діалозі.
        var other = new Origin("НОУТБУК", "Олена");
        var there = Path.Combine(work, "ноутбук");
        var here = Path.Combine(work, "отримане", "Робота");
        foreach (var (rel, size) in new[] { (Path.Combine("Робота", "план.docx"), 40_000), (Path.Combine("Робота", "Звіти", "звіт.xlsx"), 90_000), (Path.Combine("Фото", "ліс.jpg"), 700_000) })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(there, rel))!);
            File.WriteAllBytes(Path.Combine(there, rel), new byte[size]);
        }
        new BackupEngine(repo, FileCache.InMemory(), new BackupProgress()) { Origin = other }
            .Run([new() { Name = "Робота", Path = Path.Combine(there, "Робота") }, new() { Name = "Фото", Path = Path.Combine(there, "Фото") }]);
        var received = session.UpdateSettings(s => s.Receive.Add(other, "Робота", here, []));
        var got = session.Receive(new BackupProgress(), CancellationToken.None);
        Assert(got is [{ Result: { Ok: true, Created: 2 } }] && File.Exists(Path.Combine(here, "Звіти", "звіт.xlsx")), "теку іншого ПК не отримано");
        Assert(session.Receive(new BackupProgress(), CancellationToken.None, scheduled: true).Count == 0, "за розкладом та сама версія не має отримуватись удруге");
        Assert(session.Local.LastRunUtc is null, "отримання не має підміняти на «Головній» підсумок бекапу");
        void Hold(string why)
        {
            var path = LocalState.ReceiveStatePath(repo.Config.RepoId, received);
            var st = Core.Receive.ReceiveState.Load(path);
            (st.Hold, st.LastOk, st.LastSummary) = (why, why.Length == 0, why.Length == 0 ? "нових 2, оновлено 0" : "зупинено: " + why);
            st.Save(path);
        }
        var single = Path.Combine(work, "кошторис.xlsx");
        File.WriteAllBytes(single, new byte[30_000]);
        session.UpdateSettings(s => s.Sources = [new() { Name = "Документи", Path = data }, new() { Name = "Проєкт", Path = work, Profile = SourceProfile.Code, ExtraExcludes = ["vendor/winapi*"] },
                     new() { Name = "кошторис", Path = single }]);
        session.Backup(new BackupProgress(), CancellationToken.None);

        // Друга версія з масовою зміною: на «Головній» — картка тривоги, у вікнах порівняння й пошуку — що показати.
        // Друга копія — в окремій тимчасовій теці: так через Session.Backup проходить і її оновлення.
        var mirrorDir = Path.Combine(Path.GetTempPath(), "skhovok-ui-mirror-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(Path.Combine(data, "Тека-1", "акт.txt"), "змінено після першого бекапу");
        File.WriteAllBytes(Path.Combine(data, "звіт.pdf"), new byte[200_001]);
        session.UpdateSettings(s2 =>
        {
            s2.Guard.MinFiles = 1;
            s2.Mirror = new() { Enabled = true, Path = mirrorDir };
        });
        session.Backup(new BackupProgress(), CancellationToken.None);
        File.WriteAllText(Path.Combine(outDir, "session.txt"),
            $"guard={session.LastGuard?.Suspicious} {session.LastGuard?.Summary}\nalert={session.ActiveGuard?.Summary}\n" +
            $"mirror={session.LastMirror}\nlastRun={session.Local.LastRunOk} {session.Local.LastRunSummary}\n" +
            $"mirrorFiles={Directory.EnumerateFiles(mirrorDir, "*", SearchOption.AllDirectories).Count()}\n");
        Assert(Throws(() => session.Prune(new BackupProgress(), CancellationToken.None)), "чистка під час тривоги має бути заборонена");
        var alert = session.ActiveGuard!;

        // Справжній цикл повідомлень, як у робочому запуску: кроки йдуть таймером, а не DoEvents.
        Theme.Apply(ThemeMode.Light);
        var shell = new Shell(session, new MainForm.View(PageId.Home, new Rectangle(-4000, -3000, Ui.Px(1060), Ui.Px(740)), false, null));
        MainForm Main() => (MainForm)shell.MainForm!;
        var steps = new Queue<Action>();
        void Wait(int n) { for (int i = 0; i < n; i++) steps.Enqueue(() => { }); }

        foreach (var (mode, dir) in new[] { (ThemeMode.Light, "світла"), (ThemeMode.Dark, "темна"), (ThemeMode.Amoled, "amoled") })
        {
            var to = Path.Combine(outDir, dir);
            Directory.CreateDirectory(to);
            void Shot(string name) => steps.Enqueue(() => Snap(Main(), Path.Combine(to, name + ".png")));

            steps.Enqueue(() =>
            {
                if (Theme.Mode == mode) return;
                var old = Main();
                var visible = false;
                old.FormClosed += (_, _) => visible = Main() != old && Main().Visible;
                old.SwitchTheme(mode);
                Assert(visible && old.IsDisposed, "під час зміни теми вікно зникало з екрана: " + mode);
            });
            Wait(2);
            steps.Enqueue(() =>
            {
                Assert(Theme.Mode == mode && Main().BackColor == Theme.Colors.Back, "тему не застосовано: " + mode);
                Render(new SetupForm(blank), Path.Combine(to, "0-майстер.png"));
                Render(new RecoveryCodeForm(code, Path.Combine(work, "сховище")), Path.Combine(to, "0-ключ.png"));
                Render(Dialog.Sample(), Path.Combine(to, "0-питання.png"));
                Render(new PasswordForm(_ => { }), Path.Combine(to, "0-пароль.png"));
            });
            // Головна в кожному стані, який бачить людина.
            steps.Enqueue(() => { session.Local.GuardAlerts[repo.Config.RepoId] = alert; session.Local.Save(); Main().Go(PageId.Home); Main().RefreshOverview(); });
            Shot("1-головна-тривога");
            steps.Enqueue(() => { session.AcknowledgeGuard(); Main().RefreshOverview(); });
            Shot("1-головна-крок-3");
            steps.Enqueue(() => Main().ShowState(StatusLevel.Good, "Усе гаразд", "Останній бекап — сьогодні о 21:04. Наступний — неділя, 27.12 о 21:00."));
            Shot("1-головна-гаразд");
            steps.Enqueue(() =>
            {
                var f = new Core.Update.OtaFile("Skhovok.exe", new string('0', 128), 54_523_914);
                Main().ShowUpdateOffer(new(new(2, "Skhovok", "0.6.1", [f]), [f], new Uri(AppInfo.Source + "/releases/tag/v0.6.1"), [], ""));
                Main().ShowState(StatusLevel.Warn, "Бекап зроблено, але 1 файл пропущено", "Решту збережено сьогодні о 21:04. Зазвичай такий файл саме тримала відкритим інша програма, і наступного разу він збережеться. Назва — в журналі.");
            });
            Shot("1-головна-оновлення");
            steps.Enqueue(() => { Main().ShowUpdateOffer(null); Main().RefreshOverview(); Main().Go(PageId.Files); });
            Shot("2-файли");
            steps.Enqueue(() => Main().ShowSourceDetails(true));
            Shot("2-файли-докладно");
            steps.Enqueue(() => { Main().ShowSourceDetails(false); Main().Go(PageId.Restore); });
            Wait(3);
            steps.Enqueue(() => Main().ExpandFirst());
            Wait(1);
            Shot("3-відновити");
            steps.Enqueue(() => Main().Go(PageId.Receive));
            Shot("3б-з-іншого-ПК");
            steps.Enqueue(() => { Hold("на комп'ютері НОУТБУК змінилося 1 840 з 2 012 файлів"); Main().Go(PageId.Receive); });
            Shot("3б-зупинено");
            steps.Enqueue(() => { Main().Go(PageId.Home); Main().RefreshOverview(); });
            Shot("1-головна-отримання-зупинено");
            steps.Enqueue(() =>
            {
                Hold("");
                var f = new ReceiveForm([new(other, "Робота", 2, 130_000, DateTime.UtcNow), new(other, "Фото", 14_210, 38_000_000_000, DateTime.UtcNow)], session.Settings.Receive.Items);
                f.Shown += (_, _) => f.CheckFirst();
                Render(f, Path.Combine(to, "3б-вибір-теки.png"));
            });
            foreach (var (page, name) in new[] { (PageId.Settings, "4-налаштування"), (PageId.About, "7-про-програму") })
            {
                steps.Enqueue(() => Main().Go(page));
                for (int part = 0; part < 4; part++)
                {
                    int y = part * Ui.Px(560);
                    if (part == 1) steps.Enqueue(() => { foreach (var x in Expanders(Main().PageControl(page))) x.Open = true; });
                    steps.Enqueue(() => ((ScrollableControl)Main().PageControl(page)).AutoScrollPosition = new Point(0, y));
                    Shot($"{name}-{part + 1}");
                }
            }
            steps.Enqueue(() =>
            {
                Main().Go(PageId.Hash);
                var hp = (HashPanel)Main().PageControl(PageId.Hash);
                hp.SetFile(Path.Combine(data, "звіт.pdf"));
                hp.SetExpected(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(data, "звіт.pdf")))));
                hp.Compute();
            });
            Wait(3);
            Shot("5-перевірка-файлу");
            steps.Enqueue(() => _ = ((HashPanel)Main().PageControl(PageId.Hash)).CompareWithBackup());
            Wait(3);
            Shot("5-звірка-з-бекапом");
            steps.Enqueue(() => Main().Go(PageId.Log));
            Shot("6-журнал");
            steps.Enqueue(() =>
            {
                var names = Snapshot.List(session.Repo);
                Render(new DiffForm(Snapshot.Load(session.Repo, names[^2]), Snapshot.Load(session.Repo, names[^1])), Path.Combine(to, "8-порівняння.png"));
                Render(new SearchForm(names.Select(n => Snapshot.Load(session.Repo, n)).ToList(), "акт"), Path.Combine(to, "8-пошук.png"));
            });
        }
        // Жива операція: хід, правка списку під час неї, «Зупинити» і справжній бекап з вікна.
        var gate = new ManualResetEventSlim();
        steps.Enqueue(() =>
        {
            Main().Go(PageId.Home);
            Main().RunOp("Бекап", (p, ct) =>
            {
                (p.Phase, p.CurrentFile) = ("Зберігаю файли", Path.Combine(data, "звіт.pdf"));
                (p.FilesTotal, p.FilesDone, p.BytesTotal, p.BytesDone, p.BytesNew, p.BytesUploaded) = (1200, 430, 9_000_000_000, 3_100_000_000, 800_000_000, 500_000_000);
                for (int i = 0; !gate.IsSet; i++) { Interlocked.Add(ref p.BytesDone, 2_000_000); ct.WaitHandle.WaitOne(50); }
                return "Проба завершена.";
            });
        });
        Wait(5);
        steps.Enqueue(() => Snap(Main(), Path.Combine(outDir, "9-хід-бекапу.png")));
        steps.Enqueue(() =>
        {
            Main().SetRow(0, false);
            Assert(Main().Busy && Main().ProgressShown && session.Settings.Sources[0].Enabled, "під час операції налаштування не мають мінятися");
            gate.Set();
        });
        Wait(2);
        steps.Enqueue(() =>
        {
            Assert(!Main().Busy && !Main().ProgressShown && Main().PhaseText == "Проба завершена.", "операція не завершилась як слід: " + Main().PhaseText);
            Assert(!session.Settings.Sources[0].Enabled, "правка, зроблена під час операції, загубилась");
            Main().SetRow(0, true);
            Assert(session.Settings.Sources[0].Enabled && !Main().Busy, "правка не збереглась одразу");
            Main().RunOp("Бекап", (_, ct) => { ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); return ""; });
        });
        Wait(1);
        steps.Enqueue(() => Main().ClickStop());
        Wait(2);
        int copies = 0;
        steps.Enqueue(() =>
        {
            Assert(Main().PhaseText == "Бекап: зупинено.", "«Зупинити» не спрацювало: " + Main().PhaseText);
            copies = Snapshot.List(session.Repo).Count;
            Main().StartBackup();
        });
        Wait(12);
        steps.Enqueue(() =>
        {
            Snap(Main(), Path.Combine(outDir, "9-бекап-готовий.png"));
            Assert(!Main().Busy && Main().PhaseText.StartsWith("Бекап готовий") && Snapshot.List(session.Repo).Count == copies + 1, "бекап з вікна: " + Main().PhaseText);
        });
        int left = -1;
        steps.Enqueue(() => { left = Application.OpenForms.Count; Main().Close(); });

        Exception? failed = null;
        var timer = new System.Windows.Forms.Timer { Interval = 300 };
        timer.Tick += (_, _) =>
        {
            if (steps.Count == 0) { timer.Stop(); return; }
            try { steps.Dequeue()(); }
            catch (Exception ex) { failed = ex; timer.Stop(); shell.ExitThread(); }
        };
        timer.Start();
        Application.Run(shell);
        try { Directory.Delete(work, true); } catch (IOException) { }
        try { Directory.Delete(mirrorDir, true); } catch (IOException) { }
        if (failed is not null) throw new InvalidOperationException("Рендер зупинився: " + failed.Message, failed);
        Assert(left == 1, $"після зміни тем лишилось відкритих вікон: {left}");
        return 0;
    }

    static IEnumerable<Expander> Expanders(Control c) =>
        c.Controls.Cast<Control>().SelectMany(x => x is Expander e ? [e] : Expanders(x)).ToList();

    static bool Throws(Action a)
    {
        try { a(); return false; }
        catch (InvalidOperationException) { return true; }
    }

    static void Assert(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException("Перевірка розмітки: " + what);
    }

    static void Render(Form f, string path)
    {
        using (f)
        {
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(-4000, -3000);
            f.Show();
            Application.DoEvents();
            Snap(f, path);
            f.Close();
        }
    }

    static void Snap(Form f, string path)
    {
        f.Refresh();
        using var bmp = new Bitmap(f.Width, f.Height);
        f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
}
