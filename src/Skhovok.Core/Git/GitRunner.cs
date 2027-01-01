using System.Diagnostics;
using System.Text;

namespace Skhovok.Core.Git;

/// <summary>git не запустився, завис або повернув помилку. <see cref="Exception.Message"/> — готове пояснення без адрес і токенів.</summary>
public sealed class GitException(string message) : Exception(message);

/// <summary>
/// Запуск git так, щоб він НІЧОГО не міняв у чужому проєкті, нічого не питав і не висів:
/// без запитів пароля, без fsmonitor і хуків, без довантаження об'єктів у неповних клонах (git сам пішов би за ними
/// в мережу на години), без запису оновленого індексу. Кожен виклик має межу часу.
/// </summary>
internal sealed class GitRunner(string dir, bool interactive = false)
{
    static readonly UTF8Encoding Utf8 = new(false);
    static readonly Lazy<string?> Exe = new(Find);

    public static bool Available => Exe.Value is not null;
    /// <summary>Змінні поверх звичайних: GIT_DIR і GIT_WORK_TREE під час збирання проєкту.</summary>
    public Dictionary<string, string> Env { get; } = [];

    static string? Find()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Path.IsPathFullyQualified(d) && File.Exists(Path.Combine(d, "git.exe"))) return Path.Combine(d, "git.exe");
        // Задача Планувальника чи вікно, відкрите до встановлення Git, можуть не мати його в PATH.
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            if (Path.Combine(Environment.GetFolderPath(root), "Git", "cmd", "git.exe") is var p && File.Exists(p)) return p;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd", "git.exe") is var u && File.Exists(u) ? u : null;
    }

    /// <summary>Текст відповіді. Ненульовий код — <see cref="GitException"/>.</summary>
    public string Text(string[] args, string? stdin = null, int seconds = 60, CancellationToken ct = default)
    {
        var (code, output, error) = Run(args, stdin, seconds, null, ct);
        return code == 0 ? output : throw new GitException($"git {args[0]}: {FirstLine(error, code)}");
    }

    /// <summary>null — git відповів «немає» (код 1 без пояснень); інші помилки — виняток.</summary>
    public string? TextOrNull(string[] args, CancellationToken ct = default)
    {
        var (code, output, error) = Run(args, null, 60, null, ct);
        return code == 0 ? output : code == 1 ? null : throw new GitException($"git {args[0]}: {FirstLine(error, code)}");
    }

    public string[] Lines(string[] args, string? stdin = null, int seconds = 60, CancellationToken ct = default) =>
        Text(args, stdin, seconds, ct).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Відповідь команд з «-z». Ім'я файлу, яке не читається як UTF-8, зіпсувало б шлях — краще відмовитися.</summary>
    public string[] Items(string[] args, string? stdin = null, int seconds = 300, CancellationToken ct = default)
    {
        var text = Text(args, stdin, seconds, ct);
        if (text.Contains('\uFFFD')) throw new GitException("у проєкті є імена файлів не в UTF-8");
        return text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    public void ToFile(string[] args, string stdin, string file, int seconds, CancellationToken ct)
    {
        var (code, _, error) = Run(args, stdin, seconds, file, ct);
        if (code != 0) throw new GitException($"git {args[0]}: {FirstLine(error, code)}");
    }

    public void FromFile(string[] args, string file, int seconds, CancellationToken ct)
    {
        using var fs = File.OpenRead(file);
        var (code, _, error) = Run(args, null, seconds, null, ct, fs);
        if (code != 0) throw new GitException($"git {args[0]}: {FirstLine(error, code)}");
    }

    public (int Code, string Output, string Error) Run(string[] args, string? stdin, int seconds, string? outFile, CancellationToken ct, Stream? input = null)
    {
        var psi = new ProcessStartInfo(Exe.Value ?? throw new GitException("Git не встановлено на цьому ПК"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8,
        };
        // Змінні GIT_* від того, хто нас запустив (хук, агент), показали б git на чужий репозиторій.
        foreach (var k in psi.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToList()) psi.Environment.Remove(k);
        psi.Environment.Remove("SSH_ASKPASS");
        psi.Environment["LC_ALL"] = "C";
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        psi.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        psi.Environment["GIT_NO_LAZY_FETCH"] = "1";
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (!interactive)
        {
            psi.Environment["GCM_INTERACTIVE"] = "never";
            psi.Environment["GIT_SSH_COMMAND"] = "ssh -oBatchMode=yes -oConnectTimeout=15";
        }
        foreach (var (k, v) in Env) psi.Environment[k] = v;
        foreach (var a in (string[])["-c", "core.fsmonitor=false", "-c", "core.untrackedCache=false", "-c", "core.longpaths=true", "-c", "core.hooksPath=NUL",
                                     "-c", "core.askPass=", "-c", "gc.auto=0", "-c", "maintenance.auto=false", "-c", "advice.detachedHead=false"])
            psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new GitException("Windows не запустив git");
        // Власні потоки, а не async: у MCP-сервері потоки пулу зайняті, і кожен виклик git чекав би на вільний секундами.
        string output = "", error = "";
        Exception? broken = null;
        var readers = new List<Thread>
        {
            Work(() =>
            {
                if (outFile is null) { output = p.StandardOutput.ReadToEnd(); return; }
                using var fs = new FileStream(outFile, FileMode.Create, FileAccess.Write, FileShare.Read);
                p.StandardOutput.BaseStream.CopyTo(fs, 1 << 20);
            }),
            Work(() => error = p.StandardError.ReadToEnd()),
        };
        var writer = Work(() =>
        {
            try
            {
                if (input is not null) input.CopyTo(p.StandardInput.BaseStream, 1 << 20);
                else if (stdin is not null) p.StandardInput.BaseStream.Write(Utf8.GetBytes(stdin));
                p.StandardInput.Close();
            }
            catch (IOException) { /* git завершився, не дочитавши: причину скаже його код і stderr */ }
        });
        Thread Work(Action a)
        {
            var thread = new Thread(() => { try { a(); } catch (Exception ex) { broken ??= ex; } }) { IsBackground = true, Name = "git" };
            thread.Start();
            return thread;
        }

        bool late = false;
        var clock = Stopwatch.StartNew();
        bool Waiting() => !p.WaitForExit(50) || readers.Exists(r => !r.Join(50)) || !writer.Join(50);
        while (Waiting())
        {
            late = clock.Elapsed.TotalSeconds >= seconds;
            if (!ct.IsCancellationRequested && !late && broken is null) continue;
            try { p.Kill(entireProcessTree: true); p.WaitForExit(5000); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* уже завершився сам */ }
            foreach (var r in readers.Append(writer)) r.Join(2000); // не лишати відкритим файл, у який писали
            break;
        }
        ct.ThrowIfCancellationRequested();
        if (broken is not null) throw new GitException($"git {args[0]}: {broken.Message}");
        if (late) throw new GitException($"git {args[0]} не відповів за {seconds} с");
        return (p.ExitCode, output, error);
    }

    /// <summary>Перший змістовний рядок помилки; адреси без логіна й токена — це йде в журнал.</summary>
    static string FirstLine(string error, int code)
    {
        var lines = error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var line = lines.FirstOrDefault(l => l.StartsWith("fatal:") || l.StartsWith("error:") || l.StartsWith("remote:")) ?? lines.LastOrDefault();
        return line is null ? $"код {code}" : GitHubUrl.HideSecrets(line);
    }
}
