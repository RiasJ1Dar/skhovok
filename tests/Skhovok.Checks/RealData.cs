using System.Diagnostics;
using Skhovok.Core.Backup;
using Skhovok.Core.Crypto;
using Skhovok.Core.Maintenance;
using Skhovok.Core.Repo;
using Skhovok.Core.Restore;
using Skhovok.Core.Settings;
using Skhovok.Core.Storage;

namespace Skhovok.Checks;

/// <summary>
/// Прогін на справжніх теках: бекап у тимчасове сховище → повторний бекап → повна перевірка →
/// відновлення в тимчасову теку з побайтовою звіркою кожного файлу з оригіналом.
/// Оригінали лише читаються. Тимчасові теки видаляються наприкінці.
/// Запуск: Skhovok.Checks --real &lt;робоча-тека&gt; &lt;тека-джерела&gt; [ще теки…]
/// </summary>
public static class RealData
{
    public static int Run(string work, string[] sources)
    {
        // ЗАПОБІЖНИК: лише копії в тимчасовій теці. Прогін по оригіналах уже раз змусив антивірус видалити
        // «підозрілий» файл користувача — антивірус перевіряє файл у момент відкриття будь-якою програмою.
        var temp = Path.GetFullPath(Path.GetTempPath());
        foreach (var p in sources.Append(work))
            if (!Path.GetFullPath(p).StartsWith(temp, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"ВІДМОВА: «{p}» поза тимчасовою текою ({temp}). Тести — лише на КОПІЯХ (robocopy у temp), не на оригіналах.");
                return 2;
            }
        var store = Path.Combine(work, "store");
        var restore = Path.Combine(work, "restore");
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        var srcs = sources.Select(p => new SourceSetting { Name = Path.GetFileName(p.TrimEnd('\\')), Path = p }).ToList();
        try
        {
            var sw = Stopwatch.StartNew();
            var (repo, _) = Repository.Create(new FolderStorage(store), "пробний прогін на реальних даних", Argon2Settings.CreateDefault());
            Console.WriteLine($"Сховище створено (Argon2id 256 МіБ) за {sw.Elapsed.TotalSeconds:F1} с");

            var cache = FileCache.InMemory();
            sw.Restart();
            var p1 = new BackupProgress();
            var s1 = new BackupEngine(repo, cache, p1).Run(srcs);
            var t1 = sw.Elapsed.TotalSeconds;
            var stored = Directory.EnumerateFiles(store, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
            Console.WriteLine($"Бекап 1: {s1.FileCount:N0} файлів, {Format.Bytes(s1.TotalBytes)} за {t1:F1} с = {s1.TotalBytes / 1048576.0 / t1:F0} МБ/с; " +
                              $"у сховищі {Format.Bytes(stored)} ({100.0 * stored / Math.Max(1, s1.TotalBytes):F0} %); помилок {s1.Errors.Count}");
            foreach (var e in s1.Errors.Take(10)) Console.WriteLine($"   помилка: {e.Path}: {e.Message}");

            sw.Restart();
            var p2 = new BackupProgress();
            var s2 = new BackupEngine(repo, cache, p2).Run(srcs);
            Console.WriteLine($"Бекап 2 (без змін): {sw.Elapsed.TotalSeconds:F1} с, з кешу {p2.FromCache:N0} файлів, записано {Format.Bytes(s2.UploadedBytes)}");

            sw.Restart();
            var chk = new CheckEngine(repo, new BackupProgress()).Run(full: true);
            Console.WriteLine($"Повна перевірка: {(chk.Ok ? "OK" : "ПРОБЛЕМИ: " + string.Join("; ", chk.Problems))} за {sw.Elapsed.TotalSeconds:F1} с");

            sw.Restart();
            var r = new RestoreEngine(repo, new BackupProgress()).Run(Snapshot.Load(repo, s2.Name), restore);
            Console.WriteLine($"Відновлення: {r.Files:N0} файлів за {sw.Elapsed.TotalSeconds:F1} с, помилок {r.Errors.Count} (кожен файл звірено Купиною-512)");

            sw.Restart();
            int compared = 0, mismatched = 0;
            foreach (var src in srcs)
            {
                var excl = Exclusions.For(src);
                foreach (var f in Directory.EnumerateFiles(src.Path, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    var rel = Path.GetRelativePath(src.Path, f);
                    if (s1.Errors.Any(e => e.Path.EndsWith(rel.Replace('\\', '/')))) continue;
                    var copy = Path.Combine(restore, src.Name, rel);
                    compared++;
                    if (!File.Exists(copy) || !FilesEqual(f, copy) || File.GetLastWriteTimeUtc(f) != File.GetLastWriteTimeUtc(copy))
                    {
                        mismatched++;
                        if (mismatched <= 10) Console.WriteLine("   НЕ ЗБІГАЄТЬСЯ: " + rel);
                    }
                }
            }
            Console.WriteLine($"Побайтова звірка з оригіналами: {compared:N0} файлів, розбіжностей {mismatched} ({sw.Elapsed.TotalSeconds:F1} с)");
            repo.Dispose();
            return chk.Ok && r.Ok && mismatched == 0 && s1.IsComplete ? 0 : 1;
        }
        finally
        {
            try { Directory.Delete(work, true); Console.WriteLine("Тимчасові теки видалено."); }
            catch (IOException ex) { Console.WriteLine("Не вдалося прибрати " + work + ": " + ex.Message); }
        }
    }

    static bool FilesEqual(string a, string b)
    {
        // Як і бекап — з дозволом спільного доступу: файли, відкриті в Excel чи Word, теж читаються.
        using var fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var fb = File.OpenRead(b);
        if (fa.Length != fb.Length) return false;
        var ba = new byte[1 << 20];
        var bb = new byte[1 << 20];
        int n;
        while ((n = fa.Read(ba)) > 0)
        {
            fb.ReadExactly(bb.AsSpan(0, n));
            if (!ba.AsSpan(0, n).SequenceEqual(bb.AsSpan(0, n))) return false;
        }
        return true;
    }
}
