using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Skhovok.Core.Storage;

namespace Skhovok.App;

/// <summary>
/// <c>Skhovok.exe gdrive login [client_secret.json]</c> — вхід у Google (браузер);
/// <c>Skhovok.exe gdrive test</c> — жива перевірка API у теці «Skhovok-test»: запис малого й великого файлу,
/// читання, діапазон, MD5 від Google, видалення. Наприкінці тестові файли прибираються.
/// <c>Skhovok.exe gdrive logout</c> — забути токен на цьому ПК.
/// Код виходу: 0 — гаразд, 1 — перевірка не пройшла, 2 — помилка.
/// </summary>
internal static class GDriveCommand
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    public static int Run(string[] args)
    {
        AttachConsole(-1);
        try
        {
            switch (args.FirstOrDefault())
            {
                case "login":
                    if (args.Length > 1) StorageLocation.ImportClient(args[1]);
                    Console.WriteLine("Відкриваю вхід у Google в браузері…");
                    var account = StorageLocation.SignIn();
                    Console.WriteLine($"Вхід виконано{(account is null ? "" : " як " + account)}, токен збережено (DPAPI, лише цей користувач на цьому ПК).");
                    return 0;
                case "whoami":
                    Console.WriteLine(StorageLocation.LoadToken() is null ? "Вхід у Google не виконано."
                        : "Вхід виконано" + (StorageLocation.Account is { } a ? " як " + a : "") +
                          (StorageLocation.HasBuiltInClient ? "; клієнт Google вшито в програму." : "; клієнт Google — з файлу."));
                    return 0;
                case "logout":
                    StorageLocation.SignOut();
                    Console.WriteLine("Токен Google на цьому ПК видалено.");
                    return 0;
                case "test":
                    return Test();
                default:
                    Console.WriteLine("Використання: Skhovok.exe gdrive login [client_secret.json] | whoami | test | logout");
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("ПОМИЛКА: " + ex.Message);
            Log.Write("gdrive: " + ex);
            return 2;
        }
    }

    static int Test()
    {
        var sw = Stopwatch.StartNew();
        using var s = (GoogleDriveStorage)StorageLocation.Open(GoogleDriveStorage.Scheme + "Skhovok-test");
        Console.WriteLine($"З'єднання і перелік: {sw.ElapsedMilliseconds} мс ({s.Description})");
        var small = RandomNumberGenerator.GetBytes(1000);
        var big = RandomNumberGenerator.GetBytes(12 * 1024 * 1024 + 7); // > 5 МіБ — завантаження частинами
        bool ok = true;
        void Check(bool cond, string what) { Console.WriteLine((cond ? "OK    " : "FAIL  ") + what); ok &= cond; }
        try
        {
            sw.Restart();
            s.WriteAll("a/small.bin", small, overwrite: true);
            s.WriteAll("a/b/big.bin", big, overwrite: true);
            Console.WriteLine($"Запис 12 МБ: {sw.Elapsed.TotalSeconds:F1} с ({big.Length / 1048576.0 / Math.Max(0.1, sw.Elapsed.TotalSeconds):F1} МБ/с)");
            Check(s.RemoteMd5("a/b/big.bin") == Convert.ToHexString(MD5.HashData(big)), "MD5 від Google = MD5 надісланого");
            sw.Restart();
            Check(s.ReadAll("a/b/big.bin").AsSpan().SequenceEqual(big), $"читання 12 МБ байт у байт ({sw.Elapsed.TotalSeconds:F1} с)");
            Check(s.ReadRange("a/b/big.bin", 5_000_000, 4096).AsSpan().SequenceEqual(big.AsSpan(5_000_000, 4096)), "читання діапазону");
            using var again = (GoogleDriveStorage)StorageLocation.Open(GoogleDriveStorage.Scheme + "Skhovok-test");
            Check(string.Join(",", again.List("a", recursive: true)) == "b/big.bin,small.bin", "перелік із сервера (як з іншого ПК)");
        }
        finally
        {
            s.Delete("a/small.bin");
            s.Delete("a/b/big.bin");
            Console.WriteLine("Тестові файли видалено (порожні теки «Skhovok-test» можна прибрати вручну).");
        }
        Console.WriteLine(ok ? "Google Drive API працює." : "Є розбіжності — див. FAIL вище.");
        return ok ? 0 : 1;
    }
}
