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
        s.Sources = [new() { Name = "Документи", Path = data }, new() { Name = "Проєкт", Path = work, Profile = Core.Settings.SourceProfile.Code, ExtraExcludes = ["vendor/winapi*"] }];
        session.UpdateSettings(s);
        session.Backup(new BackupProgress(), CancellationToken.None);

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
        }
        steps.Enqueue(main.Close);
        var timer = new System.Windows.Forms.Timer { Interval = 400 };
        timer.Tick += (_, _) => { if (steps.Count > 0) steps.Dequeue()(); else timer.Stop(); };
        main.Shown += (_, _) => timer.Start();
        Application.Run(main);
        try { Directory.Delete(work, true); } catch (IOException) { }
        return 0;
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
