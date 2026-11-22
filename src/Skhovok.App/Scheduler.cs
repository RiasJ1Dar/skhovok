using System.Diagnostics;
using System.Security;
using System.Text;

namespace Skhovok.App;

/// <summary>
/// Щоденний бекап через Планувальник завдань Windows. Задача створюється від поточного користувача,
/// без прав адміністратора, і запускається лише коли він увійшов у систему (потрібно для ключа DPAPI).
/// «Запустити, щойно стане можливо» — якщо ПК був вимкнений у призначений час, бекап зробиться після ввімкнення.
/// </summary>
public static class Scheduler
{
    public const string TaskName = "Skhovok Daily Backup";

    public static void Enable(TimeOnly at)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Невідомий шлях до програми.");
        var user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var start = DateTime.Today.Add(at.ToTimeSpan()).ToString("yyyy-MM-ddTHH:mm:ss");
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Сховок: щоденний зашифрований бекап</Description></RegistrationInfo>
              <Triggers>
                <CalendarTrigger>
                  <StartBoundary>{start}</StartBoundary>
                  <Enabled>true</Enabled>
                  <ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>
                </CalendarTrigger>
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
                  <Arguments>backup --scheduled</Arguments>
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
