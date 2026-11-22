using System.Security.Cryptography;
using Skhovok.Core.Backup;
using Skhovok.Core.Storage;

namespace Skhovok.Core.Repo;

public sealed record MirrorResult(int Copied, int Deleted, long BytesCopied, int Files);

/// <summary>
/// Друга копія сховища: файл у файл, без розшифрування — пароль не потрібен, і копія відкривається тим самим паролем.
/// Кожен скопійований файл звіряється з SHA-256, записаним у момент бекапу (SHA256SUMS), і читається назад з копії.
/// Порядок як у бекапі: пакети → індекс → знімки, файли сум — останніми. Обрив посередині лишає копію,
/// яка посилається лише на вже скопійоване. Зайве в копії видаляється лише після успішного копіювання.
/// </summary>
public static class RepoMirror
{
    /// <summary>Файли з унікальними іменами: вміст ніколи не змінюється, досить звірити розмір.</summary>
    static bool Immutable(string p) =>
        p.StartsWith(RepoPaths.Packs + "/", StringComparison.Ordinal) || p.StartsWith(RepoPaths.Index + "/", StringComparison.Ordinal) ||
        p.StartsWith(RepoPaths.Snapshots + "/", StringComparison.Ordinal) || p.StartsWith(RepoPaths.Settings + "/", StringComparison.Ordinal);

    static int Order(string p) =>
        p.StartsWith(RepoPaths.Packs + "/", StringComparison.Ordinal) ? 0 :
        p.StartsWith(RepoPaths.Index + "/", StringComparison.Ordinal) ? 1 :
        p.StartsWith(RepoPaths.Snapshots + "/", StringComparison.Ordinal) ? 3 :
        p is ChecksummedStorage.Sha256Sums or ChecksummedStorage.Md5Sums ? 4 : 2;

    /// <param name="allowDelete">false — нічого не видаляти з копії (напр., поки не знято підозру на шифрувальник).</param>
    public static MirrorResult Sync(ChecksummedStorage source, IStorage target, BackupProgress p, bool allowDelete = true, CancellationToken ct = default)
    {
        var srcCfg = Repository.ReadConfig(source);
        if (Repository.IsRepository(target))
        {
            if (Repository.ReadConfig(target).RepoId != srcCfg.RepoId)
                throw new InvalidOperationException($"У «{target.Description}» вже лежить ІНШЕ сховище — копію туди не пишу. Оберіть порожню теку.");
        }
        else if (target.List("", recursive: true).Count > 0)
            throw new InvalidOperationException($"Тека «{target.Description}» не порожня і не є копією цього сховища. Оберіть порожню теку.");

        source.Flush();
        var sums = source.Sums;
        var files = source.List("", recursive: true)
            .Where(f => !f.StartsWith(RepoPaths.Locks + "/", StringComparison.Ordinal))
            .OrderBy(Order).ThenBy(f => f, StringComparer.Ordinal).ToList();
        var have = target.List("", recursive: true).ToHashSet(StringComparer.Ordinal);

        p.Phase = "Друга копія: звірка";
        p.FilesTotal = files.Count;
        p.FilesDone = 0;
        var todo = new List<string>();
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            if (!have.Contains(f)) todo.Add(f);
            else if (Immutable(f) ? target.Size(f) != source.Size(f) : !SameContent(source, target, f, sums)) todo.Add(f);
        }
        p.BytesTotal = todo.Sum(source.Size);
        p.BytesDone = 0;
        p.Info($"Друга копія: файлів у сховищі {files.Count:N0}, оновити {todo.Count:N0} ({Format.Bytes(p.BytesTotal)}).");

        p.Phase = "Друга копія: копіювання";
        long bytes = 0;
        foreach (var f in todo)
        {
            ct.ThrowIfCancellationRequested();
            p.CurrentFile = f;
            var data = source.ReadAll(f);
            var sha = Convert.ToHexString(SHA256.HashData(data));
            if (sums.TryGetValue(f, out var rec) && rec.Sha256 != sha)
                throw new IOException($"Файл {f} у сховищі відрізняється від записаного під час бекапу (SHA-256) — у копію його не переношу. Зробіть повну перевірку сховища.");
            target.WriteAll(f, data, overwrite: true);
            if (Convert.ToHexString(SHA256.HashData(target.ReadAll(f))) != sha)
                throw new IOException($"Копія файлу {f} після запису читається з іншим вмістом — носій другої копії ненадійний.");
            bytes += data.Length;
            Interlocked.Add(ref p.BytesDone, data.Length);
            Interlocked.Increment(ref p.FilesDone);
        }

        int deleted = 0;
        if (allowDelete)
        {
            var keep = files.ToHashSet(StringComparer.Ordinal);
            foreach (var f in have.Where(f => Immutable(f) && !keep.Contains(f)))
            {
                target.Delete(f);
                deleted++;
            }
        }
        p.Info($"Друга копія оновлена: скопійовано {todo.Count:N0} файлів ({Format.Bytes(bytes)}), видалено застарілих {deleted:N0}.");
        return new MirrorResult(todo.Count, deleted, bytes, files.Count);
    }

    static bool SameContent(IStorage source, IStorage target, string f, IReadOnlyDictionary<string, (string Sha256, string Md5)> sums)
    {
        if (target.Size(f) != source.Size(f)) return false;
        var mine = Convert.ToHexString(SHA256.HashData(target.ReadAll(f)));
        return sums.TryGetValue(f, out var rec) ? rec.Sha256 == mine : mine == Convert.ToHexString(SHA256.HashData(source.ReadAll(f)));
    }
}
