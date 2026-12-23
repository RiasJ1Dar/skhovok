using Skhovok.Core.Backup;
using Skhovok.Core.Crypto;
using Skhovok.Core.Repo;

namespace Skhovok.Core.Restore;

/// <summary>Скласти один файл із блоків сховища: у тимчасовий файл поруч, звірити Купиною-512 і лише тоді поставити на місце.</summary>
internal static class FileWriter
{
    /// <param name="commit">Як поставити готовий тимчасовий файл на місце: (тимчасовий, остаточний).</param>
    public static void Write(Repository repo, SnapshotEntry e, string dest, PackCache cache, BackupProgress progress, Action<string, string> commit, CancellationToken ct)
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
            commit(tmp, dest);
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
    public static string Target(string root, string relPath)
    {
        var full = Path.GetFullPath(Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && full != root)
            throw new InvalidDataException("Шлях у знімку виходить за межі теки відновлення: " + relPath);
        return full;
    }
}
