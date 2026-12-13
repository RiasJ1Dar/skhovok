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
    public const string TaskName = "Skhovok Daily Backup"; // ім'я не міняти: за ним задачу прибирає інсталятор

    public static void Enable(TimeOnly at)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Невідомий шлях до програми.");
        var user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var start = DateTime.Today.Add(at.ToTimeSpan()).ToString("yyyy-MM-ddTHH:mm:ss");
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Сховок: зашифрований бекап за розкладом; прострочений доганяється при першій можливості</Description></RegistrationInfo>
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
                  <Delay>PT5M</Delay>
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
                  <Arguments>backup --scheduled --if-due</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
        var tmp = Path.Combine(Path.GetTempPath(), "skhovok-task.xml");
        File.WriteAllText(tmp, xml, Encoding.Unicode);
        try { Run("/Create", "/TN", TaskName, "/XML", tmp, "/F"); }
        finally { File.Delete(tmp); }
    }

    public static void Disable()
    {
        if (IsEnabled()) Run("/Delete", "/TN", TaskName, "/F");
    }

    public static bool IsEnabled() => TryRun(out _, "/Query", "/TN", TaskName);

    /// <summary>
    /// Задачу треба перестворити: її зробила стара версія (без <c>--if-due</c>) або вона вказує на інший exe
    /// (програму перенесено, напр. з AppData у Program Files).
    /// </summary>
    public static bool IsOutdated() => TryRun(out var xml, "/Query", "/TN", TaskName, "/XML") &&
        (!xml.Contains("--if-due", StringComparison.Ordinal) ||
         Environment.ProcessPath is { } exe && !xml.Contains($"<Command>{SecurityElement.Escape(exe)}</Command>", StringComparison.OrdinalIgnoreCase));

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
        if (Environment.GetEnvironmentVariable("SKHOVOK_HOME") is { Length: > 0 }) return 0;
        try
        {
            if (LocalState.LoadSettings() is { } s && Repair(s.Schedule) is { } done) Log.Write("Після встановлення: " + done);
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
