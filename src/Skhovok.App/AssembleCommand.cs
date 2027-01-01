using System.Text;
using Skhovok.Core.Git;

namespace Skhovok.App;

/// <summary>
/// <c>Skhovok.exe assemble &lt;тека&gt;</c> — зібрати з GitHub проєкти, збережені лише посиланням, в уже відновленій теці
/// (у самій теці проєкту чи в будь-якій вище). Сховище для цього не потрібне.
/// </summary>
internal static class AssembleCommand
{
    public static int Run(string[] args)
    {
        try
        {
            if (args.Length != 1) throw new ArgumentException("Використання: Skhovok.exe assemble <відновлена тека>");
            var r = All(args[0], interactive: true, Console.WriteLine, CancellationToken.None);
            return r.Failed == 0 ? 0 : 1;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Console.WriteLine("ПОМИЛКА: " + ex.Message);
            return 2;
        }
    }

    /// <summary>Зібрати все, що знайдеться під текою. Один невдалий проєкт не зупиняє решту.</summary>
    public static (int Done, int Failed, string Text) All(string root, bool interactive, Action<string> say, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException($"Потрібен повний шлях до теки, а не «{root}».");
        if (!Directory.Exists(root)) throw new ArgumentException($"Теки {root} немає.");
        var found = GitAssembler.Find(Path.GetFullPath(root));
        if (found.Count == 0) throw new ArgumentException($"У {root} немає проєктів, збережених посиланням на GitHub (теки {GitLink.Folder}).");
        var text = new StringBuilder();
        int done = 0, failed = 0;
        void Line(string s) { text.AppendLine(s); say(s); }
        foreach (var dir in found)
        {
            ct.ThrowIfCancellationRequested();
            say($"Збираю {dir}…");
            var r = GitAssembler.Assemble(dir, interactive, ct: ct);
            if (r.Error is null) done++; else failed++;
            Line(r.Error is null ? $"Зібрано: {r.Title} — {r.Dir}" : $"НЕ ЗІБРАНО: {r.Dir}: {r.Error}. Відновлені файли й тека {GitLink.Folder} на місці, можна повторити.");
            foreach (var n in r.Notes) Line("   • " + n);
            Log.Write(r.Error is null ? $"Проєкт зібрано з GitHub: {r.Dir} ({r.Title})" : $"Проєкт не зібрано: {r.Dir}: {r.Error}");
        }
        return (done, failed, text.ToString().TrimEnd());
    }
}
