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
    public string Path { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public SourceProfile Profile { get; set; } = SourceProfile.Documents;
    /// <summary>Додаткові винятки: ім'я теки/файлу (можна з * і ?) або шлях від кореня джерела з «/».</summary>
    public List<string> ExtraExcludes { get; set; } = [];
}

public sealed class RetentionPolicy
{
    public int KeepLast { get; set; } = 3;
    public int KeepDaily { get; set; } = 7;
    public int KeepWeekly { get; set; } = 4;
    public int KeepMonthly { get; set; } = 6;
}

public sealed class ScheduleSetting
{
    public bool Enabled { get; set; }
    public string Time { get; set; } = "21:00";
}

/// <summary>Налаштування програми. Копія (без локальних шляхів до сховища) зберігається зашифрованою в самому сховищі.</summary>
public sealed class AppSettings
{
    public List<SourceSetting> Sources { get; set; } = [];
    public RetentionPolicy Retention { get; set; } = new();
    public ScheduleSetting Schedule { get; set; } = new();
    /// <summary>0 — за кількістю ядер.</summary>
    public int Threads { get; set; }

    public static readonly IReadOnlyDictionary<SourceProfile, string[]> ProfileExcludes = new Dictionary<SourceProfile, string[]>
    {
        [SourceProfile.Documents] = [],
        [SourceProfile.Code] = ["node_modules", "target", "bin", "obj", ".venv", "venv", "__pycache__", ".gradle", ".next", ".pytest_cache", ".mypy_cache", ".vs"],
        [SourceProfile.Agent] = ["plugins", "cache", ".sandbox-bin", "browser", ".credentials.json", "auth.json", "auth.json.lock", "auth.lock"],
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
    /// Додаються лише теки, що існують. Немає файлу — список порожній, теки додаються у вкладці «Що зберігати».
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
            if (Directory.Exists(src.Path)) s.Sources.Add(src);
        }
        return s;
    }
}
