using System.Text.Json;
using System.Text.Json.Serialization;

namespace Skhovok.Core.Settings;

/// <summary>Профіль визначає, що в теці не зберігати.</summary>
public enum SourceProfile
{
    /// <summary>Документи — зберігається все, без винятків.</summary>
    Documents,
    /// <summary>Програмний проєкт — без проміжних файлів збірки (вони відтворюються).</summary>
    Code,
    /// <summary>Тека налаштувань AI-агента — без плагінів, кешів і файлів входу.</summary>
    Agent,
}

public sealed class SourceSetting
{
    public string Name { get; set; } = "";
    /// <summary>Тека або окремий файл. Файл у версіях лежить у теці з назвою джерела: «Назва/файл».</summary>
    public string Path { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public SourceProfile Profile { get; set; } = SourceProfile.Documents;
    /// <summary>Додаткові винятки: ім'я теки/файлу (можна з * і ?) або шлях від кореня джерела з «/».</summary>
    public List<string> ExtraExcludes { get; set; } = [];
    /// <summary>
    /// Проєкти git, які є на GitHub, не зберігати цілком: лише посилання і те, чого там немає (коміти, зміни, файли поза git).
    /// Вмикає людина для окремої теки.
    /// </summary>
    public bool GitHubLinks { get; set; }

    public SourceSetting Copy() => new()
    {
        Enabled = Enabled, Name = Name, Path = Path, Profile = Profile, ExtraExcludes = [.. ExtraExcludes], GitHubLinks = GitHubLinks,
    };

    public bool Same(SourceSetting o) =>
        Enabled == o.Enabled && Name == o.Name && Path == o.Path && Profile == o.Profile && ExtraExcludes.SequenceEqual(o.ExtraExcludes) && GitHubLinks == o.GitHubLinks;
}

/// <summary>Кольори вікон: як у Windows, світлі, темні або чорні (AMOLED).</summary>
public enum ThemeMode { System, Light, Dark, Amoled }

public sealed class AppearanceSetting
{
    public ThemeMode Theme { get; set; } = ThemeMode.System;
}

/// <summary>
/// Самі знаходити, що зберігати: теки Claude Code і Codex, сховища Obsidian і теки проєктів, у яких працювали агенти.
/// Знайдене одразу додається у «Мої файли» (перед кожним бекапом і під час запуску програми).
/// </summary>
public sealed class UpdateSetting
{
    /// <summary>Перевіряти нову версію самій (при запуску вікна і раз на 12 годин). Ставиться однаково лише кнопкою.</summary>
    public bool AutoCheck { get; set; } = true;
}

public sealed class AutoDiscoverSetting
{
    public bool Enabled { get; set; } = true;
    /// <summary>Шляхи, які людина прибрала зі списку: знову самі не додаються.</summary>
    public List<string> Ignored { get; set; } = [];
}

/// <summary>
/// За замовчуванням — дві версії: найновіша за цей тиждень і за попередній (щоб було куди відкотитися).
/// Більше історії — збільшити «щотижневих» або додати «за місяцями» на сторінці «Налаштування».
/// </summary>
public sealed class RetentionPolicy
{
    public int KeepLast { get; set; } = 1;
    public int KeepDaily { get; set; }
    public int KeepWeekly { get; set; } = 2;
    public int KeepMonthly { get; set; }

    /// <summary>Людською мовою: які версії лишатимуться після чистки.</summary>
    public string Describe()
    {
        static string Plural(int n, string one, string few, string many) =>
            (n % 10 == 1 && n % 100 != 11) ? one : (n % 10 is >= 2 and <= 4 && (n % 100 < 12 || n % 100 > 14)) ? few : many;
        var parts = new List<string> { KeepLast <= 1 ? "найновіша версія" : $"{KeepLast} {Plural(KeepLast, "остання версія", "останні версії", "останніх версій")}" };
        static string Per(int n, string single, string gen) => n == 1 ? $"по одній за {single}" : $"по одній за кожен із {n} {gen}";
        if (KeepDaily > 0) parts.Add(Per(KeepDaily, "останній день", "останніх днів"));
        if (KeepWeekly > 0) parts.Add(Per(KeepWeekly, "останній тиждень", "останніх тижнів"));
        if (KeepMonthly > 0) parts.Add(Per(KeepMonthly, "останній місяць", "останніх місяців"));
        return "Лишатимуться: " + string.Join("; ", parts) + ". Старіші видаляються з хмари назавжди.";
    }
}

public sealed class ScheduleSetting
{
    public bool Enabled { get; set; }
    public string Time { get; set; } = "21:00";
    /// <summary>День тижневого бекапу; null — щодня.</summary>
    public DayOfWeek? Day { get; set; } = DayOfWeek.Sunday;
    /// <summary>
    /// Бекап за розкладом перечитує ВСІ файли і звіряє їхні хеші (Купина-512), а не вірить даті зміни:
    /// так ловиться і вміст, змінений без зміни дати. Незмінені блоки однаково не заливаються вдруге.
    /// </summary>
    public bool VerifyHashes { get; set; } = true;

    public TimeOnly At => TimeOnly.TryParse(Time, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : new TimeOnly(21, 0);

    /// <summary>Останній призначений момент бекапу, не пізніший за <paramref name="nowLocal"/> (місцевий час).</summary>
    public DateTime LastSlot(DateTime nowLocal)
    {
        var slot = nowLocal.Date.Add(At.ToTimeSpan());
        if (Day is { } d) slot = slot.AddDays(-(((int)nowLocal.DayOfWeek - (int)d + 7) % 7));
        if (slot > nowLocal) slot = slot.AddDays(Day is null ? -1 : -7);
        return slot;
    }

    /// <summary>
    /// Чи прострочено бекап: після останнього призначеного моменту вдалого бекапу ще не було.
    /// Хвилина запасу — Планувальник може запустити задачу на мить раніше.
    /// </summary>
    public bool BackupDue(DateTime? lastOkLocal, DateTime nowLocal) =>
        lastOkLocal is not { } last || last < LastSlot(nowLocal.AddMinutes(1));

    /// <summary>Наступний призначений момент після <paramref name="nowLocal"/>.</summary>
    public DateTime NextSlot(DateTime nowLocal) => LastSlot(nowLocal).AddDays(Day is null ? 1 : 7);

    /// <summary>«неділя», «понеділок»… — без залежності від мовних даних системи.</summary>
    public static string DayName(DayOfWeek d) =>
        ((string[])["неділя", "понеділок", "вівторок", "середа", "четвер", "п'ятниця", "субота"])[(int)d];

    public string Describe() =>
        (Day is { } d ? $"щотижня, {UkrainianDay(d)}" : "щодня") + $" о {At.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)}";

    public static string UkrainianDay(DayOfWeek d) => d switch
    {
        DayOfWeek.Monday => "у понеділок",
        DayOfWeek.Tuesday => "у вівторок",
        DayOfWeek.Wednesday => "у середу",
        DayOfWeek.Thursday => "у четвер",
        DayOfWeek.Friday => "у п'ятницю",
        DayOfWeek.Saturday => "у суботу",
        _ => "у неділю",
    };
    /// <summary>Раз на скільки днів бекап за розкладом робить ПОВНУ перевірку замість швидкої (0 — ніколи).</summary>
    public int FullCheckDays { get; set; } = 7;

    /// <summary>Чи пора робити повну перевірку. Запас 2 год — щоб щотижневий запуск о ту саму годину не з'їжджав на день.</summary>
    public bool FullCheckDue(DateTime? lastFullUtc, DateTime nowUtc) => Due(FullCheckDays, lastFullUtc, nowUtc);

    /// <summary>
    /// Раз на скільки днів автоматична чистка ще й перепаковує напівпорожні пакети (0 — ніколи).
    /// Перепаковка завантажує ці пакети — тому не щоразу, а рідко; без неї місце звільняється лише частково.
    /// </summary>
    public int RepackDays { get; set; } = 30;

    public bool RepackDue(DateTime? lastUtc, DateTime nowUtc) => Due(RepackDays, lastUtc, nowUtc);

    /// <summary>Сповіщення Windows: бекап за розкладом не вдався, знайшов проблеми або підозрілі зміни.</summary>
    public bool Notify { get; set; } = true;

    static bool Due(int days, DateTime? lastUtc, DateTime nowUtc) =>
        days > 0 && (lastUtc is not { } last || nowUtc - last >= TimeSpan.FromDays(days) - TimeSpan.FromHours(2));
}

/// <summary>Сторож від шифрувальників: поріг масових змін за один бекап.</summary>
public sealed class GuardSetting
{
    public bool Enabled { get; set; } = true;
    /// <summary>Тривога, якщо змінено або видалено стільки відсотків файлів попередньої версії.</summary>
    public int ThresholdPercent { get; set; } = 30;
    /// <summary>На кількох файлах відсотки нічого не значать: менше цього — не тривожимось.</summary>
    public int MinFiles { get; set; } = 50;
}

/// <summary>Друга копія сховища на іншому носії (правило 3-2-1): та сама зашифрована копія, той самий пароль.</summary>
public sealed class MirrorSetting
{
    public bool Enabled { get; set; }
    /// <summary>Тека на іншому носії (зовнішній диск, флешка, мережева тека).</summary>
    public string Path { get; set; } = "";
}

/// <summary>Налаштування програми. Копія (без локальних шляхів до сховища) зберігається зашифрованою в самому сховищі.</summary>
public sealed class AppSettings
{
    public List<SourceSetting> Sources { get; set; } = [];
    public RetentionPolicy Retention { get; set; } = new();
    public ScheduleSetting Schedule { get; set; } = new();
    public GuardSetting Guard { get; set; } = new();
    /// <summary>Шлях — локальний для цього ПК; у копії налаштувань у сховищі він теж є, але на іншому ПК просто не знайдеться.</summary>
    public MirrorSetting Mirror { get; set; } = new();
    /// <summary>Теки інших ПК, які з'являються й тут.</summary>
    public ReceiveSetting Receive { get; set; } = new();
    public AutoDiscoverSetting AutoDiscover { get; set; } = new();
    public UpdateSetting Updates { get; set; } = new();
    public AppearanceSetting Appearance { get; set; } = new();
    /// <summary>0 — за кількістю ядер.</summary>
    public int Threads { get; set; }

    public static readonly IReadOnlyDictionary<SourceProfile, string[]> ProfileExcludes = new Dictionary<SourceProfile, string[]>
    {
        [SourceProfile.Documents] = [],
        [SourceProfile.Code] = ["node_modules", "target", "bin", "obj", ".venv", "venv", "__pycache__", ".gradle", ".next", ".pytest_cache", ".mypy_cache", ".vs"],
        // Агент: розмови, пам'ять, скіли й налаштування — так; плагіни, кеші, пісочниці, тимчасове і файли входу — ні.
        // «*.lock» — позначки «файл зайнятий» (.sqlite-maintenance.lock, thread-writer-locks/…): агент тримає їх заблокованими,
        // тож бекап на них падав би щоразу, а відновлений старий замок ще й заважав би агенту. ЛИШЕ тут:
        // у профілі Code «*.lock» — це Cargo.lock, yarn.lock, poetry.lock, без яких проєкт не збереться.
        [SourceProfile.Agent] = ["plugins", "cache", ".sandbox-bin", "browser", ".credentials.json", "auth.json", "*.lock",
                                 ".tmp", "tmp", ".sandbox", ".sandbox-secrets", "shell-snapshots", "session-env"],
    };

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(this, Json);
    public static AppSettings Parse(byte[] data) => JsonSerializer.Deserialize<AppSettings>(data, Json) ?? new AppSettings();
    public AppSettings Clone() => Parse(Serialize());

    /// <summary>
    /// Початковий список тек для нового сховища. Береться з ЛОКАЛЬНОГО файлу (JSON-масив SourceSetting),
    /// якого немає в репозиторії: які саме теки зберігаються — приватна справа власника ПК.
    /// Додаються лише теки, що існують. Немає файлу — список порожній, теки додаються на сторінці «Мої файли».
    /// </summary>
    public static AppSettings CreateDefault(string? candidatesFile = null)
    {
        var s = new AppSettings();
        if (candidatesFile is null || !File.Exists(candidatesFile)) return s;
        var list = JsonSerializer.Deserialize<List<SourceSetting>>(File.ReadAllBytes(candidatesFile), Json)
                   ?? throw new InvalidDataException("Порожній файл початкових тек: " + candidatesFile);
        foreach (var src in list)
        {
            src.Path = Environment.ExpandEnvironmentVariables(src.Path);
            if (Directory.Exists(src.Path) || File.Exists(src.Path)) s.Sources.Add(src);
        }
        return s;
    }
}
