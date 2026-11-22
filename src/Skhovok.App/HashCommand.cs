using System.Runtime.InteropServices;
using Skhovok.Core.Hashing;

namespace Skhovok.App;

/// <summary>
/// Хеші з командного рядка (вікно не відкривається):
/// <c>Skhovok.exe hash &lt;файл&gt; [-a MD5,SHA-256,KUPINA-512,…] [-e очікуваний-хеш]</c> — хеші файлу;
/// <c>Skhovok.exe hash --check &lt;файл-сум&gt;</c> — перевірити .md5/.sha256/… ;
/// <c>Skhovok.exe hash --create &lt;тека&gt; [-a SHA-256] [-o файл-сум]</c> — створити файл сум;
/// <c>Skhovok.exe hash --list</c> — алгоритми.
/// Код виходу: 0 — усе гаразд/збігається, 1 — є розбіжності, 2 — помилка.
/// <c>Skhovok.exe hash</c> без аргументів або <c>hash --gui [файл]</c> — окреме вікно.
/// </summary>
internal static class HashCommand
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    public static int Run(string[] args)
    {
        AttachConsole(-1);
        try
        {
            string? file = null, expected = null, check = null, create = null, output = null;
            var algos = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Після {args[i]} потрібне значення.");
                switch (args[i])
                {
                    case "-a" or "--alg": algos.AddRange(Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                    case "-e" or "--expect": expected = Next(); break;
                    case "-o" or "--out": output = Next(); break;
                    case "--check": check = Next(); break;
                    case "--create": create = Next(); break;
                    case "--list":
                        foreach (var a in FileHasher.All) Console.WriteLine($"{a.Id,-11} {a.Title}");
                        return 0;
                    default:
                        if (file is not null) throw new ArgumentException("Зайвий аргумент: " + args[i]);
                        file = args[i];
                        break;
                }
            }

            if (check is not null) return Check(check);
            if (create is not null)
            {
                var alg = algos.Count == 0 ? "SHA-256" : algos.Count == 1 ? algos[0] : throw new ArgumentException("Для --create — один алгоритм (-a).");
                var name = new DirectoryInfo(create).Name.TrimEnd(':', '\\');
                var target = output ?? Path.Combine(create, name + ChecksumFile.ExtensionFor(alg));
                var n = ChecksumFile.Create(create, alg, target);
                Console.WriteLine($"{FileHasher.Get(alg).Id}: {n:N0} файлів → {Path.GetFullPath(target)}");
                return 0;
            }

            if (file is null) throw new ArgumentException("Не вказано файл.");
            if (algos.Count == 0) algos.AddRange(FileHasher.DefaultIds);
            var res = FileHasher.ComputeFile(file, algos);
            Console.WriteLine(Path.GetFullPath(file));
            foreach (var r in res) Console.WriteLine($"{r.AlgorithmId,-11} {r.Hex}");
            if (expected is null) return 0;
            var (hit, how) = FileHasher.FindMatch(expected, res);
            Console.WriteLine(hit is null ? "НЕ ЗБІГАЄТЬСЯ"
                : how == HashMatch.Match ? $"ЗБІГАЄТЬСЯ ({hit.AlgorithmId})"
                : $"ЗБІГАЄТЬСЯ ({hit.AlgorithmId}, зворотний порядок байтів)");
            return hit is null ? 1 : 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("ПОМИЛКА: " + ex.Message);
            return 2;
        }
    }

    static int Check(string sumsFile)
    {
        var res = ChecksumFile.Verify(sumsFile);
        foreach (var r in res.Where(r => !r.IsOk))
            Console.WriteLine($"{r.Status,-9} {r.Entry.RelPath}{(r.Error is null ? "" : "  — " + r.Error)}");
        var bad = res.Count(r => !r.IsOk);
        Console.WriteLine(bad == 0 ? $"OK: усі {res.Count:N0} файлів збігаються." : $"ПРОБЛЕМИ: {bad:N0} із {res.Count:N0}.");
        return bad == 0 ? 0 : 1;
    }
}
