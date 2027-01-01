using System.Runtime.InteropServices;
using Skhovok.Core.Backup;

namespace Skhovok.App;

static class Program
{
    [STAThread]
    static int Main(string[] args) => PackageEscape.Leave(Start(PackageEscape.Enter(args)));

    static int Start(string[] args)
    {
        // Пробний запуск нової версії після підміни в Program Files: без вікна, без сховища — лише «я стартую».
        if (args.Length == 1 && args[0] == "--self-check")
        {
            AttachConsole(-1);
            Console.WriteLine(AppInfo.Version);
            return 0;
        }
        // MCP-сервер для агентів: stdio, жодного виводу в консоль поза протоколом.
        if (args.Length == 1 && args[0] == "mcp")
            return PackageEscape.Run(args) ?? McpCommand.Run();
        // Підміна файлів у Program Files — процесом з правами адміністратора (UAC), див. UpdateFlow.
        if (args.Length == 3 && args[0] == "update" && args[1] == "--apply-elevated")
            return UpdateFlow.ApplyElevated(args[2]);
        // Інсталятор після встановлення: задача розкладу — на новий шлях програми (стару міг прибрати старий деінсталятор).
        if (args.Length == 2 && args[0] == "schedule" && args[1] == "--repair")
            return Scheduler.RepairFromSettings();
        // Запущено старою версією після підміни файлів: підтвердити, що нова версія працює, і далі — як звичайно.
        if (args.Length >= 2 && args[0] == "--after-update")
        {
            UpdateFlow.SignalStarted(args[1]);
            args = args[2..];
        }
        // Запущено з чужого застосунку-пакета (термінал чи агент у Claude): стан тут приватний, тож працюємо зовні.
        if (args.Length > 0 && args[0] is "backup" or "check" or "restore" or "receive" or "gdrive" or "update")
        {
            if (PackageEscape.Host is not null) AttachConsole(-1);
            if (PackageEscape.Run(args) is { } code) return code;
            if (PackageEscape.Warning is { } warning)
            {
                Console.Error.WriteLine(warning);
                // Бекап і отримання пішли б за чужим списком, а вхід у Google й оновлення лягли б у копію.
                if (args[0] is not ("check" or "restore")) return 2;
            }
        }
        if (args.Length > 0 && args[0] == "update")
        {
            AttachConsole(-1);
            UpdateFlow.AfterStart();
            return UpdateCommand.Run(args[1..]);
        }
        if (args.Length > 0 && args[0] is "backup" or "check" or "restore" or "receive")
            return RunCommand(args);
        if (args.Length > 0 && args[0] == "assemble")
        {
            AttachConsole(-1);
            return AssembleCommand.Run(args[1..]);
        }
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

        if (args.Length == 0 && PackageEscape.RunWindow(args)) return 0;
        ApplicationConfiguration.Initialize();
        if (args.Length == 0 && PackageEscape.Warning is { } inside)
            MessageBox.Show(inside + "\n\nВідкрийте Сховок з меню «Пуск».", "Сховок", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        if (args.Length == 0) PackageEscape.AdoptPrivateCopies(); // до читання налаштувань
        Theme.Apply((LocalState.LoadSettings() ?? new()).Appearance.Theme); // до першого вікна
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
        {
            if (session.Settings.Appearance.Theme != Theme.Mode) Theme.Apply(session.Settings.Appearance.Theme); // щойно під'єднано сховище зі своїми налаштуваннями
            Application.Run(new Shell(session));
        }
        return 0;
    }

    static void ShowFatal(Exception ex)
    {
        Log.Write("Помилка в інтерфейсі: " + ex);
        MessageBox.Show(ex.Message + "\n\nПодробиці — у журналі:\n" + Log.CurrentFile, "Сховок — помилка", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    /// <summary>
    /// Режим без вікна: <c>Skhovok.exe backup [--scheduled] [--if-due]</c>, <c>Skhovok.exe check [--full]</c>,
    /// <c>Skhovok.exe receive [--scheduled] [--if-due]</c> — забрати нове з тек інших ПК.
    /// Потрібен збережений на ПК ключ (галочка «Не питати пароль на цьому комп'ютері»). Результат — у журналі і коді виходу.
    /// <c>--if-due</c> — бекап лише якщо після призначеного моменту (напр. неділя 21:00) вдалого ще не було:
    /// так Планувальник може смикати програму щодня і при вході в Windows, а прострочений бекап доганяється.
    /// </summary>
    static int RunCommand(string[] args)
    {
        AttachConsole(-1);
        void Say(string s) { Console.WriteLine(s); }
        var local = LocalState.Load();
        var scheduled = args[0] is "backup" or "receive" && args.Contains("--scheduled");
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
            if (args[0] == "receive" && args.Contains("--if-due") && !(LocalState.LoadSettings() ?? new()).Receive.Due(local.LastReceive(), DateTime.UtcNow))
            {
                Say($"Отримувати ще не час (востаннє — {local.LastReceive()?.ToLocalTime():dd.MM.yyyy HH:mm}).");
                return 0;
            }
            var adopted = args[0] == "backup" ? PackageEscape.AdoptPrivateCopies() : null; // до читання налаштувань сесією
            using var session = Session.TryResume(local)
                ?? throw new InvalidOperationException("Сховище не налаштоване або ключ не збережено на цьому ПК. Відкрийте Сховок і увійдіть з галочкою «Не питати пароль на цьому комп'ютері».");
            if (adopted is not null) Say(adopted);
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
            else if (args[0] == "receive")
            {
                var got = session.Receive(p, cts.Token, scheduled);
                foreach (var o in got)
                    Say(o.Result is { } r
                        ? $"«{o.Item.Source}» → {o.Item.Path}: нових {r.Created:N0}, оновлено {r.Updated:N0}, поруч {r.Beside:N0}, без змін {r.Same:N0}, помилок {r.Errors.Count}" + (r.Hold is null ? "" : "; ЗУПИНЕНО: " + r.Hold)
                        : $"«{o.Item.Source}» → {o.Item.Path}: НЕ ВДАЛОСЯ: {o.Problem}");
                if (got.Count == 0) Say("Нового немає.");
                code = got.All(o => o.Result is { Ok: true }) ? 0 : 1;
                if (notify) Notifier.AfterScheduledReceive(session, got);
            }
            else if (args[0] == "restore")
            {
                // restore <порожня тека> [--filter частина/шляху] — остання версія; кожен файл звіряється Купиною-512.
                // Лише в порожню або нову теку: так команда фізично не може перезаписати оригінали.
                var to = args.Length > 1 && !args[1].StartsWith("--") ? Path.GetFullPath(args[1])
                    : throw new ArgumentException("Використання: Skhovok.exe restore <порожня тека> [--filter частина/шляху] [--version початок-імені]");
                if (Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any())
                    throw new InvalidOperationException($"Тека {to} не порожня — відновлюю лише в порожню або нову теку.");
                var fi = Array.IndexOf(args, "--filter");
                var filter = fi > 0 && fi + 1 < args.Length ? args[fi + 1] : "";
                var vi = Array.IndexOf(args, "--version");
                var names = Core.Repo.Snapshot.List(session.Repo);
                var last = vi > 0 && vi + 1 < args.Length
                    ? names.SingleOrDefault(n => n.StartsWith(args[vi + 1], StringComparison.OrdinalIgnoreCase))
                      ?? throw new ArgumentException($"Немає (або кілька) версій, що починаються з «{args[vi + 1]}».")
                    : Core.Repo.Origins.LatestOf(session.Repo, Core.Repo.Origin.Here) ?? names.LastOrDefault() ?? throw new InvalidOperationException("У сховищі ще немає версій.");
                var snap = Core.Repo.Snapshot.Load(session.Repo, last);
                var r = session.Restore(snap, to, filter, Core.Restore.ExistingFileMode.Skip, p, cts.Token);
                Say($"Відновлено з версії {snap.TimeUtc.ToLocalTime():dd.MM.yyyy HH:mm} у {to}: файлів {r.Files:N0}, {Format.Bytes(r.Bytes)}, помилок {r.Errors.Count}.");
                foreach (var e in r.Errors) Say($"ПОМИЛКА: {e.Path}: {e.Message}");
                if (Core.Git.GitAssembler.Find(to) is { Count: > 0 } links)
                    Say($"Проєктів, збережених посиланням на GitHub: {links.Count}. Зібрати їх: Skhovok.exe assemble \"{to}\"");
                code = r.Ok ? 0 : 1;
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
        catch (BusyException ex) when (scheduled)
        {
            Log.Write($"{string.Join(' ', args)}: відкладено — {ex.Message}");
            Say(ex.Message);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write($"{string.Join(' ', args)}: ПОМИЛКА — {ex}");
            Say("ПОМИЛКА: " + ex.Message);
            if (notify && args[0] == "backup") Notifier.BackupFailed(local, ex.Message);
            return 2;
        }
    }
}
