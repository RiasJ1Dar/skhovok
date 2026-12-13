using System.Security.Cryptography;

namespace Skhovok.Core.Update;

/// <summary>Що підмінено: куди покладено новий файл і чи лежить поруч попередній (.old) для відкату.</summary>
public sealed record SwappedFile(string Dest, bool HadOld);

/// <summary>
/// Підміна файлів програми перевіреними з теки завантаження.
///
/// Запущений exe на Windows не можна перезаписати, але можна перейменувати (перевірено на single-file .NET):
/// старий файл стає «Skhovok.exe.old», новий лягає на його місце, процес працює далі зі старого образу.
/// Якщо нова версія не підтвердила запуск — <see cref="Rollback"/> повертає старі файли.
/// </summary>
public static class UpdateSwap
{
    public const string OldSuffix = ".old";

    public static IReadOnlyList<SwappedFile> Apply(string stageDir, string installDir, IReadOnlyList<OtaFile> files)
    {
        var done = new List<SwappedFile>();
        try
        {
            foreach (var f in files)
            {
                var src = Updater.SafeJoin(stageDir, f.Path);
                // Файл тримається відкритим без права запису й видалення, а SHA-512 рахується з тих самих байтів, що
                // лягають у теку програми: підмінити його між перевіркою і копіюванням не вийде. Це важливо, коли
                // копіює процес з правами адміністратора, а тека завантаження належить звичайному користувачу.
                FileStream input;
                try { input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read); }
                catch (FileNotFoundException) { throw new InvalidDataException($"{f.Path}: завантажений файл зник — оновлення скасовано."); }
                using (input)
                {
                    if (input.Length != f.Size)
                        throw new InvalidDataException($"{f.Path}: завантажений файл змінився — оновлення скасовано.");
                    var dest = Updater.SafeJoin(installDir, f.Path);
                    var old = dest + OldSuffix;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    // Залишок попереднього оновлення: якщо він ще зайнятий (процес зі старого образу не завершився) — тут і впаде.
                    if (File.Exists(old)) File.Delete(old);
                    var hadOld = File.Exists(dest);
                    if (hadOld) File.Move(dest, old);
                    done.Add(new SwappedFile(dest, hadOld));
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
                    using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        var buf = new byte[1 << 20];
                        int n;
                        while ((n = input.Read(buf)) > 0)
                        {
                            sha.AppendData(buf, 0, n);
                            output.Write(buf, 0, n);
                        }
                    }
                    if (Convert.ToHexStringLower(sha.GetHashAndReset()) != f.Sha512)
                        throw new InvalidDataException($"{f.Path}: завантажений файл змінився — оновлення скасовано.");
                }
            }
            return done;
        }
        catch
        {
            Rollback(done);
            throw;
        }
    }

    /// <summary>Повернути попередні файли. Нові, яких раніше не було, — прибрати.</summary>
    public static void Rollback(IEnumerable<SwappedFile> swapped)
    {
        List<Exception>? errors = null;
        foreach (var s in swapped.Reverse())
        {
            try
            {
                if (File.Exists(s.Dest)) File.Delete(s.Dest);
                if (s.HadOld) File.Move(s.Dest + OldSuffix, s.Dest);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                (errors ??= []).Add(new IOException($"Не вдалося повернути {s.Dest}: {ex.Message}", ex));
            }
        }
        // Гучно: людина мусить знати, що програма може не запуститися.
        if (errors is not null) throw new AggregateException("Відкат оновлення не завершено — перевстановіть Сховок інсталятором.", errors);
    }

    /// <summary>Які «.old» лишило оновлення — лише їх і можна прибирати (не всі *.old у теці: exe могли запустити хоч із «Завантажень»).</summary>
    public static IReadOnlyList<string> OldFiles(IEnumerable<SwappedFile> swapped) =>
        swapped.Where(s => s.HadOld).Select(s => s.Dest + OldSuffix).ToList();

    /// <summary>
    /// Прибрати «.old» після вдалого оновлення. Повертає ті, що ще зайняті (старий процес не встиг завершитись), —
    /// їх прибере наступний запуск.
    /// </summary>
    public static IReadOnlyList<string> CleanupOld(IEnumerable<string> oldFiles)
    {
        var busy = new List<string>();
        foreach (var old in oldFiles)
        {
            if (!old.EndsWith(OldSuffix, StringComparison.OrdinalIgnoreCase)) continue;
            try { if (File.Exists(old)) File.Delete(old); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { busy.Add(old); }
        }
        return busy;
    }
}
