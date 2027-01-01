using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Skhovok.Core.Backup;
using Skhovok.Core.Repo;
using Skhovok.Core.Restore;
using Skhovok.Core.Settings;

namespace Skhovok.App;

/// <summary>
/// MCP-сервер (Model Context Protocol, stdio): <c>Skhovok.exe mcp</c>. Дає агентам (Claude, Grok) бачити стан бекапів,
/// версії й файли в них, запускати бекап і перевірку, відновлювати в порожню теку і керувати списком «Мої файли».
///
/// Протокол — офіційний SDK ModelContextProtocol.Core: він говорить і ревізією 2026-07-28 (server/discover, версія
/// в кожному запиті), і старим рукостисканням initialize. Своє тут — лише інструменти (<see cref="McpTools"/>).
///
/// Чого НЕ дає свідомо: пароля, ключа відновлення і майстер-ключа; видалення версій і чистки; відновлення поверх
/// наявних файлів. Сховище відкривається тим самим збереженим ключем (DPAPI), що й бекап за розкладом, — тобто
/// лише під цим користувачем Windows на цьому ПК. stdout — лише протокол; журнал — у файл (Log), не в консоль.
/// </summary>
internal static class McpCommand
{
    public static int Run()
    {
        Log.Write($"MCP-сервер запущено (версія {AppInfo.Version})." + (PackageEscape.Warning is { } w ? " " + w : ""));
        McpTools.Notice = PackageEscape.AdoptPrivateCopies();
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var m in typeof(McpTools).GetMethods(BindingFlags.Public | BindingFlags.Static))
            if (m.GetCustomAttribute<McpServerToolAttribute>() is not null)
                tools.Add(McpServerTool.Create(m, (object?)null));
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "skhovok", Title = "Сховок", Version = AppInfo.Version },
            ServerInstructions =
                "Сховок — зашифровані бекапи цього ПК на Google Drive. Спершу status. Довгі операції (backup, check) йдуть " +
                "окремим процесом — результат дивись у status і log. Відновлення — лише в порожню або нову теку. " +
                "Список «Мої файли» змінюй лише на прохання людини.",
            ToolCollection = tools,
        };
        // SDK на невірні аргументи відповідає лише «An error occurred invoking …» — модель з цього не зрозуміє, що
        // виправити. Тому аргументи звіряються зі схемою заздалегідь, і відмова пояснює, чого бракує.
        options.Filters.Request.CallToolFilters.Add(next => (ctx, ct) =>
            ctx.MatchedPrimitive is McpServerTool t && McpTools.CheckArguments(t.ProtocolTool, ctx.Params?.Arguments) is { } refusal
                ? ValueTask.FromResult(refusal)
                : next(ctx, ct));
        try
        {
            // Запущено зовні пакета — потоки першого процесу, якого запустив агент.
            ITransport transport = PackageEscape.Streams is { } s
                ? new StreamServerTransport(s.In, s.Out, "skhovok", null)
                : new StdioServerTransport(options, null);
            var server = McpServer.Create(transport, options);
            try { server.RunAsync().GetAwaiter().GetResult(); }
            finally { server.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("MCP-сервер: " + ex);
            return 1;
        }
        finally
        {
            McpTools.Close();
            Log.Write("MCP-сервер зупинено.");
        }
    }
}

/// <summary>
/// Інструменти MCP. Кожен повертає <see cref="CallToolResult"/> сам: зрозуміла причина відмови йде агенту як
/// isError (щоб він міг виправитись), а не загальне «помилка виклику». Виклики — по одному: Claude Code запускає
/// інструменти з readOnlyHint паралельно, а відкрите сховище не розраховане на одночасні читання з кількох потоків.
/// </summary>
[McpServerToolType]
internal static class McpTools
{
    static readonly Lock Gate = new();
    static Session? _session;
    /// <summary>Що сервер зробив при запуску і про що варто знати людині (показує status).</summary>
    internal static string? Notice;

    internal static void Close()
    {
        lock (Gate) { _session?.Dispose(); _session = null; }
    }

    static CallToolResult Run(string tool, Func<string> body)
    {
        string text;
        bool isError = false;
        lock (Gate)
        {
            try
            {
                // Стан приватний: «Додано» було б неправдою, а бекап пішов би за чужим списком.
                if (PackageEscape.Warning is { } w)
                {
                    if (tool is "add_source" or "update_source" or "remove_source" or "backup")
                        throw new InvalidOperationException(w + " Тому нічого не зроблено: хай людина зробить це у вікні Сховка.");
                    text = body() + (tool is "status" or "sources" or "log" or "check" ? "\n⚠ " + w : "");
                }
                else text = body();
            }
            catch (OperationCanceledException) { text = "Скасовано."; isError = true; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException
                                           or InvalidDataException or Core.Crypto.TamperedException or HttpRequestException)
            {
                text = "Не вдалося: " + ex.Message;
                isError = true;
            }
            catch (Exception ex)
            {
                Log.Write($"MCP {tool}: " + ex);
                text = "Внутрішня помилка Сховка: " + ex.Message + " (подробиці — у журналі).";
                isError = true;
            }
        }
        return new CallToolResult { Content = [new TextContentBlock { Text = text }], IsError = isError };
    }

    /// <summary>Звірка аргументів зі схемою інструмента: невідомі імена, пропущені обовʼязкові, тип значення. null — усе гаразд.</summary>
    internal static CallToolResult? CheckArguments(Tool tool, IDictionary<string, JsonElement>? args)
    {
        var schema = tool.InputSchema;
        var props = schema.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
        var known = props.ValueKind == JsonValueKind.Object ? props.EnumerateObject().Select(x => x.Name).ToList() : [];
        var allowed = known.Count == 0 ? "аргументів немає" : "можна: " + string.Join(", ", known);
        var problems = new List<string>();
        args ??= new Dictionary<string, JsonElement>();
        foreach (var name in args.Keys.Where(k => !known.Contains(k)))
            problems.Add($"невідомий аргумент «{name}»");
        if (schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
            foreach (var r in req.EnumerateArray().Select(x => x.GetString()!).Where(r => !args.ContainsKey(r)))
                problems.Add($"бракує обовʼязкового «{r}»");
        foreach (var (name, value) in args)
        {
            if (!known.Contains(name) || !props.GetProperty(name).TryGetProperty("type", out var type)) continue;
            var types = type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(x => x.GetString()).ToList() : [type.GetString()];
            var fits = value.ValueKind switch
            {
                JsonValueKind.Null => types.Contains("null"),
                JsonValueKind.String => types.Contains("string"),
                JsonValueKind.True or JsonValueKind.False => types.Contains("boolean"),
                JsonValueKind.Number => types.Contains("number") || types.Contains("integer") && value.TryGetInt32(out _),
                _ => types.Contains("object") || types.Contains("array"),
            };
            if (!fits) problems.Add($"«{name}» має бути {string.Join(" або ", types.Where(t => t != "null").Select(TypeName))}, а прийшло {(value.ValueKind == JsonValueKind.String ? $"«{value.GetString()}»" : value.GetRawText())}");
        }
        if (problems.Count == 0) return null;
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = $"Не вдалося: {string.Join("; ", problems)} ({allowed})." }],
            IsError = true,
        };

        static string TypeName(string? t) => t switch
        {
            "integer" => "цілим числом",
            "number" => "числом",
            "boolean" => "true/false",
            "string" => "рядком",
            _ => t ?? "?",
        };
    }

    const string VersionArg = "Версія: повне ім'я з versions, його початок (напр. «20261213-1456») або «latest». Типово — найновіша версія цього ПК.";

    [McpServerTool(Name = "status", Title = "Стан бекапів", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Стан: останній бекап і результат, наступний за розкладом, тривога сторожа від шифрувальників, повна перевірка, друга копія, скільки версій і чи йде зараз операція. Почни з нього.")]
    public static CallToolResult Status() => Run("status", StatusText);

    [McpServerTool(Name = "log", Title = "Журнал", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Останні рядки журналу Сховка: бекапи, перевірки, помилки, дії агентів.")]
    public static CallToolResult LogTail([Description("Скільки рядків (1–500).")] int lines = 60) =>
        Run("log", () => LogText(Math.Clamp(lines, 1, 500)));

    [McpServerTool(Name = "versions", Title = "Версії", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Усі версії (знімки) у сховищі: ім'я, час, ПК, файлів, обсяг, помилки.")]
    public static CallToolResult Versions() => Run("versions", VersionsText);

    [McpServerTool(Name = "files", Title = "Файли версії", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Файли однієї версії з розміром і датою зміни. query — частина шляху («Тека/акт») або шаблон імені («*.docx»).")]
    public static CallToolResult Files(
        [Description(VersionArg)] string? version = null,
        [Description("Фільтр шляху; порожньо — усі файли.")] string? query = null,
        [Description("Скільки рядків (1–2000).")] int limit = 200) =>
        Run("files", () => FilesText(Clean(version), Clean(query), Math.Clamp(limit, 1, 2000)));

    [McpServerTool(Name = "search", Title = "Пошук у версіях", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("У яких версіях є файл: частина шляху або шаблон імені («*.pdf»).")]
    public static CallToolResult Search(
        [Description("Що шукати.")] string query,
        [Description("Скільки рядків на версію (1–200).")] int limit = 20) =>
        Run("search", () => SearchText(Clean(query) ?? "", Math.Clamp(limit, 1, 200)));

    [McpServerTool(Name = "diff", Title = "Що змінилось", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Порівняння двох версій: додано, змінено (за хешем), видалено. Типово — дві останні версії цього ПК.")]
    public static CallToolResult Diff(
        [Description("Старіша версія. " + VersionArg)] string? from = null,
        [Description("Новіша версія. " + VersionArg)] string? to = null,
        [Description("Скільки рядків змін (1–1000).")] int limit = 100) =>
        Run("diff", () => DiffText(Clean(from), Clean(to), Math.Clamp(limit, 1, 1000)));

    [McpServerTool(Name = "sources", Title = "Що зберігати", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Список тек і файлів, що йдуть у бекап, їхні профілі і чи існують вони на диску.")]
    public static CallToolResult Sources() => Run("sources", SourcesText);

    [McpServerTool(Name = "add_source", Title = "Додати в бекап", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Додати теку або файл у «Мої файли» (лише на прохання людини). Профіль: documents — усе; code — без node_modules, bin, obj та ін.; agent — без кешів і файлів входу.")]
    public static CallToolResult AddSource(
        [Description("Повний шлях до теки або файлу.")] string path,
        [Description("Назва теки у версіях; типово — ім'я теки.")] string? name = null,
        [Description("documents | code | agent.")] string profile = "documents",
        [Description(ExcludesArg)] string[]? excludes = null,
        [Description(GitHubArg)] bool github = false) =>
        Run("add_source", () => AddSourceText(path, Clean(name), Clean(profile), excludes, github));

    const string ExcludesArg = "Винятки: ім'я файлу чи теки («*.iso», «artifacts») або шлях від теки джерела («vendor/big*»).";
    const string GitHubArg = "true — проєкти git, які є на GitHub, зберігати посиланням: адреса, коміти поза GitHub, змінені файли й файли поза git; " +
                             "решту дасть GitHub. Чи є проєкт на GitHub, звіряється під час кожного бекапу; за будь-якого сумніву він зберігається цілком (причина — в log).";

    [McpServerTool(Name = "update_source", Title = "Змінити джерело", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Змінити теку, яка вже є в «Моїх файлах», не прибираючи її: винятки, профіль, увімкнено чи ні, посилання на GitHub. Чого не вказано — не змінюється. Виняток прибирає файли з нових версій, тож лише на прохання людини. Діє з наступного бекапу.")]
    public static CallToolResult UpdateSource(
        [Description("Шлях або назва зі списку sources.")] string source,
        [Description("Додати винятки до наявних. " + ExcludesArg)] string[]? add_excludes = null,
        [Description("Прибрати ці винятки (як їх показує sources).")] string[]? remove_excludes = null,
        [Description("Замінити весь список винятків; [] — прибрати всі. Не разом з add_excludes і remove_excludes.")] string[]? excludes = null,
        [Description("documents | code | agent.")] string? profile = null,
        [Description("false — не зберігати цю теку, лишивши її в списку.")] bool? enabled = null,
        [Description(GitHubArg)] bool? github = null) =>
        Run("update_source", () => UpdateSourceText(source, excludes, add_excludes, remove_excludes, Clean(profile), enabled, github));

    [McpServerTool(Name = "remove_source", Title = "Прибрати з бекапу", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Прибрати теку чи файл з «Моїх файлів»: нові бекапи її більше не міститимуть (самі файли й уже зроблені версії не чіпаються; автопошук не поверне). Лише на прохання людини.")]
    public static CallToolResult RemoveSource([Description("Шлях або назва зі списку sources.")] string source) =>
        Run("remove_source", () => RemoveSourceText(source));

    [McpServerTool(Name = "backup", Title = "Зробити бекап", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Запустити бекап зараз окремим процесом (як кнопка у вікні). Повертається одразу; хід і результат — у status і log.")]
    public static CallToolResult Backup() => Run("backup", () => StartDetached("backup"));

    [McpServerTool(Name = "check", Title = "Перевірити сховище", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Перевірка сховища окремим процесом: швидка (чи все записане на місці) або повна (розшифрувати й звірити кожен файл усіх версій — довго). Результат — у status і log.")]
    public static CallToolResult Check([Description("Повна перевірка.")] bool full = false) =>
        Run("check", () => StartDetached(full ? "check --full" : "check"));

    [McpServerTool(Name = "restore", Title = "Відновити", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Відновити файли з версії в ПОРОЖНЮ або нову теку (поверх наявного — ніколи). Кожен файл звіряється за Купиною-512.")]
    public static CallToolResult Restore(
        [Description("Повний шлях до порожньої або ще не створеної теки.")] string target,
        [Description(VersionArg)] string? version = null,
        [Description("Точний шлях файлу або теки у версії, як його показує files («Документи/звіти» — уся тека); порожньо — усе.")] string? filter = null,
        CancellationToken ct = default) =>
        Run("restore", () => RestoreText(target, Clean(version), Clean(filter) ?? "", ct));

    [McpServerTool(Name = "assemble", Title = "Зібрати проєкти з GitHub", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Після restore: зібрати проєкти, збережені посиланням на GitHub (теки _skhovok-git), — клонувати, повернути коміти, гілки й stash із копії і покласти файли, яких бракує. Відновлених файлів не перезаписує. Потрібні інтернет, Git і доступ до репозиторіїв.")]
    public static CallToolResult Assemble(
        [Description("Повний шлях до відновленої теки: сам проєкт або будь-яка тека вище.")] string folder,
        CancellationToken ct = default) =>
        Run("assemble", () =>
        {
            var r = AssembleCommand.All(folder, interactive: false, _ => { }, ct);
            return r.Failed == 0 ? r.Text : throw new InvalidOperationException($"зібрано {r.Done}, не зібрано {r.Failed}.\n{r.Text}");
        });

    // ───────────── реалізація ─────────────

    static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Сховище відкривається один раз на життя сервера, збереженим ключем; перелік файлів оновлюється перед кожним читанням.</summary>
    static Session Open()
    {
        _session ??= Session.TryResume(LocalState.Load())
            ?? throw new InvalidOperationException("Сховище не налаштоване або ключ не збережено на цьому ПК. Людині треба відкрити Сховок і увійти з галочкою «Не питати пароль на цьому комп'ютері».");
        _session.Repo.Storage.Refresh();
        return _session;
    }

    static string Resolve(Repository repo, string? version)
    {
        var names = Snapshot.List(repo);
        if (names.Count == 0) throw new InvalidOperationException("У сховищі ще немає жодної версії.");
        if (version is null || version.Equals("latest", StringComparison.OrdinalIgnoreCase)) return Origins.LatestOf(repo, Origin.Here) ?? names[^1];
        if (names.Contains(version)) return version;
        var hits = names.Where(n => n.StartsWith(version, StringComparison.OrdinalIgnoreCase)).ToList();
        return hits.Count switch
        {
            1 => hits[0],
            0 => throw new ArgumentException($"Немає версії «{version}». Є: {string.Join(", ", names)}."),
            _ => throw new ArgumentException($"«{version}» підходить до кількох версій: {string.Join(", ", hits)}."),
        };
    }

    static string When(DateTime utc) => utc.ToLocalTime().ToString("dd.MM.yyyy HH:mm");

    static string StatusText()
    {
        var sb = new StringBuilder();
        var local = LocalState.Load();
        var settings = LocalState.LoadSettings() ?? new AppSettings();
        var where = local.RepoPath.Length == 0 ? "не налаштоване"
            : StorageLocation.IsDrive(local.RepoPath) ? "Google Drive, Мій диск/" + Core.Storage.GoogleDriveStorage.RootNameOf(local.RepoPath)
            : local.RepoPath;
        sb.AppendLine($"Сховок {AppInfo.Version}. Сховище: {where}.");
        if (Notice is not null) sb.AppendLine(Notice);
        sb.AppendLine(local.LastRunUtc is { } t
            ? $"Остання операція: {local.LastRunKind}, {When(t)} — {(local.LastRunOk ? "успішно" : "З ПОМИЛКОЮ")}: {local.LastRunSummary}"
            : "Операцій ще не було.");
        sb.AppendLine(local.LastBackupOk() is { } ok ? $"Останній бекап, що дійшов до знімка: {When(ok)}." : "Вдалого бекапу ще не було.");
        var sched = settings.Schedule;
        sb.AppendLine(Scheduler.IsEnabled()
            ? $"Розклад: {sched.Describe()}; наступний — {sched.NextSlot(DateTime.Now):dd.MM.yyyy HH:mm}; " +
              (sched.BackupDue(local.LastBackupOk()?.ToLocalTime(), DateTime.Now) ? "бекап ПРОСТРОЧЕНО (наздожене при першій нагоді)." : "не прострочено.")
            : "Розклад вимкнено — бекапи лише вручну.");
        sb.AppendLine($"Що зберігати: увімкнено {settings.Sources.Count(s => s.Enabled)} з {settings.Sources.Count} (деталі — sources).");
        try
        {
            var s = Open();
            var id = s.Repo.Config.RepoId;
            if (s.ActiveGuard is { } g)
                sb.AppendLine($"⚠ ТРИВОГА СТОРОЖА ({When(g.TimeUtc)}): {g.Summary}. Чистку зупинено, доки людина не перегляне зміни на «Головній».");
            sb.AppendLine(local.LastFullCheck(id) is { } fc ? $"Повна перевірка: {When(fc)}." : "Повної перевірки ще не було.");
            if (settings.Mirror.Enabled)
                sb.AppendLine($"Друга копія: {settings.Mirror.Path}, " + (s.LastMirror is { } m ? $"оновлено {When(m)}." : "ще не оновлювалась."));
            foreach (var i in settings.Receive.Items.Where(i => i.Enabled))
            {
                var st = s.ReceiveStatus(i);
                sb.AppendLine($"Отримується «{i.Source}» з ПК {i.Origin.Title} у {i.Path}: " +
                              (st.LastUtc is { } lu ? $"{When(lu)} — {(st.LastOk ? "гаразд" : "НЕ ВСЕ")}, {st.LastSummary}." : "ще не отримували."));
            }
            var names = Snapshot.List(s.Repo);
            sb.AppendLine(names.Count > 0 ? $"Версій у сховищі: {names.Count}, найновіша — {names[^1]}." : "Версій у сховищі ще немає.");
            sb.AppendLine(OperationRunning(id) ? "Зараз іде операція зі сховищем (бекап, перевірка чи відновлення)." : "Зараз жодна операція не йде.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or InvalidDataException)
        {
            sb.AppendLine("Сховище зараз не відкривається: " + ex.Message);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Та сама іменована мʼютекс, якою Session не пускає дві операції разом.</summary>
    static bool OperationRunning(string repoId)
    {
        using var m = new Mutex(false, @"Local\Skhovok-" + repoId);
        try
        {
            if (!m.WaitOne(0)) return true;
            m.ReleaseMutex();
            return false;
        }
        catch (AbandonedMutexException) { m.ReleaseMutex(); return false; }
    }

    static string LogText(int lines)
    {
        var files = Directory.Exists(LocalState.LogDir)
            ? Directory.GetFiles(LocalState.LogDir, "*.log").Order(StringComparer.Ordinal).TakeLast(2).ToList()
            : [];
        if (files.Count == 0) return "Журнал порожній.";
        var all = new List<string>();
        foreach (var f in files)
        {
            using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(fs);
            while (r.ReadLine() is { } l) all.Add(l);
        }
        return string.Join('\n', all.TakeLast(lines));
    }

    static string VersionsText()
    {
        var s = Open();
        var names = Snapshot.List(s.Repo);
        if (names.Count == 0) return "У сховищі ще немає версій.";
        var sb = new StringBuilder($"Версій: {names.Count}\n");
        foreach (var n in names)
        {
            var v = Snapshot.Load(s.Repo, n);
            sb.AppendLine($"{n}  {When(v.TimeUtc)}  {v.Host}  файлів {v.FileCount:N0}, {Format.Bytes(v.TotalBytes)}, нових {Format.Bytes(v.NewBytes)}" +
                          (v.Errors.Count > 0 ? $", ПОМИЛОК {v.Errors.Count}" : "") + $"  (Сховок {v.ProgramVersion.Split('+')[0]})");
        }
        return sb.ToString().TrimEnd();
    }

    static string FilesText(string? version, string? query, int limit)
    {
        var s = Open();
        var v = Snapshot.Load(s.Repo, Resolve(s.Repo, version));
        var match = query is null ? (_ => true) : PathMatch.Create(query);
        var hits = v.Entries.Where(e => e.Type == EntryType.File && match(e.Path)).ToList();
        var sb = new StringBuilder($"Версія {v.Name} ({When(v.TimeUtc)}): знайдено {hits.Count:N0}" + (hits.Count > limit ? $", показано {limit}" : "") + "\n");
        foreach (var e in hits.Take(limit)) sb.AppendLine($"{e.Path}  {Format.Bytes(e.Size)}  змінено {When(e.ModifiedUtc)}");
        return sb.ToString().TrimEnd();
    }

    static string SearchText(string query, int limit)
    {
        if (query.Length == 0) throw new ArgumentException("Порожній запит.");
        var s = Open();
        var match = PathMatch.Create(query);
        var sb = new StringBuilder();
        foreach (var n in Snapshot.List(s.Repo))
        {
            var v = Snapshot.Load(s.Repo, n);
            var hits = v.Entries.Where(e => e.Type == EntryType.File && match(e.Path)).ToList();
            sb.AppendLine($"{n} ({When(v.TimeUtc)}): {hits.Count:N0}");
            foreach (var e in hits.Take(limit)) sb.AppendLine($"   {e.Path}  {Format.Bytes(e.Size)}  змінено {When(e.ModifiedUtc)}");
        }
        return sb.Length == 0 ? "У сховищі ще немає версій." : sb.ToString().TrimEnd();
    }

    static string DiffText(string? from, string? to, int limit)
    {
        var s = Open();
        var newer = Resolve(s.Repo, to);
        var older = from is not null ? Resolve(s.Repo, from)
            : Origins.Previous(s.Repo, newer) ?? throw new InvalidOperationException("Немає старішої версії того самого ПК для порівняння.");
        var d = SnapshotDiff.Compare(Snapshot.Load(s.Repo, older), Snapshot.Load(s.Repo, newer));
        var sb = new StringBuilder($"{older} → {newer}: додано {d.Added:N0}, змінено {d.Changed:N0}, видалено {d.Removed:N0}, без змін {d.Unchanged:N0}.\n");
        foreach (var c in d.Changes.Take(limit))
            sb.AppendLine($"{c.Kind switch { ChangeKind.Added => "+", ChangeKind.Removed => "-", _ => "~" }} {c.Path}");
        if (d.Changes.Count > limit) sb.AppendLine($"… і ще {d.Changes.Count - limit:N0}");
        return sb.ToString().TrimEnd();
    }

    static AppSettings LoadSettings() =>
        LocalState.LoadSettings() ?? throw new InvalidOperationException("Налаштувань ще немає — людині треба один раз відкрити Сховок.");

    static string SourcesText()
    {
        var settings = LoadSettings();
        if (settings.Sources.Count == 0) return "Список порожній — нічого не зберігається.";
        var sb = new StringBuilder();
        foreach (var x in settings.Sources)
        {
            var exists = Directory.Exists(x.Path) ? "тека" : File.Exists(x.Path) ? "файл" : "НЕМАЄ НА ДИСКУ";
            sb.AppendLine($"{(x.Enabled ? "[x]" : "[ ]")} {x.Name} = {x.Path}  ({exists}, профіль {x.Profile.ToString().ToLowerInvariant()}" +
                          (x.ExtraExcludes.Count > 0 ? $", винятки: {string.Join("; ", x.ExtraExcludes)}" : "") +
                          (x.GitHubLinks ? ", проєкти з GitHub — лише посилання" : "") + ")");
        }
        sb.Append($"Автопошук тек агентів і Obsidian: {(settings.AutoDiscover.Enabled ? "увімкнено" : "вимкнено")}.");
        return sb.ToString();
    }

    /// <summary>Тека з ключем і журналами та локальне сховище — у бекап не додаються.</summary>
    static string AddSourceText(string path, string? name, string? profile, string[]? excludes, bool github)
    {
        var prof = ProfileOf(profile) ?? SourceProfile.Documents;
        var forbidden = Session.ServiceFolders(LocalState.Load()).ToList();
        // Під замком на свіжій версії: вікно чи бекап з автопошуком могли щойно записати своє.
        var src = LocalState.EditSettings(s =>
        {
            var added = SourceEditor.Add(s, path, name, prof, forbidden);
            return excludes is { Length: > 0 } || github ? SourceEditor.Update(s, added.Path, addExcludes: excludes, gitHubLinks: github ? true : null).After : added;
        }).Result;
        Log.Write($"Агент (MCP) додав у «Мої файли»: «{src.Name}» = {src.Path} ({Describe(src)}).");
        return $"Додано: «{src.Name}» = {src.Path}, {Describe(src)}. Потрапить у наступний бекап.";
    }

    static SourceProfile? ProfileOf(string? profile) => profile?.ToLowerInvariant() switch
    {
        null => null,
        "documents" => SourceProfile.Documents,
        "code" => SourceProfile.Code,
        "agent" => SourceProfile.Agent,
        _ => throw new ArgumentException($"Невідомий профіль «{profile}»: documents, code або agent."),
    };

    static string Describe(SourceSetting s) =>
        (s.Enabled ? "" : "вимкнено, ") + $"профіль {s.Profile.ToString().ToLowerInvariant()}, винятки: {(s.ExtraExcludes.Count == 0 ? "немає" : string.Join("; ", s.ExtraExcludes))}" +
        (s.GitHubLinks ? ", проєкти з GitHub — лише посилання" : "");

    static string UpdateSourceText(string source, string[]? excludes, string[]? add, string[]? remove, string? profile, bool? enabled, bool? github)
    {
        var prof = ProfileOf(profile);
        var (before, after) = LocalState.EditSettings(s => SourceEditor.Update(s, source, excludes, add, remove, prof, enabled, github)).Result;
        if (before.Same(after)) return $"«{after.Name}» уже так налаштовано: {Describe(after)}.";
        Log.Write($"Агент (MCP) змінив у «Моїх файлах» «{after.Name}» = {after.Path}: було — {Describe(before)}; стало — {Describe(after)}.");
        return $"Змінено «{after.Name}» = {after.Path}.\nБуло: {Describe(before)}.\nСтало: {Describe(after)}.\nДіє з наступного бекапу; уже зроблені версії не змінились.";
    }

    static string RemoveSourceText(string source)
    {
        var src = LocalState.EditSettings(s => SourceEditor.Remove(s, source)).Result;
        Log.Write($"Агент (MCP) прибрав з «Моїх файлів»: «{src.Name}» = {src.Path}.");
        return $"Прибрано зі списку: «{src.Name}» = {src.Path}. Файли на диску і вже зроблені версії не чіпались.";
    }

    static string StartDetached(string command)
    {
        var s = Open();
        if (OperationRunning(s.Repo.Config.RepoId))
            return "Зараз уже йде операція зі сховищем — нову не запускаю. Дивись status і log.";
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = UpdateFlow.InstallDir };
        foreach (var a in command.Split(' ')) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Windows не запустив процес Сховка.");
        Log.Write($"Агент (MCP) запустив: {command} (PID {p.Id}).");
        return $"Запущено «{command}» окремим процесом (PID {p.Id}). Хід і результат — у status і log.";
    }

    static string RestoreText(string target, string? version, string filter, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(target)) throw new ArgumentException($"Потрібен повний шлях до теки, а не «{target}».");
        var to = Path.GetFullPath(target);
        if (Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any())
            throw new ArgumentException($"Тека {to} не порожня — відновлюю лише в порожню або нову теку.");
        if (File.Exists(to)) throw new ArgumentException($"{to} — це файл, а потрібна тека.");
        var s = Open();
        var snap = Snapshot.Load(s.Repo, Resolve(s.Repo, version));
        var r = s.Restore(snap, to, filter, ExistingFileMode.Skip, new BackupProgress(), ct);
        var sb = new StringBuilder($"Відновлено з версії {snap.Name} ({When(snap.TimeUtc)}) у {to}: файлів {r.Files:N0}, {Format.Bytes(r.Bytes)}, помилок {r.Errors.Count}.");
        if (r.Files == 0 && filter.Length > 0) sb.Append($" Фільтру «{filter}» не відповідає жоден файл — перевір шлях через files.");
        foreach (var e in r.Errors.Take(50)) sb.Append($"\nПОМИЛКА: {e.Path}: {e.Message}");
        if (Core.Git.GitAssembler.Find(to) is { Count: > 0 } links)
            sb.Append($"\nПроєктів, збережених посиланням на GitHub: {links.Count}. Щоб дістати їх цілими, виклич assemble з folder = {to}");
        return sb.ToString();
    }
}
