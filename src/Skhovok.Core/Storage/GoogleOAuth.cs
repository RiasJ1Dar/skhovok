using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Skhovok.Core.Storage;

/// <summary>Дані OAuth-клієнта «Desktop app» з Google Cloud Console (файл client_secret_….json).</summary>
public sealed record GoogleClient(string ClientId, string ClientSecret)
{
    /// <summary>Розбирає JSON, завантажений з Google Cloud Console: {"installed":{"client_id":…,"client_secret":…}}.</summary>
    public static GoogleClient Parse(string json)
    {
        var root = JsonNode.Parse(json)?.AsObject() ?? throw new FormatException("Порожній файл клієнта Google.");
        var o = (root["installed"] ?? root["web"] ?? root)?.AsObject() ?? throw new FormatException("Немає розділу installed.");
        var id = o["client_id"]?.GetValue<string>();
        var secret = o["client_secret"]?.GetValue<string>();
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(secret))
            throw new FormatException("У файлі немає client_id або client_secret. Потрібен клієнт типу «Desktop app».");
        return new(id, secret);
    }
}

/// <summary>
/// Вхід у Google для настільної програми (OAuth 2.0, PKCE, зворотна адреса 127.0.0.1):
/// відкривається браузер, людина входить і дозволяє доступ, Google повертає код на локальний порт.
/// Пароль Google програма не бачить. Область — лише drive.file (файли, створені самим Сховком).
/// </summary>
public static class GoogleOAuth
{
    public const string Scope = "https://www.googleapis.com/auth/drive.file";
    public static Uri AuthEndpoint { get; set; } = new("https://accounts.google.com/o/oauth2/v2/auth");
    public static Uri TokenEndpoint { get; set; } = new("https://oauth2.googleapis.com/token");

    /// <summary>Повертає refresh-токен. <paramref name="openBrowser"/> відкриває адресу входу в браузері.</summary>
    public static string Authorize(GoogleClient client, Action<string> openBrowser, TimeSpan timeout, CancellationToken ct = default)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            var verifier = B64Url(RandomNumberGenerator.GetBytes(48));
            var challenge = B64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var state = B64Url(RandomNumberGenerator.GetBytes(16));
            openBrowser($"{AuthEndpoint}?response_type=code&client_id={Esc(client.ClientId)}&redirect_uri={Esc(redirect)}" +
                        $"&scope={Esc(Scope)}&code_challenge={challenge}&code_challenge_method=S256&state={state}" +
                        "&access_type=offline&prompt=consent");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            string? code = null;
            while (code is null)
            {
                TcpClient tcp;
                try { tcp = listener.AcceptTcpClientAsync(cts.Token).AsTask().GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { throw new TimeoutException("Вхід у Google не завершено вчасно."); }
                using (tcp)
                {
                    var stream = tcp.GetStream();
                    var line = new StreamReader(stream, Encoding.ASCII).ReadLine() ?? "";
                    var query = ParseQuery(line);
                    string page;
                    if (query.GetValueOrDefault("state") != state) page = "Невідомий запит.";
                    else if (query.TryGetValue("error", out var err)) { Reply(stream, $"Вхід скасовано: {WebUtility.HtmlEncode(err)}"); throw new InvalidOperationException("Google відхилив вхід: " + err); }
                    else if (query.TryGetValue("code", out var c)) { code = c; page = "Готово. Можна закрити цю вкладку й повернутися до Сховку."; }
                    else page = "Немає коду авторизації.";
                    Reply(stream, page);
                }
            }

            var tok = PostForm(new()
            {
                ["code"] = code, ["client_id"] = client.ClientId, ["client_secret"] = client.ClientSecret,
                ["redirect_uri"] = redirect, ["grant_type"] = "authorization_code", ["code_verifier"] = verifier,
            });
            return tok["refresh_token"]?.GetValue<string>()
                   ?? throw new InvalidOperationException("Google не видав refresh-токен. Відкличте доступ Сховку в обліковому записі Google і увійдіть знову.");
        }
        finally { listener.Stop(); }
    }

    public static Uri AboutEndpoint { get; set; } = new("https://www.googleapis.com/drive/v3/about?fields=user(emailAddress)");

    /// <summary>Адреса облікового запису, під яким виконано вхід (Drive about.get — доступно і з областю drive.file).</summary>
    public static string? AccountEmail(IAccessTokenSource tokens)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        using var req = new HttpRequestMessage(HttpMethod.Get, AboutEndpoint);
        req.Headers.Authorization = new("Bearer", tokens.GetAccessToken());
        using var resp = http.Send(req);
        var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!resp.IsSuccessStatusCode) throw new IOException($"Google Drive about: HTTP {(int)resp.StatusCode}");
        return JsonNode.Parse(body)?["user"]?["emailAddress"]?.GetValue<string>();
    }

    internal static JsonObject PostForm(Dictionary<string, string> form)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        using var resp = http.Send(new HttpRequestMessage(HttpMethod.Post, TokenEndpoint) { Content = new FormUrlEncodedContent(form) });
        var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        var json = JsonNode.Parse(body.Length == 0 ? "{}" : body)?.AsObject() ?? new JsonObject();
        if (resp.IsSuccessStatusCode) return json;
        var err = json["error"]?.GetValue<string>() ?? ((int)resp.StatusCode).ToString();
        if (err == "invalid_grant") throw new UnauthorizedAccessException("Доступ Сховку до Google Drive відкликано або він сплив — увійдіть у Google знову.");
        throw new IOException($"Google OAuth: {err} {json["error_description"]?.GetValue<string>()}".Trim());
    }

    static void Reply(Stream s, string text)
    {
        var html = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>Сховок</title><body style=\"font-family:Segoe UI;padding:40px\"><h2>{WebUtility.HtmlEncode(text)}</h2>");
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n");
        s.Write(head); s.Write(html); s.Flush();
    }

    static Dictionary<string, string> ParseQuery(string requestLine)
    {
        // «GET /?code=…&state=… HTTP/1.1»
        var parts = requestLine.Split(' ');
        var target = parts.Length > 1 ? parts[1] : "";
        var q = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "";
        return q.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(kv => Uri.UnescapeDataString(kv[0]), kv => kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "");
    }

    static string Esc(string s) => Uri.EscapeDataString(s);
    static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Access-токен з refresh-токена; оновлюється сам за хвилину до закінчення.</summary>
public sealed class RefreshTokenSource(GoogleClient client, string refreshToken) : IAccessTokenSource
{
    private readonly Lock _lock = new();
    private string? _access;
    private DateTime _expires;

    public string GetAccessToken(bool forceRefresh = false)
    {
        lock (_lock)
        {
            if (!forceRefresh && _access is not null && DateTime.UtcNow < _expires) return _access;
            var tok = GoogleOAuth.PostForm(new()
            {
                ["client_id"] = client.ClientId, ["client_secret"] = client.ClientSecret,
                ["refresh_token"] = refreshToken, ["grant_type"] = "refresh_token",
            });
            _access = tok["access_token"]?.GetValue<string>() ?? throw new IOException("Google не видав access-токен.");
            _expires = DateTime.UtcNow.AddSeconds((tok["expires_in"]?.GetValue<int>() ?? 3600) - 60);
            return _access;
        }
    }
}
