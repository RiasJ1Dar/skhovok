using System.Text.Encodings.Web;
using System.Text.Json;

namespace Skhovok.Core.Git;

/// <summary>
/// Що лежить у версії замість історії й незмінених файлів проєкту, які є на GitHub: адреса і все потрібне, щоб
/// <see cref="GitAssembler"/> зібрав проєкт назад. Файл <c>_skhovok-git/project.json</c> у теці проєкту.
/// </summary>
public sealed class GitLink
{
    public const string Folder = "_skhovok-git", FileName = "project.json", PackName = "commits.pack", ReadmeName = "ЯК ЗІБРАТИ.txt", HooksName = "hooks";

    public sealed record Stash(string Sha, string Message);
    public sealed record Setting(string Key, string Value);

    public int Format { get; set; } = 1;
    /// <summary>Адреса на GitHub без логіна й токена.</summary>
    public string Url { get; set; } = "";
    public string Remote { get; set; } = "origin";
    /// <summary>Поточна гілка («refs/heads/main»); null — HEAD стояв просто на коміті.</summary>
    public string? HeadRef { get; set; }
    public string HeadCommit { get; set; } = "";
    /// <summary>Усі локальні гілки, теги й нотатки: назва → об'єкт.</summary>
    public SortedDictionary<string, string> Refs { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Від найновішого до найстарішого, як у <c>git stash list</c>.</summary>
    public List<Stash> Stashes { get; set; } = [];
    public List<Setting> Config { get; set; } = [];
    /// <summary>Коміти, що були на GitHub під час бекапу: на них спирається <see cref="PackName"/>.</summary>
    public List<string> Published { get; set; } = [];
    public bool HasPack { get; set; }
    public int UnpublishedCommits { get; set; }
    /// <summary>Незмінені файли з кінцями рядків CRLF (у git вони LF). Решта незмінених відтворюється без перетворень.</summary>
    public List<string> Crlf { get; set; } = [];
    /// <summary>Файли проєкту, яких на диску не було.</summary>
    public List<string> Deleted { get; set; } = [];
    public List<string> Staged { get; set; } = [];
    public List<string> StagedRemoved { get; set; } = [];
    /// <summary>Файли, змінені проти HEAD. Котрогось із них немає після відновлення (не прочитався, виняток) — збирання про це скаже.</summary>
    public List<string> Changed { get; set; } = [];
    /// <summary>Ті з <see cref="Changed"/>, яких немає у версії через винятки.</summary>
    public List<string> NotSaved { get; set; } = [];

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    public static GitLink Parse(byte[] data)
    {
        GitLink? l;
        try { l = JsonSerializer.Deserialize<GitLink>(data, Json); }
        catch (JsonException ex) { throw new InvalidDataException($"{FileName} пошкоджено: {ex.Message}"); }
        if (l is null || l.Url.Length == 0 || l.HeadCommit.Length == 0) throw new InvalidDataException($"{FileName} порожній або неповний.");
        return l.Format == 1 ? l : throw new InvalidDataException($"{FileName} записала новіша версія Сховка (формат {l.Format}) — оновіть програму.");
    }

    public string HeadTitle => (HeadRef is null ? "коміт " : HeadRef["refs/heads/".Length..] + "@") + HeadCommit[..Math.Min(8, HeadCommit.Length)];

    public string Readme() =>
        $"""
        Цей проєкт є на GitHub, тому в копії лише посилання на нього і те, чого на GitHub не було.

        Адреса:  {Url}
        Стан:    {HeadTitle}
        Комітів, яких не було на GitHub: {UnpublishedCommits}

        Поруч — змінені файли й файли поза git. Історія й незмінені файли — на GitHub.

        Зібрати проєкт назад (потрібні інтернет, Git і доступ до цього репозиторію):
          • у Сховку: відновіть теку і погодьтеся на пропозицію зібрати проєкти;
          • або командою:  Skhovok.exe assemble "<ця тека проєкту>"

        Теку {Folder} не видаляйте, доки проєкт не зібрано: у ній коміти, яких більше ніде немає.
        """.ReplaceLineEndings("\r\n");
}
