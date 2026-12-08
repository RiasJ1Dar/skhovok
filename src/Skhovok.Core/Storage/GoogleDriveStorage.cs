using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Skhovok.Core.Storage;

/// <summary>Сховище, яке знає контрольну суму файлу, пораховану на боці сервера (без завантаження файлу).</summary>
public interface IRemoteChecksums
{
    /// <summary>MD5 файлу, як його порахував сервер (шістнадцяткові великими), або null, якщо файлу немає.</summary>
    string? RemoteMd5(string path);
    string RemoteName { get; }
}

/// <summary>Звідки взяти чинний access-токен (OAuth). Оновлює його сам, коли той спливає.</summary>
public interface IAccessTokenSource
{
    string GetAccessToken(bool forceRefresh = false);
}

/// <summary>
/// Сховище прямо в Google Drive через REST API v3 — без Google Drive для ПК і без локального кешу.
/// Структура тек та сама, що й у <see cref="FolderStorage"/> (packs/ab/….pack тощо) усередині однієї кореневої теки,
/// тож сховище можна скачати з drive.google.com і відкрити як звичайну теку.
/// Доступ — область drive.file: Сховок бачить і змінює ЛИШЕ файли, які створив сам.
/// Після кожного завантаження md5Checksum, порахований Google, звіряється з локальним — розбіжність = помилка запису.
/// </summary>
public sealed class GoogleDriveStorage : IStorage, IRemoteChecksums, IDisposable
{
    public const string Scheme = "gdrive://";
    const string FolderMime = "application/vnd.google-apps.folder";
    const string Fields = "id,name,parents,mimeType,size,md5Checksum,modifiedTime";
    const int MultipartLimit = 5 * 1024 * 1024;
    const int ChunkSize = 8 * 1024 * 1024; // кратне 256 КіБ — вимога resumable upload

    private sealed record Entry(string Id, long Size, string Md5, DateTime Modified);

    private readonly HttpClient _http;
    private readonly IAccessTokenSource _tokens;
    private readonly Uri _api;
    private readonly string _rootName;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _folders = new(StringComparer.Ordinal); // "" = корінь сховища
    private readonly SemaphoreSlim _folderCreate = new(1, 1);

    /// <summary>Скільки разів повторювати запит при 429/5xx і обриві мережі.</summary>
    public int MaxAttempts { get; init; } = 6;
    public TimeSpan RetryBase { get; init; } = TimeSpan.FromSeconds(1);

    /// <param name="rootName">Тека сховища в «Мій диск» (створюється, якщо її немає).</param>
    /// <param name="apiBase">https://www.googleapis.com/ або адреса тестового сервера.</param>
    public GoogleDriveStorage(IAccessTokenSource tokens, string rootName, Uri? apiBase = null, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(rootName) || rootName.Contains('/')) throw new ArgumentException("Назва теки Google Drive без «/».");
        _tokens = tokens;
        _rootName = rootName;
        _api = apiBase ?? new Uri("https://www.googleapis.com/");
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromMinutes(10);
        Refresh();
    }

    public static bool IsLocation(string location) => location.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase);
    public static string RootNameOf(string location) => location[Scheme.Length..].Trim('/');

    public string Description => $"Google Drive: Мій диск/{_rootName}";
    /// <summary>Рядок місця сховища для налаштувань: «gdrive://Назва».</summary>
    public string Location => Scheme + _rootName;
    public string RemoteName => "Google Drive";

    // ───────────── перелік файлів ─────────────

    /// <summary>Перечитати перелік усіх файлів сховища з сервера (метадані, без вмісту).</summary>
    public void Refresh()
    {
        var rootId = FindOrCreateRoot();
        // Усі файли, видимі програмі (drive.file — лише її власні), одним переліком; дерево будуємо в пам'яті.
        var all = new List<JsonObject>();
        string? page = null;
        do
        {
            var url = $"drive/v3/files?spaces=drive&pageSize=1000&q={Uri.EscapeDataString("trashed=false")}&fields={Uri.EscapeDataString($"nextPageToken,files({Fields})")}"
                      + (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page));
            var res = SendJson(() => new HttpRequestMessage(HttpMethod.Get, new Uri(_api, url)));
            all.AddRange(res["files"]!.AsArray().Select(f => f!.AsObject()));
            page = res["nextPageToken"]?.GetValue<string>();
        } while (page is not null);

        var byParent = all.Where(f => f["parents"] is JsonArray { Count: > 0 })
                          .GroupBy(f => f["parents"]![0]!.GetValue<string>())
                          .ToDictionary(g => g.Key, g => g.ToList());
        var files = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var folders = new Dictionary<string, string>(StringComparer.Ordinal) { [""] = rootId };
        var stack = new Stack<(string Id, string Path)>([(rootId, "")]);
        while (stack.Count > 0)
        {
            var (id, path) = stack.Pop();
            foreach (var f in byParent.GetValueOrDefault(id, []))
            {
                var name = f["name"]!.GetValue<string>();
                var rel = path.Length == 0 ? name : path + "/" + name;
                if (f["mimeType"]!.GetValue<string>() == FolderMime) { folders[rel] = f["id"]!.GetValue<string>(); stack.Push((folders[rel], rel)); }
                else if (!files.TryAdd(rel, ToEntry(f)))
                    throw new IOException($"У Google Drive два файли з тим самим шляхом «{rel}» — сховище неоднозначне, розберіться вручну.");
            }
        }
        lock (_lock)
        {
            _files.Clear(); foreach (var kv in files) _files[kv.Key] = kv.Value;
            _folders.Clear(); foreach (var kv in folders) _folders[kv.Key] = kv.Value;
        }
    }

    private string FindOrCreateRoot()
    {
        var q = $"name='{_rootName.Replace("\\", "\\\\").Replace("'", "\\'")}' and mimeType='{FolderMime}' and 'root' in parents and trashed=false";
        var res = SendJson(() => new HttpRequestMessage(HttpMethod.Get, new Uri(_api, $"drive/v3/files?spaces=drive&q={Uri.EscapeDataString(q)}&fields=files(id)")));
        var found = res["files"]!.AsArray();
        if (found.Count > 1) throw new IOException($"У «Мій диск» кілька тек «{_rootName}», створених Сховком — залиште одну.");
        if (found.Count == 1) return found[0]!["id"]!.GetValue<string>();
        return CreateFolder(_rootName, "root");
    }

    private string CreateFolder(string name, string parentId)
    {
        var meta = new JsonObject { ["name"] = name, ["mimeType"] = FolderMime, ["parents"] = new JsonArray(parentId) };
        var res = SendJson(() => new HttpRequestMessage(HttpMethod.Post, new Uri(_api, "drive/v3/files?fields=id")) { Content = JsonBody(meta) });
        return res["id"]!.GetValue<string>();
    }

    private string EnsureFolder(string dir)
    {
        lock (_lock) if (_folders.TryGetValue(dir, out var id)) return id;
        _folderCreate.Wait(); // паралельні записи в одну нову теку не мають створити дві теки
        try { return EnsureFolderUnlocked(dir); }
        finally { _folderCreate.Release(); }
    }

    private string EnsureFolderUnlocked(string dir)
    {
        lock (_lock) if (_folders.TryGetValue(dir, out var id)) return id;
        var slash = dir.LastIndexOf('/');
        var parent = EnsureFolderUnlocked(slash < 0 ? "" : dir[..slash]);
        var created = CreateFolder(slash < 0 ? dir : dir[(slash + 1)..], parent);
        lock (_lock) _folders[dir] = created;
        return created;
    }

    private Entry Get(string path)
    {
        lock (_lock)
            return _files.TryGetValue(Norm(path), out var e) ? e : throw new FileNotFoundException("Немає в Google Drive: " + path, path);
    }

    private static string Norm(string path) => path.Replace('\\', '/').Trim('/');

    // ───────────── IStorage ─────────────

    public bool Exists(string path) { lock (_lock) return _files.ContainsKey(Norm(path)); }
    public long Size(string path) => Get(path).Size;
    public DateTime ModifiedUtc(string path) => Get(path).Modified;
    public string? RemoteMd5(string path) { lock (_lock) return _files.TryGetValue(Norm(path), out var e) ? e.Md5 : null; }

    public byte[] ReadAll(string path)
    {
        var e = Get(path);
        var data = SendBytes(() => new HttpRequestMessage(HttpMethod.Get, new Uri(_api, $"drive/v3/files/{e.Id}?alt=media")));
        if (data.Length == e.Size) return data;
        // Розмір із переліку міг застаріти: файл перезаписав інший процес чи ПК. Питаємо сервер про цей файл
        // зараз і приймаємо вміст, лише якщо збігаються і розмір, і MD5, пораховані Google.
        var fresh = ToEntry(SendJson(() => new HttpRequestMessage(HttpMethod.Get, new Uri(_api, $"drive/v3/files/{e.Id}?fields={Fields}"))));
        var md5 = Convert.ToHexString(MD5.HashData(data));
        if (data.Length != fresh.Size || !md5.Equals(fresh.Md5, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"{path}: завантажено {data.Length} байтів (MD5 {md5}), а Google Drive каже {fresh.Size} (MD5 {fresh.Md5}); у переліку було {e.Size}.");
        lock (_lock) _files[Norm(path)] = fresh;
        return data;
    }

    public byte[] ReadRange(string path, long offset, int length)
    {
        var e = Get(path);
        if (offset < 0 || offset + length > e.Size) throw new IOException($"{path}: діапазон {offset}+{length} поза розміром {e.Size}.");
        if (length == 0) return [];
        var data = SendBytes(() =>
        {
            var r = new HttpRequestMessage(HttpMethod.Get, new Uri(_api, $"drive/v3/files/{e.Id}?alt=media"));
            r.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
            return r;
        });
        if (data.Length != length) throw new IOException($"{path}: замість {length} байтів діапазону прийшло {data.Length}.");
        return data;
    }

    public void WriteAll(string path, ReadOnlySpan<byte> data, bool overwrite = false)
    {
        path = Norm(path);
        Entry? existing;
        lock (_lock) _files.TryGetValue(path, out existing);
        if (existing is not null && !overwrite) throw new IOException("Файл уже є в Google Drive: " + path);
        var slash = path.LastIndexOf('/');
        var name = slash < 0 ? path : path[(slash + 1)..];
        var bytes = data.ToArray();
        var md5 = Convert.ToHexString(MD5.HashData(bytes));

        JsonObject meta = existing is null
            ? new JsonObject { ["name"] = name, ["parents"] = new JsonArray(EnsureFolder(slash < 0 ? "" : path[..slash])) }
            : new JsonObject();
        var res = bytes.Length <= MultipartLimit ? UploadMultipart(existing?.Id, meta, bytes) : UploadResumable(existing?.Id, meta, bytes);
        var entry = ToEntry(res);
        // Доказ, що в хмарі саме те, що ми надіслали: MD5 рахує сам Google.
        if (entry.Size != bytes.Length || !entry.Md5.Equals(md5, StringComparison.OrdinalIgnoreCase))
        {
            var cleanup = "";
            try { if (existing is null) Delete(entry.Id, path); }
            catch (IOException ex) { cleanup = " Хибну копію видалити теж не вдалося: " + ex.Message; }
            throw new IOException($"{path}: Google Drive зберіг не те, що надіслано (розмір {entry.Size}/{bytes.Length}, MD5 {entry.Md5}/{md5}).{cleanup}");
        }
        lock (_lock) _files[path] = entry;
    }

    public void Delete(string path)
    {
        Entry? e;
        lock (_lock) _files.TryGetValue(Norm(path), out e);
        if (e is null) return;
        Delete(e.Id, Norm(path));
    }

    private void Delete(string id, string path)
    {
        Send(() => new HttpRequestMessage(HttpMethod.Delete, new Uri(_api, $"drive/v3/files/{id}")), allowNotFound: true).Dispose();
        lock (_lock) _files.Remove(path);
    }

    /// <summary>
    /// Перемістити ВСЮ теку сховища в кошик Google Drive (звідти її можна повернути 30 днів).
    /// Лише для самоперевірки: прибрати тестове сховище. Після виклику екземпляр порожній.
    /// </summary>
    public void TrashWholeStorage()
    {
        string rootId;
        lock (_lock) rootId = _folders[""];
        var meta = new JsonObject { ["trashed"] = true };
        Send(() => new HttpRequestMessage(HttpMethod.Patch, new Uri(_api, $"drive/v3/files/{rootId}?fields=id")) { Content = JsonBody(meta) }).Dispose();
        lock (_lock) { _files.Clear(); _folders.Clear(); }
    }

    public IReadOnlyList<string> List(string dir, bool recursive = false)
    {
        dir = Norm(dir);
        if (dir.Length == 0 && recursive) Refresh(); // повний перелік — завжди свіжий із сервера (інший ПК міг дописати)
        var prefix = dir.Length == 0 ? "" : dir + "/";
        lock (_lock)
            return _files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                .Select(k => k[prefix.Length..])
                .Where(k => recursive || !k.Contains('/'))
                .Order(StringComparer.Ordinal).ToList();
    }

    // ───────────── завантаження ─────────────

    private JsonObject UploadMultipart(string? id, JsonObject meta, byte[] bytes)
    {
        var url = id is null ? $"upload/drive/v3/files?uploadType=multipart&fields={Fields}" : $"upload/drive/v3/files/{id}?uploadType=multipart&fields={Fields}";
        return SendJson(() =>
        {
            var content = new MultipartContent("related");
            content.Add(JsonBody(meta));
            var media = new ByteArrayContent(bytes);
            media.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Add(media);
            return new HttpRequestMessage(id is null ? HttpMethod.Post : HttpMethod.Patch, new Uri(_api, url)) { Content = content };
        });
    }

    private JsonObject UploadResumable(string? id, JsonObject meta, byte[] bytes)
    {
        var url = id is null ? $"upload/drive/v3/files?uploadType=resumable&fields={Fields}" : $"upload/drive/v3/files/{id}?uploadType=resumable&fields={Fields}";
        for (int attempt = 1; ; attempt++)
        {
            // Сесія завантаження: при обриві посеред файлу запитуємо, скільки вже прийнято, і продовжуємо звідти.
            using var start = Send(() =>
            {
                var r = new HttpRequestMessage(id is null ? HttpMethod.Post : HttpMethod.Patch, new Uri(_api, url)) { Content = JsonBody(meta) };
                r.Headers.Add("X-Upload-Content-Type", "application/octet-stream");
                r.Headers.Add("X-Upload-Content-Length", bytes.Length.ToString());
                return r;
            });
            var session = start.Headers.Location ?? throw new IOException("Google Drive не дав адресу сесії завантаження.");
            if (!session.IsAbsoluteUri) session = new Uri(_api, session);
            long sent = 0;
            int stalls = 0;
            while (true)
            {
                var len = (int)Math.Min(ChunkSize, bytes.Length - sent);
                HttpResponseMessage resp;
                try
                {
                    var req = new HttpRequestMessage(HttpMethod.Put, session) { Content = new ByteArrayContent(bytes, (int)sent, len) };
                    req.Content.Headers.ContentRange = new ContentRangeHeaderValue(sent, sent + len - 1, bytes.Length);
                    resp = SendRaw(req);
                }
                catch (HttpRequestException) { resp = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); }

                using (resp)
                {
                    if (resp.IsSuccessStatusCode) return ReadJson(resp);
                    if ((int)resp.StatusCode == 308) { sent = Accepted(resp); stalls = 0; continue; }
                    if (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.Gone) break; // сесія зникла — почати заново
                    if (!Retryable(resp.StatusCode)) throw Error(resp);
                }
                if (++stalls >= MaxAttempts) throw new IOException("Завантаження в Google Drive не просувається після кількох спроб.");
                Thread.Sleep(Backoff(stalls));
                sent = QueryAccepted(session, bytes.Length, out var done);
                if (done is not null) return done;
            }
            if (attempt >= MaxAttempts) throw new IOException("Google Drive скидає сесію завантаження.");
        }
    }

    private static long Accepted(HttpResponseMessage resp) =>
        resp.Headers.TryGetValues("Range", out var v) && v.First() is var r && r.StartsWith("bytes=0-") ? long.Parse(r[8..]) + 1 : 0;

    private long QueryAccepted(Uri session, long total, out JsonObject? done)
    {
        done = null;
        var req = new HttpRequestMessage(HttpMethod.Put, session) { Content = new ByteArrayContent([]) };
        req.Content.Headers.ContentRange = new ContentRangeHeaderValue(total) ;
        using var resp = SendRaw(req);
        if (resp.IsSuccessStatusCode) { done = ReadJson(resp); return total; }
        return (int)resp.StatusCode == 308 ? Accepted(resp) : 0;
    }

    // ───────────── HTTP з повторами ─────────────

    private HttpResponseMessage SendRaw(HttpRequestMessage req, bool refreshed = false)
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.GetAccessToken(refreshed));
        return _http.Send(req, HttpCompletionOption.ResponseContentRead);
    }

    private HttpResponseMessage Send(Func<HttpRequestMessage> make, bool allowNotFound = false)
    {
        bool refreshed = false;
        for (int attempt = 1; ; attempt++)
        {
            HttpResponseMessage resp;
            try { resp = SendRaw(make(), refreshed); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                if (attempt >= MaxAttempts) throw new IOException("Немає зв'язку з Google Drive: " + ex.Message, ex);
                Thread.Sleep(Backoff(attempt)); // обрив мережі — повтор, остання спроба віддає помилку вище
                continue;
            }
            if (resp.IsSuccessStatusCode || (int)resp.StatusCode == 308 || (allowNotFound && resp.StatusCode == HttpStatusCode.NotFound)) return resp;
            if (resp.StatusCode == HttpStatusCode.Unauthorized && !refreshed) { resp.Dispose(); refreshed = true; continue; } // токен сплив
            if (Retryable(resp.StatusCode) && attempt < MaxAttempts) { resp.Dispose(); Thread.Sleep(Backoff(attempt)); continue; }
            using (resp) throw Error(resp);
        }
    }

    private static bool Retryable(HttpStatusCode c) => c is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError
        or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private TimeSpan Backoff(int attempt) => RetryBase * Math.Pow(2, attempt - 1) + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 250));

    private static IOException Error(HttpResponseMessage resp)
    {
        string body = "";
        try { body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult(); } catch (HttpRequestException) { }
        if (body.Length > 500) body = body[..500];
        return new IOException($"Google Drive: {(int)resp.StatusCode} {resp.ReasonPhrase}. {body}".Trim());
    }

    private JsonObject SendJson(Func<HttpRequestMessage> make)
    {
        using var resp = Send(make);
        return ReadJson(resp);
    }

    private byte[] SendBytes(Func<HttpRequestMessage> make)
    {
        using var resp = Send(make);
        return resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
    }

    private static JsonObject ReadJson(HttpResponseMessage resp) =>
        JsonNode.Parse(resp.Content.ReadAsStringAsync().GetAwaiter().GetResult())?.AsObject() ?? throw new IOException("Google Drive повернув порожню відповідь.");

    private static StringContent JsonBody(JsonObject o) => new(o.ToJsonString(), Encoding.UTF8, "application/json");

    private static Entry ToEntry(JsonObject f) => new(
        f["id"]!.GetValue<string>(),
        long.Parse(f["size"]?.GetValue<string>() ?? "0"),
        (f["md5Checksum"]?.GetValue<string>() ?? "").ToUpperInvariant(),
        f["modifiedTime"] is { } t
            ? DateTime.Parse(t.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal)
            : DateTime.MinValue);

    public void Dispose() { _http.Dispose(); _folderCreate.Dispose(); }
}
