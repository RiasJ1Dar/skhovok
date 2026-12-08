using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Skhovok.Core.Storage;

namespace Skhovok.Checks;

/// <summary>
/// Імітація потрібної Сховку частини Google Drive API v3 — у процесі, без мережі.
/// Уміє: перелік з пагінацією, теки, multipart і resumable завантаження, Range, видалення,
/// а також збої: 503 на N запитів, 401 (протухлий токен), псування вмісту при завантаженні і після нього.
/// </summary>
public sealed class FakeDrive : HttpMessageHandler
{
    public static readonly Uri Base = new("https://fake.googleapis.test/");
    sealed class F { public string Id = "", Name = "", Parent = "", Mime = ""; public byte[] Data = []; public DateTime Modified = DateTime.UtcNow; }
    sealed class Session { public string? FileId; public JsonObject Meta = new(); public long Total; public MemoryStream Buf = new(); }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, F> _files = new();
    private readonly Dictionary<string, Session> _sessions = new();
    private int _next;

    public int PageSize = 1000;
    public int Fail503 = 0;            // скільки наступних запитів відповісти 503
    public int Fail503OnChunk = 0;     // 503 на N наступних шматків resumable
    public bool Expire401Once;         // один раз 401 — клієнт має оновити токен
    public bool CorruptUploads;        // сервер «зберігає» не те, що прийняв
    public bool CorruptDownloads;      // віддає не те, що зберігає (останній байт змінено)
    public int Requests, Uploads, ResumableChunks, FoldersCreated;

    public int FileCount { get { lock (_lock) return _files.Values.Count(f => f.Mime != Folder); } }
    const string Folder = "application/vnd.google-apps.folder";

    /// <summary>Підмінити вміст файлу «в хмарі» (імітація пошкодження на боці сервера).</summary>
    public void Tamper(string name)
    {
        lock (_lock)
        {
            var f = _files.Values.First(x => x.Name == name && x.Mime != Folder);
            f.Data = (byte[])f.Data.Clone();
            f.Data[^1] ^= 0xFF;
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(Send(request, ct));

    protected override HttpResponseMessage Send(HttpRequestMessage req, CancellationToken ct)
    {
        lock (_lock)
        {
            Requests++;
            if (req.Headers.Authorization?.Scheme != "Bearer") return new(HttpStatusCode.Unauthorized);
            if (Expire401Once) { Expire401Once = false; return new(HttpStatusCode.Unauthorized); }
            var path = req.RequestUri!.AbsolutePath.TrimStart('/');
            var q = HttpUtility.ParseQueryString(req.RequestUri.Query);
            bool isChunk = path.StartsWith("upload/sessions/") && req.Method == HttpMethod.Put;
            if (isChunk && Fail503OnChunk > 0 && req.Content!.Headers.ContentLength > 0) { Fail503OnChunk--; return new(HttpStatusCode.ServiceUnavailable); }
            if (!isChunk && Fail503 > 0) { Fail503--; return new(HttpStatusCode.ServiceUnavailable); }

            if (path == "drive/v3/files" && req.Method == HttpMethod.Get) return List(q);
            if (path == "drive/v3/files" && req.Method == HttpMethod.Post) return CreateFolder(JsonNode.Parse(Body(req))!.AsObject());
            if (path.StartsWith("drive/v3/files/") && req.Method == HttpMethod.Get)
                return q["alt"] == "media" ? Download(path[15..], req)
                     : _files.TryGetValue(path[15..], out var mf) ? Json(Meta(mf)) : new(HttpStatusCode.NotFound);
            if (path.StartsWith("drive/v3/files/") && req.Method == HttpMethod.Delete)
                return _files.Remove(path[15..]) ? new(HttpStatusCode.NoContent) : new(HttpStatusCode.NotFound);
            if (path.StartsWith("upload/drive/v3/files"))
            {
                var id = path.Length > "upload/drive/v3/files/".Length ? path["upload/drive/v3/files/".Length..] : null;
                if (q["uploadType"] == "multipart") return Multipart(id, req);
                if (q["uploadType"] == "resumable")
                {
                    var sid = "s" + (++_next);
                    _sessions[sid] = new Session
                    {
                        FileId = id, Meta = JsonNode.Parse(Body(req))!.AsObject(),
                        Total = long.Parse(req.Headers.GetValues("X-Upload-Content-Length").First()),
                    };
                    var r = new HttpResponseMessage(HttpStatusCode.OK);
                    r.Headers.Location = new Uri(Base, "upload/sessions/" + sid);
                    return r;
                }
            }
            if (isChunk) return Chunk(path["upload/sessions/".Length..], req);
            return new(HttpStatusCode.NotFound);
        }
    }

    static string Body(HttpRequestMessage r) => r.Content is null ? "" : r.Content.ReadAsStringAsync().GetAwaiter().GetResult();

    HttpResponseMessage List(System.Collections.Specialized.NameValueCollection q)
    {
        var query = q["q"] ?? "";
        IEnumerable<F> items = _files.Values;
        if (query.Contains("'root' in parents"))
        {
            var name = query.Split("name='")[1].Split('\'')[0];
            items = items.Where(f => f.Parent == "root" && f.Name == name && f.Mime == Folder);
        }
        var list = items.OrderBy(f => f.Id, StringComparer.Ordinal).ToList();
        int skip = int.TryParse(q["pageToken"], out var t) ? t : 0;
        int size = Math.Min(PageSize, int.TryParse(q["pageSize"], out var ps) ? ps : 100);
        var page = list.Skip(skip).Take(size).ToList();
        var o = new JsonObject { ["files"] = new JsonArray(page.Select(Meta).ToArray<JsonNode?>()) };
        if (skip + size < list.Count) o["nextPageToken"] = (skip + size).ToString();
        return Json(o);
    }

    JsonObject Meta(F f) => new()
    {
        ["id"] = f.Id, ["name"] = f.Name, ["parents"] = new JsonArray(f.Parent), ["mimeType"] = f.Mime,
        ["size"] = f.Mime == Folder ? null : f.Data.Length.ToString(),
        ["md5Checksum"] = f.Mime == Folder ? null : Convert.ToHexString(MD5.HashData(f.Data)).ToLowerInvariant(),
        ["modifiedTime"] = f.Modified.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
    };

    HttpResponseMessage CreateFolder(JsonObject meta)
    {
        FoldersCreated++;
        var f = new F { Id = "d" + (++_next), Name = meta["name"]!.GetValue<string>(), Parent = meta["parents"]![0]!.GetValue<string>(), Mime = meta["mimeType"]!.GetValue<string>() };
        _files[f.Id] = f;
        return Json(Meta(f));
    }

    HttpResponseMessage Download(string id, HttpRequestMessage req)
    {
        if (!_files.TryGetValue(id, out var f)) return new(HttpStatusCode.NotFound);
        var data = f.Data;
        var status = HttpStatusCode.OK;
        if (req.Headers.Range?.Ranges.FirstOrDefault() is { } r)
        {
            data = data[(int)r.From!.Value..((int)r.To!.Value + 1)];
            status = HttpStatusCode.PartialContent;
        }
        if (CorruptDownloads && data.Length > 0) { data = (byte[])data.Clone(); data[^1] ^= 0xFF; }
        return new(status) { Content = new ByteArrayContent(data) };
    }

    HttpResponseMessage Multipart(string? id, HttpRequestMessage req)
    {
        var parts = ((MultipartContent)req.Content!).ToList();
        var meta = JsonNode.Parse(parts[0].ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
        var data = parts[1].ReadAsByteArrayAsync().GetAwaiter().GetResult();
        return Json(Meta(Store(id, meta, data)));
    }

    HttpResponseMessage Chunk(string sid, HttpRequestMessage req)
    {
        if (!_sessions.TryGetValue(sid, out var s)) return new(HttpStatusCode.NotFound);
        var range = req.Content!.Headers.ContentRange!;
        if (range.HasRange)
        {
            ResumableChunks++;
            if (range.From != s.Buf.Length) return Incomplete(s); // не з того місця — сервер каже, скільки має
            req.Content.ReadAsStream().CopyTo(s.Buf);
        }
        if (s.Buf.Length < s.Total) return Incomplete(s);
        _sessions.Remove(sid);
        return Json(Meta(Store(s.FileId, s.Meta, s.Buf.ToArray())));
    }

    static HttpResponseMessage Incomplete(Session s)
    {
        var r = new HttpResponseMessage((HttpStatusCode)308);
        if (s.Buf.Length > 0) r.Headers.TryAddWithoutValidation("Range", $"bytes=0-{s.Buf.Length - 1}");
        return r;
    }

    F Store(string? id, JsonObject meta, byte[] data)
    {
        Uploads++;
        if (CorruptUploads && data.Length > 0) { data = (byte[])data.Clone(); data[0] ^= 1; }
        F f;
        if (id is not null) f = _files[id];
        else
        {
            f = new F { Id = "f" + (++_next), Name = meta["name"]!.GetValue<string>(), Parent = meta["parents"]![0]!.GetValue<string>(), Mime = "application/octet-stream" };
            _files[f.Id] = f;
        }
        f.Data = data;
        f.Modified = DateTime.UtcNow;
        return f;
    }

    static HttpResponseMessage Json(JsonObject o) => new(HttpStatusCode.OK) { Content = new StringContent(o.ToJsonString(), Encoding.UTF8, "application/json") };
}

/// <summary>Токени для імітації: рахує, скільки разів просили оновити.</summary>
public sealed class FakeTokens : IAccessTokenSource
{
    public int Refreshes;
    public string GetAccessToken(bool forceRefresh = false) { if (forceRefresh) Refreshes++; return "test-token-" + Refreshes; }
}
