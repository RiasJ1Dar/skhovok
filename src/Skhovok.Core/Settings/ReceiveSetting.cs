using Skhovok.Core.Repo;

namespace Skhovok.Core.Settings;

/// <summary>Одна тека іншого ПК, яка з'являється й тут.</summary>
public sealed class ReceiveItem
{
    public bool Enabled { get; set; } = true;
    public string Host { get; set; } = "";
    public string User { get; set; } = "";
    /// <summary>Назва теки в «Моїх файлах» того ПК.</summary>
    public string Source { get; set; } = "";
    /// <summary>Куди класти на цьому ПК.</summary>
    public string Path { get; set; } = "";

    [System.Text.Json.Serialization.JsonIgnore] public Origin Origin => new(Host, User);
}

/// <summary>Отримання тек з інших ПК того самого сховища.</summary>
public sealed class ReceiveSetting
{
    public List<ReceiveItem> Items { get; set; } = [];
    /// <summary>Як часто перевіряти нове; 0 — лише кнопкою.</summary>
    public int EveryHours { get; set; } = 2;

    [System.Text.Json.Serialization.JsonIgnore] public bool Automatic => EveryHours > 0 && Items.Any(i => i.Enabled);

    /// <summary>Чи пора. Запас 10 хв — задача Windows смикає програму раз на 2 години з точністю до хвилин.</summary>
    public bool Due(DateTime? lastUtc, DateTime nowUtc) =>
        Automatic && (lastUtc is not { } last || nowUtc - last >= TimeSpan.FromHours(EveryHours) - TimeSpan.FromMinutes(10));

    /// <summary>
    /// Додати теку. <paramref name="forbidden"/> — службові теки (ключ, сховище, програма, Windows): ні в них, ні навколо них.
    /// Дві отримувані теки не можуть лежати одна в одній: файли різних ПК перемішались би. Кидає <see cref="ArgumentException"/>.
    /// </summary>
    public ReceiveItem Add(Origin origin, string source, string path, IEnumerable<string> forbidden)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path)) throw new ArgumentException($"Потрібен повний шлях (з диском), а не «{path}».");
        var full = SourceEditor.Normalize(path);
        if (SourceEditor.Normalize(System.IO.Path.GetPathRoot(full)!).Equals(full, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"«{full}» — це цілий диск. Оберіть або створіть на ньому теку.");
        if (File.Exists(full)) throw new ArgumentException($"«{full}» — це файл, а потрібна тека.");
        foreach (var f in forbidden.Where(f => !string.IsNullOrWhiteSpace(f)).Select(SourceEditor.Normalize))
            if (SourceEditor.Inside(full, f) || SourceEditor.Inside(f, full))
                throw new ArgumentException($"У «{full}» отримувати не можна: там службова тека «{f}».");
        foreach (var i in Items)
        {
            if (i.Origin.Equals(origin) && i.Source == source) throw new ArgumentException($"Тека «{source}» з {origin.Title} уже отримується в «{i.Path}».");
            var other = SourceEditor.Normalize(i.Path);
            if (SourceEditor.Inside(full, other) || SourceEditor.Inside(other, full))
                throw new ArgumentException($"«{full}» перетинається з «{i.Path}», куди вже отримується «{i.Source}». Оберіть іншу теку.");
        }
        var item = new ReceiveItem { Host = origin.Host, User = origin.User, Source = source, Path = full };
        Items.Add(item);
        return item;
    }
}
