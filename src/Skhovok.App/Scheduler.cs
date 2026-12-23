using System.Diagnostics;
using System.Security;
using System.Text;
using Skhovok.Core.Settings;

namespace Skhovok.App;

/// <summary>
/// Бекап через Планувальник завдань Windows. Задача створюється від поточного користувача,
/// без прав адміністратора, і запускається лише коли він увійшов у систему (потрібно для ключа DPAPI).
/// <para>
/// Самі дні (щодня чи раз на тиждень) вирішує програма: задача смикає <c>backup --scheduled --if-due</c>
/// щодня у вказаний час, далі кожні 2 години і через 5 хв після входу в Windows, а бекап робиться,
/// лише якщо після призначеного моменту вдалого ще не було. Тож пропущений (ПК вимкнений, немає мережі,
/// збій) доганяється при першій же можливості, а зайві запуски закінчуються за мить, без мережі.
/// </para>
/// </summary>
public static class Scheduler
{
    // Імен не міняти: за ними задачі прибирає інсталятор.
    public const string TaskName = "Skhovok Daily Backup";
    /// <summary>Отримання тек з інших ПК. Окрема задача: працює і там, де власний бекап вимкнено.</summary>
    public const string ReceiveTaskName = "Skhovok Receive";
    const string BackupArgs = "backup --scheduled --if-due", ReceiveArgs = "receive --scheduled --if-due";

    /// <summary>Режим перевірок (SKHOVOK_HOME): задачі в Windows — справжні, людини, тому їх не міняємо.</summary>
    static bool Isolated => Environment.GetEnvironmentVariable("SKHOVOK_HOME") is { Length: > 0 };

    public static void Enable(TimeOnly at) =>
        Create(TaskName, "Сховок: зашифрований бекап за розкладом; прострочений доганяється при першій можливості", at, "PT5M", BackupArgs);

    // Бекап починається о рівній годині чи о пів — отримання зсунуто, щоб не чекали одне на одного.
    static void EnableReceive() =>
        Create(ReceiveTaskName, "Сховок: забрати нове з тек інших ваших комп'ютерів", new TimeOnly(0, 20), "PT12M", ReceiveArgs);

    /// <summary>Задача отримання є тоді й лише тоді, коли є що отримувати автоматично. Повертає, що змінено (null — нічого).</summary>
    public static string? SyncReceive(ReceiveSetting r)
    {
        if (Isolated) return null;
        bool exists = TryRun(out var xml, "/Query", "/TN", ReceiveTaskName, "/XML");
        if (!r.Automatic)
        {
            if (!exists) return null;
            Run("/Delete", "/TN", ReceiveTaskName, "/F");
            return "Автоматичне отримання тек вимкнено.";
        }
        if (exists && IsCurrent(xml, ReceiveArgs)) return null;
        EnableReceive();
        return "Задачу отримання тек створено.";
    }

    static void Create(string name, string about, TimeOnly at, string logonDelay, string arguments)
    {
        if (Isolated) { Log.Write($"Режим перевірок: задачу Windows «{name}» не змінено."); return; }
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Невідомий шлях до програми.");
        var user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var start = DateTime.Today.Add(at.ToTimeSpan()).ToString("yyyy-MM-ddTHH:mm:ss");
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>{SecurityElement.Escape(about)}</Description></RegistrationInfo>
              <Triggers>
                <CalendarTrigger>
                  <StartBoundary>{start}</StartBoundary>
                  <Enabled>true</Enabled>
                  <Repetition><Interval>PT2H</Interval><Duration>P1D</Duration><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
                  <ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>
                </CalendarTrigger>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <Delay>{logonDelay}</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <ExecutionTimeLimit>PT12H</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(exe)}</Command>
                  <Arguments>{arguments}</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
        var tmp = Path.Combine(Path.GetTempPath(), $"skhovok-task-{Environment.ProcessId}.xml");
        File.WriteAllText(tmp, xml, Encoding.Unicode);
        try { Run("/Create", "/TN", name, "/XML", tmp, "/F"); }
        finally { File.Delete(tmp); }
    }

    public static void Disable()
    {
        if (!Isolated && IsEnabled()) Run("/Delete", "/TN", TaskName, "/F");
    }

    public static bool IsEnabled() => TryRun(out _, "/Query", "/TN", TaskName);

    /// <summary>
    /// Задачу треба перестворити: її зробила стара версія (без <c>--if-due</c>) або вона вказує на інший exe
    /// (програму перенесено, напр. з AppData у Program Files).
    /// </summary>
    public static bool IsOutdated() => TryRun(out var xml, "/Query", "/TN", TaskName, "/XML") && !IsCurrent(xml, BackupArgs);

    static bool IsCurrent(string xml, string arguments) => xml.Contains(arguments, StringComparison.Ordinal) &&
        (Environment.ProcessPath is not { } exe || xml.Contains($"<Command>{SecurityElement.Escape(exe)}</Command>", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Розклад увімкнено в налаштуваннях, а задачі немає чи вона застаріла — створити заново на цей exe.
    /// Повертає, що зроблено (null — нічого не треба). Інсталятор кличе це після встановлення від імені користувача.
    /// </summary>
    public static string? Repair(ScheduleSetting s)
    {
        bool exists = IsEnabled();
        if (exists ? !IsOutdated() : !s.Enabled) return null;
        Enable(s.At);
        return exists ? "Задачу розкладу оновлено (новий шлях програми чи формат)." : "Задачу розкладу відновлено за налаштуваннями.";
    }

    /// <summary><c>Skhovok.exe schedule --repair</c>: 0 — гаразд (зроблено або не треба), 1 — не вдалося (у журналі).</summary>
    public static int RepairFromSettings()
    {
        if (Isolated) return 0;
        try
        {
            if (LocalState.LoadSettings() is not { } s) return 0;
            if (Repair(s.Schedule) is { } done) Log.Write("Після встановлення: " + done);
            if (SyncReceive(s.Receive) is { } got) Log.Write("Після встановлення: " + got);
            return 0;
        }
        catch (InvalidOperationException ex)
        {
            Log.Write("Після встановлення не вдалося відновити задачу розкладу: " + ex.Message);
            return 1;
        }
    }

    public static string Describe()
    {
        if (!TryRun(out var output, "/Query", "/TN", TaskName, "/V", "/FO", "LIST")) return "Розклад вимкнено.";
        string? Field(string prefix) => output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?[(prefix.Length)..].Trim();
        return $"Розклад увімкнено. Наступний запуск: {Field("Next Run Time:") ?? Field("Час наступного запуску:") ?? "?"}; останній: {Field("Last Run Time:") ?? Field("Час останнього запуску:") ?? "?"}.";
    }

    static void Run(params string[] args)
    {
        if (!TryRun(out var output, args)) throw new InvalidOperationException("schtasks: " + output.Trim());
    }

    static bool TryRun(out string output, params string[] args)
    {
        var psi = new ProcessStartInfo("schtasks.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0;
    }
}
