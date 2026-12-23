using System.Diagnostics;

namespace Skhovok.App;

/// <summary>
/// Сповіщення Windows для бекапу за розкладом: він іде без вікна, і без сповіщення про збій
/// людина дізналась би лише відкривши програму. Клік по сповіщенню відкриває Сховок.
/// </summary>
internal static class Notifier
{
    public static void Show(string title, string text, bool error)
    {
        try
        {
            using var icon = new NotifyIcon { Icon = AppIcon.Get(), Text = "Сховок", Visible = true };
            bool done = false, clicked = false;
            icon.BalloonTipClicked += (_, _) => { clicked = true; done = true; };
            icon.BalloonTipClosed += (_, _) => done = true;
            // Windows обрізає довгий текст сповіщення.
            icon.ShowBalloonTip(30_000, title, text.Length > 250 ? text[..247] + "…" : text, error ? ToolTipIcon.Error : ToolTipIcon.Warning);
            var sw = Stopwatch.StartNew();
            while (!done && sw.Elapsed < TimeSpan.FromSeconds(45)) { Application.DoEvents(); Thread.Sleep(100); }
            icon.Visible = false;
            if (clicked && Environment.ProcessPath is { } exe) Process.Start(exe);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            Log.Write("Сповіщення не показано: " + ex.Message);
        }
    }

    /// <summary>Не частіше ніж раз на <paramref name="every"/> для того самого виду: збій без мережі не сипатиме сповіщеннями кожні 2 години.</summary>
    public static void ShowLimited(LocalState local, string kind, TimeSpan every, string title, string text, bool error)
    {
        if (local.LastNotifyUtc.TryGetValue(kind, out var t) && DateTime.UtcNow - t < every)
        {
            Log.Write($"Сповіщення «{title}» пропущено: таке вже показано {t.ToLocalTime():dd.MM HH:mm}.");
            return;
        }
        local.LastNotifyUtc[kind] = DateTime.UtcNow;
        local.Save();
        Log.Write($"Сповіщення: {title} — {text}");
        Show(title, text, error);
    }

    /// <summary>Що сказати після бекапу за розкладом (нічого — якщо все гаразд).</summary>
    public static void AfterScheduledBackup(Session s)
    {
        if (s.LastGuard is { Suspicious: true } g)
        {
            Log.Write("Сповіщення: підозра на шифрувальник.");
            Show("Сховок: підозріло багато змін у файлах",
                $"{Cap(g.Summary)}. Можлива робота вірусу-шифрувальника. Старі версії збережено — відкрийте Сховок і перевірте.", error: true);
        }
        else if (s.ActiveGuard is { } a)
            ShowLimited(s.Local, "guard-reminder", TimeSpan.FromDays(3), "Сховок: підозру не перевірено",
                $"Чистку старих версій призупинено з {a.TimeUtc.ToLocalTime():dd.MM}: {a.Summary}. Відкрийте Сховок → «Головна».", error: false);
        else if (!s.Local.LastRunOk)
            ShowLimited(s.Local, "backup-problems", TimeSpan.FromHours(12), "Сховок: бекап з проблемами", Cap(s.Local.LastRunSummary) + ".", error: false);
    }

    /// <summary>Після отримання за розкладом: зупинка сторожем або файли, які не вдалося покласти. Немає мережі — не привід турбувати.</summary>
    public static void AfterScheduledReceive(Session s, List<ReceiveOutcome> got)
    {
        if (s.HeldReceives() is [var held, ..])
            ShowLimited(s.Local, "receive-hold", TimeSpan.FromDays(1), "Сховок: отримання теки зупинено",
                $"«{held.Item.Source}»: {held.State.Hold}. Можлива робота вірусу. Файли тут не змінено — відкрийте Сховок → «З іншого ПК».", error: true);
        else if (got.FirstOrDefault(o => o.Problem is not null || o.Result!.Errors.Count > 0) is { } bad)
            ShowLimited(s.Local, "receive-problems", TimeSpan.FromDays(1), "Сховок: не всі файли отримано",
                $"«{bad.Item.Source}»: " + (bad.Problem ?? $"не вдалося {bad.Result!.Errors.Count:N0}, наприклад {bad.Result.Errors[0].Path}: {bad.Result.Errors[0].Message}"), error: false);
    }

    public static void BackupFailed(LocalState local, string message)
    {
        var last = local.LastBackupOk()?.ToLocalTime();
        var age = last is { } l ? $"Останній вдалий бекап — {(DateTime.Now - l).Days} дн. тому." : "Вдалого бекапу ще не було.";
        ShowLimited(local, "backup-failed", TimeSpan.FromHours(12), "Сховок: бекап не вдався", $"{message}\n{age} Повторю пізніше сам.", error: true);
    }

    static string Cap(string s) => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..];
}
