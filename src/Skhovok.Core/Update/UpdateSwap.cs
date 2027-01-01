using System.Security.Cryptography;

namespace Skhovok.Core.Update;

/// <summary>Що підмінено: куди покладено новий файл і де поруч лежить попередній для відкату (null — його не було).</summary>
public sealed record SwappedFile(string Dest, string? Old);

/// <summary>
/// Підміна файлів програми перевіреними з теки завантаження.
///
/// Запущений exe на Windows не можна перезаписати, але можна перейменувати (перевірено на single-file .NET):
/// старий файл стає «Skhovok.exe.old», новий лягає на його місце, процес працює далі зі старого образу.
/// Якщо нова версія не підтвердила запуск — <see cref="Rollback"/> повертає старі файли.
///
/// Процес зі старого образу може пережити й не одне оновлення: MCP-сервер працює, поки відкритий чат. Його «.old»
/// видалити не можна, тож наступна підміна бере вільне ім'я («Skhovok.exe.1.old»), а зайняті чекають на прибирання.
/// </summary>
public static class UpdateSwap
{
    public const string OldSuffix = ".old";
    const int MaxOld = 100;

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
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    var old = File.Exists(dest) ? FreeOldName(dest) : null;
                    if (old is not null) File.Move(dest, old);
                    done.Add(new SwappedFile(dest, old));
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
                if (s.Old is not null) File.Move(s.Old, s.Dest);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                (errors ??= []).Add(new IOException($"Не вдалося повернути {s.Dest}: {ex.Message}", ex));
            }
        }
        // Гучно: людина мусить знати, що програма може не запуститися.
        if (errors is not null) throw new AggregateException("Відкат оновлення не завершено — перевстановіть Сховок інсталятором.", errors);
    }

    static string OldName(string dest, int n) => n == 0 ? dest + OldSuffix : $"{dest}.{n}{OldSuffix}";

    /// <summary>Ім'я для попереднього файлу: залишок минулого оновлення прибрати, а зайнятий — обійти.</summary>
    static string FreeOldName(string dest)
    {
        for (int n = 0; n < MaxOld; n++)
        {
            var old = OldName(dest, n);
            if (CleanupOld([old]).Count == 0) return old;
        }
        throw new IOException($"Поруч із {Path.GetFileName(dest)} {MaxOld} попередніх версій, і всі зайняті. Перезавантажте комп'ютер і оновіть ще раз.");
    }

    /// <summary>
    /// Які «.old» лишили оновлення цих файлів, це й попередні, — лише їх і можна прибирати (не всі *.old у теці: exe
    /// могли запустити хоч із «Завантажень»).
    /// </summary>
    public static IReadOnlyList<string> OldFiles(IEnumerable<SwappedFile> swapped) =>
        swapped.SelectMany(s => Enumerable.Range(0, MaxOld).Select(n => OldName(s.Dest, n))).Where(File.Exists).ToList();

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
