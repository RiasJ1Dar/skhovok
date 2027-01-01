using Skhovok.Checks;

// Простий раннер без тестових фреймворків: кожна перевірка — назва і дія, що кидає виняток при невдачі.
// Код виходу: 0 — усе пройшло, 1 — є невдачі.
if (args.Length > 0 && args[0] == "--bench-argon") { Bench.Argon(); return 0; }
if (args.Length >= 3 && args[0] == "--real") return RealData.Run(args[1], args[2..]);
if (args.Length > 0 && args[0] == "--discover")
{
    // Лише показати, що автопошук знайшов би на цьому ПК (нічого не змінює): --discover [шлях до наявних джерел через ;]
    var have = args.Length > 1 ? args[1].Split(';', StringSplitOptions.RemoveEmptyEntries) : [];
    var found = Skhovok.Core.Settings.AgentDiscovery.Find(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), have);
    foreach (var c in found)
        Console.WriteLine($"{(c.Covered ? "є  " : c.Suggested ? "ДОД" : "   ")} [{c.Group}] {c.Name} = {c.Path} ({c.Profile}) {c.Note}");
    foreach (var u in Skhovok.Core.Settings.AgentDiscovery.Unreadable) Console.WriteLine("НЕ ПРОЧИТАНО: " + u);
    return 0;
}
var only = args.Length > 0 ? args[0] : null;
var checks = CryptoChecks.All()
    .Concat(RepoChecks.All()).Concat(ReceiveChecks.All())
    .Concat(PackChecks.All())
    .Concat(ScheduleChecks.All())
    .Concat(GuardChecks.All())
    .Concat(GDriveChecks.All())
    .Concat(DiscoveryChecks.All())
    .Concat(StateChecks.All()).Concat(PrivateStateChecks.All())
    .Concat(UpdateChecks.All())
    .Concat(SourceEditorChecks.All()).Concat(GitLinkChecks.All())
    .Where(c => only is null || c.Name.Contains(only, StringComparison.OrdinalIgnoreCase))
    .ToList();

int failed = 0, skipped = 0;
foreach (var (name, run) in checks)
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        run();
        Console.WriteLine($"OK    {name}  ({sw.ElapsedMilliseconds} мс)");
    }
    catch (SkipException ex)
    {
        // Не провал і не мовчання: пропуск видно в підсумку окремим рядком.
        skipped++;
        Console.WriteLine($"SKIP  {name}\n      {ex.Message}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"FAIL  {name}\n      {ex.GetType().Name}: {ex.Message}");
    }
}
Console.WriteLine($"\nУсього {checks.Count}, невдач {failed}" + (skipped > 0 ? $", ПРОПУЩЕНО {skipped}" : "") + ".");
return failed == 0 ? 0 : 1;

namespace Skhovok.Checks
{
    /// <summary>Перевірку неможливо виконати на цьому ПК (немає зовнішньої програми) — це не провал.</summary>
    public sealed class SkipException(string message) : Exception(message);

    public static class Assert
    {
        public static void True(bool cond, string what) { if (!cond) throw new Exception("Не виконано: " + what); }
        public static void Equal<T>(T expected, T actual, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new Exception($"{what}: очікувалось «{expected}», отримано «{actual}»");
        }
        public static void Hex(string expectedHex, byte[] actual, string what) =>
            Equal(expectedHex.ToUpperInvariant(), Convert.ToHexString(actual), what);
        public static TEx Throws<TEx>(Action a, string what) where TEx : Exception
        {
            try { a(); }
            catch (TEx ex) { return ex; }
            catch (Exception ex) { throw new Exception($"{what}: очікувався {typeof(TEx).Name}, а прилетів {ex.GetType().Name}: {ex.Message}"); }
            throw new Exception($"{what}: очікувався {typeof(TEx).Name}, але винятку не було");
        }
    }
}
