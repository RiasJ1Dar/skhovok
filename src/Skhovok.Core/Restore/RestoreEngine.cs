using System.Collections.Concurrent;
using Skhovok.Core.Backup;
using Skhovok.Core.Crypto;
using Skhovok.Core.Repo;

namespace Skhovok.Core.Restore;

public enum ExistingFileMode
{
    /// <summary>Наявні файли не чіпати і повідомити (за замовчуванням — найбезпечніше).</summary>
    Skip,
    /// <summary>Перезаписати наявні файли.</summary>
    Overwrite,
}

public sealed record RestoreResult(int Files, int Directories, long Bytes, int Skipped, IReadOnlyList<SnapshotError> Errors)
{
    public bool Ok => Errors.Count == 0;
}

/// <summary>
/// Відновлення з одного знімка в теку призначення. Кожен файл після запису звіряється
/// з Купиною-512, збереженою під час бекапу: «відновлено» означає «байт у байт той самий».
/// </summary>
public sealed class RestoreEngine(Repository repo, BackupProgress progress)
{
    /// <param name="filter">Префікс шляху в знімку («Документи» або «Документи/Тека-1»); порожній — усе.</param>
    public RestoreResult Run(Snapshot snap, string targetDir, string filter = "", ExistingFileMode mode = ExistingFileMode.Skip, int threads = 0, CancellationToken ct = default)
    {
        filter = filter.Replace('\\', '/').Trim('/');
        bool Match(string p) => filter.Length == 0 || p.Equals(filter, StringComparison.Ordinal) || p.StartsWith(filter + "/", StringComparison.Ordinal);

        var selected = snap.Entries.Where(e => Match(e.Path)).ToList();
        if (selected.Count == 0) throw new ArgumentException($"У знімку немає нічого за шляхом «{filter}».");
        var targetRoot = Path.GetFullPath(targetDir);
        Directory.CreateDirectory(targetRoot);

        progress.Phase = "Відновлення";
        progress.FilesTotal = selected.Count(e => e.Type == EntryType.File);
        progress.BytesTotal = selected.Where(e => e.Type == EntryType.File).Sum(e => e.Size);
        var errors = new ConcurrentBag<SnapshotError>();
        int skipped = 0, files = 0;

        var dirs = selected.Where(e => e.Type == EntryType.Directory).ToList();
        foreach (var d in dirs) Directory.CreateDirectory(Target(targetRoot, d.Path));

        var cache = new PackCache(repo, maxPacks: 6);
        // Блоки одного пакета зручно читати поспіль: сортуємо файли за першим пакетом.
        var fileEntries = selected.Where(e => e.Type == EntryType.File)
            .OrderBy(e => e.Chunks.Length > 0 && repo.Index.TryGetValue(e.Chunks[0], out var l) ? l.PackId : "")
            .ToList();

        Parallel.ForEach(fileEntries, new ParallelOptions { MaxDegreeOfParallelism = threads > 0 ? threads : Math.Min(Environment.ProcessorCount, 4), CancellationToken = ct }, e =>
        {
            var dest = Target(targetRoot, e.Path);
            progress.CurrentFile = dest;
            try
            {
                if (File.Exists(dest) && mode == ExistingFileMode.Skip)
                {
                    Interlocked.Increment(ref skipped);
                    progress.Info($"Пропущено (вже існує): {dest}");
                    return;
                }
                RestoreFile(e, dest, cache, ct);
                Interlocked.Increment(ref files);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TamperedException or KeyNotFoundException or InvalidDataException)
            {
                errors.Add(new SnapshotError(e.Path, ex.Message));
                Interlocked.Increment(ref progress.Errors);
                progress.Info($"ПОМИЛКА: {e.Path}: {ex.Message}");
            }
            finally { Interlocked.Increment(ref progress.FilesDone); }
        });

        // Час зміни тек — наприкінці: запис файлів у теку його змінює.
        foreach (var d in dirs.OrderByDescending(d => d.Path.Length))
        {
            try { Directory.SetLastWriteTimeUtc(Target(targetRoot, d.Path), d.ModifiedUtc); }
            catch (IOException ex) { progress.Info($"Не вдалося встановити час теки {d.Path}: {ex.Message}"); }
        }

        progress.Phase = errors.IsEmpty ? "Відновлено" : "Відновлено з помилками";
        progress.Info($"Відновлено файлів {files:N0}, пропущено {skipped:N0}, помилок {errors.Count}.");
        return new RestoreResult(files, dirs.Count, progress.BytesDone, skipped, errors.OrderBy(x => x.Path).ToList());
    }

    private void RestoreFile(SnapshotEntry e, string dest, PackCache cache, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var tmp = dest + ".skhovok-tmp";
        var kupyna = new IncrementalKupyna(512);
        long written = 0;
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                foreach (var id in e.Chunks)
                {
                    ct.ThrowIfCancellationRequested();
                    var data = repo.ReadChunk(id, cache);
                    kupyna.Update(data);
                    fs.Write(data);
                    written += data.Length;
                    Interlocked.Add(ref progress.BytesDone, data.Length);
                }
            }
            if (written != e.Size) throw new InvalidDataException($"Відновлено {written} байтів, а у знімку {e.Size}.");
            var hash = kupyna.Final();
            if (!hash.AsSpan().SequenceEqual(e.Kupyna512))
                throw new TamperedException("Купина-512 відновленого файлу не збігається зі збереженою під час бекапу.");
            File.Move(tmp, dest, overwrite: true);
        }
        catch
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            throw;
        }
        File.SetCreationTimeUtc(dest, e.CreatedUtc);
        File.SetLastWriteTimeUtc(dest, e.ModifiedUtc);
        // Атрибути «лише читання/прихований» — останніми, інакше не встановити час.
        var keep = e.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Archive);
        if (keep != 0) File.SetAttributes(dest, keep);
    }

    /// <summary>Шлях у теці призначення. Захист від «../» у пошкодженому чи підробленому знімку.</summary>
    private static string Target(string root, string relPath)
    {
        var full = Path.GetFullPath(Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && full != root)
            throw new InvalidDataException("Шлях у знімку виходить за межі теки відновлення: " + relPath);
        return full;
    }
}
