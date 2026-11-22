using System.Runtime.InteropServices;
using Skhovok.Core.Backup;

namespace Skhovok.App;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] is "backup" or "check")
            return RunCommand(args);
        if (args.Length > 0 && args[0] == "gdrive")
            return GDriveCommand.Run(args[1..]);
        if (args.Length > 0 && args[0] == "selftest")
            return SelfTestCommand.Run(args[1..]);
        if (args.Length > 0 && args[0] == "notify-test")
        {
            // Перевірити, що сповіщення Windows доходять (і не вимкнені для Сховка в налаштуваннях системи).
            Notifier.Show("Сховок: перевірка сповіщень", "Так виглядатиме сповіщення про збій бекапу за розкладом. Клік — відкрити Сховок.", error: false);
            return 0;
        }
        if (args.Length > 1 && args[0] == "hash" && args[1] != "--gui")
            return HashCommand.Run(args[1..]);

        ApplicationConfiguration.Initialize();
        if (args.Length > 0 && args[0] == "hash")
        {
            // Окреме вікно перевірки хешу: сховище і ключ не потрібні.
            Application.Run(new HashForm(args.Length > 2 ? args[2] : null));
            return 0;
        }
        if (args.Length == 2 && args[0] == "--render-ui")
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) => File.AppendAllText(Path.Combine(args[1], "error.txt"), "UI: " + e.Exception + Environment.NewLine);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => File.AppendAllText(Path.Combine(args[1], "error.txt"), "Domain: " + e.ExceptionObject + Environment.NewLine);
            try { return UiRender.Run(args[1]); }
            catch (Exception ex) { File.WriteAllText(Path.Combine(args[1], "error.txt"), ex.ToString()); return 3; }
        }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ShowFatal(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) Log.Write("Необроблена помилка: " + ex); };

        var local = LocalState.Load();
        Session? session = null;
        try { session = Session.TryResume(local); }
        catch (Exception ex) { Log.Write("Не вдалося відкрити сховище збереженим ключем: " + ex.Message); }

        if (session is null)
        {
            using var setup = new SetupForm(local);
            if (setup.ShowDialog() != DialogResult.OK || setup.Result is null) return 0;
            session = setup.Result;
        }
        using (session)
            Application.Run(new MainForm(session));
        return 0;
    }

    static void ShowFatal(Exception ex)
    {
        Log.Write("Помилка в інтерфейсі: " + ex);
        MessageBox.Show(ex.Message + "\n\nПодробиці — у журналі:\n" + Log.CurrentFile, "Сховок — помилка", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    /// <summary>
    /// Режим без вікна: <c>Skhovok.exe backup [--scheduled] [--if-due]</c>, <c>Skhovok.exe check [--full]</c>.
    /// Потрібен збережений на ПК ключ (галочка «пам'ятати ключ»). Результат — у журналі і коді виходу.
    /// <c>--if-due</c> — бекап лише якщо після призначеного моменту (напр. неділя 21:00) вдалого ще не було:
    /// так Планувальник може смикати програму щодня і при вході в Windows, а прострочений бекап доганяється.
    /// </summary>
    static int RunCommand(string[] args)
    {
        AttachConsole(-1);
        void Say(string s) { Console.WriteLine(s); }
        var local = LocalState.Load();
        var scheduled = args[0] == "backup" && args.Contains("--scheduled");
        var notify = scheduled && (LocalState.LoadSettings() ?? new()).Schedule.Notify;
        try
        {
            if (args[0] == "backup" && args.Contains("--if-due"))
            {
                var sched = (LocalState.LoadSettings() ?? new()).Schedule;
                var last = local.LastBackupOk()?.ToLocalTime();
                if (!sched.BackupDue(last, DateTime.Now))
                {
                    Say($"Бекап не прострочено: останній вдалий {last:dd.MM.yyyy HH:mm}, розклад — {sched.Describe()}.");
                    return 0;
                }
                Log.Write($"Бекап прострочено (останній вдалий: {(last is { } l ? l.ToString("dd.MM.yyyy HH:mm") : "не було")}; розклад — {sched.Describe()}) — запускаю.");
            }
            using var session = Session.TryResume(local)
                ?? throw new InvalidOperationException("Сховище не налаштоване або ключ не збережено на цьому ПК. Відкрийте Сховок і увійдіть з галочкою «Пам'ятати ключ».");
            var p = new BackupProgress();
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            var printer = new Thread(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    while (p.Log.TryDequeue(out var line)) Say(line);
                    Thread.Sleep(300);
                }
            }) { IsBackground = true };
            printer.Start();
            int code;
            if (args[0] == "backup")
            {
                var snap = session.Backup(p, cts.Token, scheduled);
                code = snap.IsComplete && session.Local.LastRunOk ? 0 : 1;
                Thread.Sleep(400);
                while (p.Log.TryDequeue(out var line)) Say(line);
                if (notify) Notifier.AfterScheduledBackup(session);
            }
            else
            {
                var r = session.Check(args.Contains("--full"), p, cts.Token);
                code = r.Ok ? 0 : 1;
            }
            Thread.Sleep(400);
            while (p.Log.TryDequeue(out var line)) Say(line);
            return code;
        }
        catch (Exception ex)
        {
            Log.Write($"{string.Join(' ', args)}: ПОМИЛКА — {ex}");
            Say("ПОМИЛКА: " + ex.Message);
            if (notify) Notifier.BackupFailed(local, ex.Message);
            return 2;
        }
    }
}
