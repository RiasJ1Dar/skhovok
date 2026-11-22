namespace Skhovok.Checks;
public static class Bench
{
    public static void Argon()
    {
        foreach (var (m, t, p) in new[] { (64 * 1024, 3, 4), (128 * 1024, 3, 4), (256 * 1024, 4, 4) })
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            new Skhovok.Core.Crypto.Argon2Settings(m, t, p, new byte[32]).DeriveKey("test");
            Console.WriteLine($"Argon2id m={m / 1024} MiB t={t} p={p}: {sw.ElapsedMilliseconds} мс");
        }
    }
}
