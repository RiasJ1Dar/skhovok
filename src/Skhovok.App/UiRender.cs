using Skhovok.Core.Backup;
using Skhovok.Core.Repo;
using Skhovok.Core.Storage;

namespace Skhovok.App;

/// <summary>
/// Діагностика розмітки: малює вікна в PNG без участі людини. Працює ЛИШЕ з SKHOVOK_HOME
/// (ізольований стан) і тимчасовим сховищем — справжні налаштування і дані не зачіпаються.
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
        var work = Path.Combine(Path.GetTempPath(), "skhovok-ui-" + Guid.NewGuid().ToString("N")[..8]);
        var data = Path.Combine(work, "Документи");
        Directory.CreateDirectory(Path.Combine(data, "Тека-1"));
        File.WriteAllText(Path.Combine(data, "Тека-1", "акт.txt"), "тест");
        File.WriteAllBytes(Path.Combine(data, "звіт.pdf"), new byte[200_000]);

        var (repo, code) = Repository.Create(new FolderStorage(Path.Combine(work, "сховище")), "тестовий пароль для розмітки");
        Render(new SetupForm(LocalState.Load()), Path.Combine(outDir, "0-setup.png"));
        Render(new RecoveryCodeForm(code, Path.Combine(work, "сховище")), Path.Combine(outDir, "1-recovery.png"));

        using var session = Session.Start(LocalState.Load(), repo, rememberKey: false);
        var s = session.Settings.Clone();
        var single = Path.Combine(work, "кошторис.xlsx");
        File.WriteAllBytes(single, new byte[30_000]);
        s.Sources = [new() { Name = "Документи", Path = data }, new() { Name = "Проєкт", Path = work, Profile = Core.Settings.SourceProfile.Code, ExtraExcludes = ["vendor/winapi*"] },
                     new() { Name = "кошторис", Path = single }];
        session.UpdateSettings(s);
        session.Backup(new BackupProgress(), CancellationToken.None);

        // Друга версія з масовою зміною: на «Огляді» — картка тривоги, у вікнах порівняння й пошуку — що показати.
        // Друга копія — в окремій тимчасовій теці: так через Session.Backup проходить і її оновлення.
        var mirrorDir = Path.Combine(Path.GetTempPath(), "skhovok-ui-mirror-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(Path.Combine(data, "Тека-1", "акт.txt"), "змінено після першого бекапу");
        File.WriteAllBytes(Path.Combine(data, "звіт.pdf"), new byte[200_001]);
        var s2 = session.Settings.Clone();
        s2.Guard.MinFiles = 1;
        s2.Mirror = new() { Enabled = true, Path = mirrorDir };
        session.UpdateSettings(s2);
        session.Backup(new BackupProgress(), CancellationToken.None);
        File.WriteAllText(Path.Combine(outDir, "session.txt"),
            $"guard={session.LastGuard?.Suspicious} {session.LastGuard?.Summary}\nalert={session.ActiveGuard?.Summary}\n" +
            $"mirror={session.LastMirror}\nlastRun={session.Local.LastRunOk} {session.Local.LastRunSummary}\n" +
            $"mirrorFiles={Directory.EnumerateFiles(mirrorDir, "*", SearchOption.AllDirectories).Count()}\n");
        Assert(Throws(() => session.Prune(new BackupProgress(), CancellationToken.None)), "чистка під час тривоги має бути заборонена");

        // Справжній цикл повідомлень, як у робочому запуску: кроки йдуть таймером, а не DoEvents.
        var main = new MainForm(session);
        var tabs = main.Controls.OfType<TabControl>().Single();
        var steps = new Queue<Action>();
        for (int i = 0; i < tabs.TabCount; i++)
        {
            int idx = i;
            steps.Enqueue(() => tabs.SelectedIndex = idx);
            if (tabs.TabPages[idx].Text == "Версії")
            {
                ListView List() => tabs.TabPages[idx].Controls.OfType<SplitContainer>().Single().Panel1.Controls.OfType<ListView>().Single();
                TreeView Tree() => tabs.TabPages[idx].Controls.OfType<SplitContainer>().Single().Panel2.Controls.OfType<TreeView>().Single();
                steps.Enqueue(() => { if (List().Items.Count > 0) List().Items[0].Selected = true; });
                steps.Enqueue(() => { });
                steps.Enqueue(() => { if (Tree().Nodes.Count > 0) Tree().Nodes[0].Expand(); });
            }
            if (tabs.TabPages[idx].Text == "Перевірка хешу")
            {
                var hp = tabs.TabPages[idx].Controls.OfType<HashPanel>().Single();
                var pdf = Path.Combine(data, "звіт.pdf");
                steps.Enqueue(() => { hp.SetFile(pdf); _ = hp.CompareWithBackup(); });
                steps.Enqueue(() => { });
                steps.Enqueue(() => { });
                steps.Enqueue(() => Snap(main, Path.Combine(outDir, $"{idx + 2}-хеш-звірка-з-бекапом.png")));
                steps.Enqueue(() => { hp.SetExpected(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(pdf)))); hp.Compute(); });
                steps.Enqueue(() => { });
                steps.Enqueue(() => { });
            }
            steps.Enqueue(() => Snap(main, Path.Combine(outDir, $"{idx + 2}-{tabs.TabPages[idx].Text}.png")));
            if (tabs.TabPages[idx].Text is "Обслуговування" or "Про програму")
            {
                steps.Enqueue(() => tabs.TabPages[idx].AutoScrollPosition = new Point(0, 10_000));
                steps.Enqueue(() => Snap(main, Path.Combine(outDir, $"{idx + 2}-{tabs.TabPages[idx].Text}-низ.png")));
            }
        }
        steps.Enqueue(() =>
        {
            var names = Snapshot.List(session.Repo);
            Render(new DiffForm(Snapshot.Load(session.Repo, names[^2]), Snapshot.Load(session.Repo, names[^1])), Path.Combine(outDir, "9-порівняння.png"));
            Render(new SearchForm(names.Select(n => Snapshot.Load(session.Repo, n)).ToList(), "акт"), Path.Combine(outDir, "9-пошук.png"));
        });
        steps.Enqueue(() => { session.AcknowledgeGuard(); main.RefreshOverview(); tabs.SelectedIndex = 0; });
        steps.Enqueue(() => { });
        steps.Enqueue(() => Snap(main, Path.Combine(outDir, "9-огляд-після-зняття-тривоги.png")));
        // Пропозиція оновлення — без мережі: штучна, лише щоб побачити банер.
        steps.Enqueue(() =>
        {
            var f = new Core.Update.OtaFile("Skhovok.exe", new string('0', 128), 54_523_914);
            main.ShowUpdateOffer(new(new(2, "Skhovok", "0.6.1", [f]), [f], new Uri(AppInfo.Source + "/releases/tag/v0.6.1"), [], ""));
        });
        steps.Enqueue(() => { });
        steps.Enqueue(() => Snap(main, Path.Combine(outDir, "10-огляд-оновлення.png")));
        steps.Enqueue(main.Close);
        var timer = new System.Windows.Forms.Timer { Interval = 400 };
        timer.Tick += (_, _) => { if (steps.Count > 0) steps.Dequeue()(); else timer.Stop(); };
        main.Shown += (_, _) => timer.Start();
        Application.Run(main);
        try { Directory.Delete(work, true); } catch (IOException) { }
        try { Directory.Delete(mirrorDir, true); } catch (IOException) { }
        return 0;
    }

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
        f.StartPosition = FormStartPosition.Manual;
        f.Location = new Point(-3000, -3000);
        f.Show();
        Application.DoEvents();
        Snap(f, path);
        f.Close();
    }

    static void Snap(Form f, string path)
    {
        using var bmp = new Bitmap(f.Width, f.Height);
        f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
}
