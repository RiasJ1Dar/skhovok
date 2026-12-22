using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Skhovok.Core.Update;

/// <summary>Файл у маніфесті оновлення: відносний шлях через «/», SHA-512 відкритого вмісту, розмір.</summary>
public sealed record OtaFile(string Path, string Sha512, long Size);

/// <summary>
/// Маніфест ota-sign (https://github.com/RiasJ1Dar/ota-sign, docs/format.md). Формат 2 — без лічильника й строку,
/// формат 3 — з <see cref="Sequence"/> (≥ 1) і необов'язковим <see cref="ExpiresAt"/> (секунди Unix).
/// </summary>
public sealed record OtaManifest(int Format, string App, string Version, IReadOnlyList<OtaFile> Files, ulong Sequence = 0, long? ExpiresAt = null)
{
    public Version ParsedVersion => Updater.ParseVersion(Version)
        ?? throw new InvalidDataException($"Незрозуміла версія в маніфесті: «{Version}».");
}

/// <summary>
/// Що треба для оновлення: нова версія і лише ті файли, що відрізняються від встановлених. Сирий маніфест і підпис —
/// щоб процес з правами адміністратора (підміна в Program Files) перевірив їх сам, а не повірив звичайному.
/// </summary>
public sealed record UpdateOffer(OtaManifest Manifest, IReadOnlyList<OtaFile> ToFetch, Uri Page, byte[] ManifestBody, string Signature)
{
    public Version Version => Manifest.ParsedVersion;
    public long Bytes => ToFetch.Sum(f => f.Size);
}

/// <summary>
/// Де лежить канал. У форматі ota-sign блоби — у теці blobs/, але в релізі GitHub тек немає, тому там блоби
/// лежать поруч із маніфестом під іменем «&lt;sha512&gt;.bin» (так їх і викладає installer\build.ps1).
/// </summary>
public sealed class UpdateChannel(Uri manifest, Uri signature, Func<Version, string, Uri> blob, Func<Version, Uri> page)
{
    public Uri Manifest { get; } = manifest;
    public Uri Signature { get; } = signature;
    public Uri Blob(Version v, string sha512) => blob(v, sha512);
    public Uri Page(Version v) => page(v);

    /// <summary>Релізи GitHub: маніфест — з найновішого релізу, блоби — з релізу тієї версії, що в маніфесті.</summary>
    public static UpdateChannel GitHub(string owner, string repo)
    {
        var root = $"https://github.com/{owner}/{repo}/releases";
        return new(new Uri($"{root}/latest/download/manifest.json"), new Uri($"{root}/latest/download/manifest.sig"),
            (v, sha) => new Uri($"{root}/download/v{v.ToString(3)}/{sha}.bin"),
            v => new Uri($"{root}/tag/v{v.ToString(3)}"));
    }

    /// <summary>Усе в одній теці або за однією адресою: manifest.json, manifest.sig, &lt;sha512&gt;.bin (перевірки, дзеркало).</summary>
    public static UpdateChannel Flat(Uri baseUri)
    {
        var b = baseUri.AbsoluteUri.EndsWith('/') ? baseUri : new Uri(baseUri.AbsoluteUri + "/");
        return new(new Uri(b, "manifest.json"), new Uri(b, "manifest.sig"), (_, sha) => new Uri(b, sha + ".bin"), _ => b);
    }

    /// <summary>
    /// ⚠️ До 0.6.1 включно вшито стару адресу Tertipliatsky/skhovok (репозиторій переїхав 23.12.2026). Ті програми
    /// доходять сюди перенаправленням GitHub, тому НЕ створювати там новий репозиторій skhovok — воно зникне.
    /// </summary>
    public static readonly UpdateChannel Default = GitHub("RiasJ1Dar", "skhovok");
}

/// <summary>
/// Оновлення за форматом ota-sign: Ed25519-підпис сирих байтів manifest.json, кожен файл — блоб за SHA-512.
///
/// Чому підпис, а не лише HTTPS: HTTPS береже дорогу від GitHub до ПК, але не від того, хто заволодів релізом.
/// Закритий ключ лежить лише на ПК розробника, відкритий вшито сюди. Версія — всередині підписаного маніфесту,
/// тож старий підписаний реліз не вийде видати за новий (відкат на версію з відомою вадою).
///
/// Формат залежить від версії в маніфесті: до <see cref="Format3From"/> — лише 2 (так підписано все, що вже
/// встановлено, і перехідний реліз, який вчить клієнт формату 3), з неї — лише 3. Чіткий поділ, а не «будь-який»:
/// реліз, підписаний не тим форматом, зловить `update --verify` у build.ps1, а не люди, у яких оновлення не прийшло.
/// Лічильник формату 3 Сховку для захисту від відкату не потрібен — це робить версія, вшита в сам exe, якої
/// не підробити станом на диску; з формату 3 тут важливий строк дії: прострочений маніфест не приймається.
/// </summary>
public sealed class Updater : IDisposable
{
    public const string AppId = "Skhovok";

    /// <summary>Перша версія, що підписується форматом 3. Той самий поріг — у installer\build.ps1.</summary>
    public static readonly Version Format3From = new(0, 7, 0);

    /// <summary>Лічильник формату 3 для версії: 0.7.0 → 7000, 1.2.3 → 1002003. Так його рахує build.ps1.</summary>
    public static ulong SequenceFor(Version v) => (ulong)v.Major * 1_000_000 + (ulong)v.Minor * 1_000 + (ulong)Math.Max(0, v.Build);

    /// <summary>Відкритий ключ Ed25519 каналу оновлень (32 байти, hex) — той, що в release.public від `ota-sign keygen`.</summary>
    public const string ReleaseKey = "45facd3be2801a05a747da35d83710b8db2f891edd331958f4e4d80b99c9fc25";

    private readonly HttpClient _http;
    private readonly UpdateChannel _channel;
    private readonly string _publicKeyHex;

    public Updater(UpdateChannel? channel = null, string? publicKeyHex = null, HttpMessageHandler? handler = null)
    {
        _channel = channel ?? UpdateChannel.Default;
        _publicKeyHex = publicKeyHex ?? ReleaseKey;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromMinutes(10);
        // Лише назва й версія програми — нічого про людину чи її ПК.
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Skhovok", typeof(Updater).Assembly.GetName().Version?.ToString(3) ?? "0"));
    }

    public void Dispose() => _http.Dispose();

    /// <summary>«0.6.0», «v0.6.0», «0.6.0+коміт» → 0.6.0. Інше (зокрема «0.6.0-beta») — null.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim().TrimStart('v', 'V').Split('+')[0];
        if (!System.Version.TryParse(t, out var v) || v.Build < 0 || v.Revision >= 0) return null;
        return v;
    }

    public static bool IsNewer(Version candidate, Version current) =>
        new Version(candidate.Major, candidate.Minor, Math.Max(0, candidate.Build)) >
        new Version(current.Major, current.Minor, Math.Max(0, current.Build));

    /// <summary>Ed25519-підпис (hex, 64 байти) сирих байтів manifest.json — точно як `ota-sign publish`.</summary>
    public static bool VerifyManifest(byte[] body, string signatureHex, string publicKeyHex)
    {
        byte[] sig, pub;
        try
        {
            sig = Convert.FromHexString(signatureHex.Trim());
            pub = Convert.FromHexString(publicKeyHex.Trim());
        }
        catch (FormatException) { return false; }
        if (sig.Length != 64 || pub.Length != 32) return false;
        var v = new Ed25519Signer();
        v.Init(false, new Ed25519PublicKeyParameters(pub, 0));
        v.BlockUpdate(body, 0, body.Length);
        return v.VerifySignature(sig);
    }

    /// <summary>
    /// Розібрати і перевірити маніфест: наша програма, формат за версією (див. <see cref="Format3From"/>), лічильник
    /// і строк формату 3, безпечні шляхи, SHA-512 у hex. <paramref name="now"/> — для перевірок; типово — зараз.
    /// </summary>
    public static OtaManifest ParseManifest(byte[] body, DateTimeOffset? now = null)
    {
        OtaManifest m;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            var files = new List<OtaFile>();
            foreach (var f in r.GetProperty("files").EnumerateArray())
                files.Add(new OtaFile(f.GetProperty("path").GetString() ?? "", (f.GetProperty("sha512").GetString() ?? "").ToLowerInvariant(),
                    f.GetProperty("size").GetInt64()));
            var format = r.GetProperty("format").GetInt32();
            ulong sequence = 0;
            long? expires = null;
            if (format == 3)
            {
                sequence = r.GetProperty("sequence").GetUInt64();
                if (r.TryGetProperty("expires_at", out var e) && e.ValueKind != JsonValueKind.Null) expires = e.GetInt64();
            }
            m = new OtaManifest(format, r.GetProperty("app").GetString() ?? "", r.GetProperty("version").GetString() ?? "", files, sequence, expires);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Маніфест оновлення пошкоджений: " + ex.Message, ex);
        }
        if (m.Format is not (2 or 3)) throw new InvalidDataException($"Непідтримуваний формат маніфесту: {m.Format}.");
        if (m.App != AppId) throw new InvalidDataException($"Маніфест для іншої програми: «{m.App}».");
        var version = m.ParsedVersion;
        var want = version >= Format3From ? 3 : 2;
        if (m.Format != want)
            throw new InvalidDataException($"Версію {m.Version} має бути підписано форматом {want}, а маніфест — формату {m.Format}.");
        if (m.Format == 3)
        {
            if (m.Sequence == 0) throw new InvalidDataException("У маніфесті формату 3 лічильник випусків 0.");
            if (m.ExpiresAt is { } exp && (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() >= exp)
                throw new InvalidDataException($"Маніфест оновлення прострочено {DateTimeOffset.FromUnixTimeSeconds(exp):yyyy-MM-dd HH:mm} UTC — оновлення не ставлю.");
        }
        if (m.Files.Count == 0) throw new InvalidDataException("У маніфесті немає файлів.");
        foreach (var f in m.Files)
        {
            ValidatePath(f.Path);
            if (f.Sha512.Length != 128 || !f.Sha512.All(Uri.IsHexDigit)) throw new InvalidDataException($"Поганий SHA-512 для {f.Path}.");
            if (f.Size < 0) throw new InvalidDataException($"Поганий розмір для {f.Path}.");
        }
        return m;
    }

    /// <summary>
    /// Відносний шлях маніфесту всередині теки — без «..», «.», порожніх частин, «\», «:» (диск, потік NTFS).
    /// Так само, як safe_join в ota-sign: на Windows «..\..\x» інакше вилізло б однією «частиною».
    /// </summary>
    public static string SafeJoin(string dir, string rel)
    {
        ValidatePath(rel);
        return Path.Combine([dir, .. rel.Split('/')]);
    }

    private static void ValidatePath(string rel)
    {
        if (string.IsNullOrEmpty(rel) || rel.StartsWith('/')) throw new InvalidDataException($"Небезпечний шлях у маніфесті: «{rel}».");
        foreach (var part in rel.Split('/'))
            if (part.Length == 0 || part is "." or ".." || part.IndexOfAny(['\\', ':', '\0']) >= 0)
                throw new InvalidDataException($"Небезпечний шлях у маніфесті: «{rel}».");
    }

    public static string Sha512Hex(string file)
    {
        using var s = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA512.HashData(s));
    }

    /// <summary>
    /// Чи є версія новіша за <paramref name="current"/>; якщо так — які файли теки <paramref name="installDir"/>
    /// відрізняються від маніфесту. Підпис і маніфест перевіряються ДО того, як щось завантажується.
    /// </summary>
    public async Task<UpdateOffer?> CheckAsync(Version current, string installDir, CancellationToken ct = default)
    {
        var body = await GetBytes(_channel.Manifest, ct).ConfigureAwait(false);
        var sig = System.Text.Encoding.ASCII.GetString(await GetBytes(_channel.Signature, ct).ConfigureAwait(false));
        if (!VerifyManifest(body, sig, _publicKeyHex))
            throw new CryptographicException("Підпис маніфесту оновлення не збігся з ключем Сховка — оновлення не ставлю.");
        var m = ParseManifest(body);
        if (!IsNewer(m.ParsedVersion, current)) return null;
        return new UpdateOffer(m, Differing(m, installDir), _channel.Page(m.ParsedVersion), body, sig.Trim());
    }

    /// <summary>Файли маніфесту, яких у теці програми немає або вони інші (за розміром чи SHA-512).</summary>
    public static IReadOnlyList<OtaFile> Differing(OtaManifest m, string installDir) => m.Files.Where(f =>
    {
        var local = SafeJoin(installDir, f.Path);
        return !File.Exists(local) || new FileInfo(local).Length != f.Size || Sha512Hex(local) != f.Sha512;
    }).ToList();

    /// <summary>
    /// Завантажити потрібні файли у <paramref name="stageDir"/> (під їхніми шляхами з маніфесту) і звірити SHA-512.
    /// Файл, що не зійшовся, видаляється, і кидається виняток — у теку програми не потрапляє нічого неперевіреного.
    /// </summary>
    public async Task StageAsync(UpdateOffer offer, string stageDir, Action<long, long>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(stageDir);
        long total = offer.Bytes, done = 0;
        foreach (var f in offer.ToFetch)
        {
            var dest = SafeJoin(stageDir, f.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (File.Exists(dest) && new FileInfo(dest).Length == f.Size && Sha512Hex(dest) == f.Sha512)
            {
                done += f.Size; // уже завантажено минулого разу
                progress?.Invoke(done, total);
                continue;
            }
            var part = dest + ".part";
            try
            {
                using (var resp = await _http.GetAsync(_channel.Blob(offer.Version, f.Sha512), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode)
                        throw new HttpRequestException($"{f.Path}: сервер відповів {(int)resp.StatusCode} {resp.ReasonPhrase}.");
                    await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
                    var buf = new byte[1 << 16];
                    long got = 0;
                    int n;
                    while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                    {
                        got += n;
                        if (got > f.Size) throw new InvalidDataException($"{f.Path}: сервер віддає більше, ніж {f.Size} байтів з маніфесту.");
                        sha.AppendData(buf, 0, n);
                        await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                        progress?.Invoke(done + got, total);
                    }
                    var hex = Convert.ToHexStringLower(sha.GetHashAndReset());
                    if (got != f.Size || hex != f.Sha512)
                        throw new InvalidDataException($"{f.Path}: завантажено {got} байтів із SHA-512 {hex[..16]}…, а в підписаному маніфесті {f.Size} і {f.Sha512[..16]}….");
                }
                File.Move(part, dest, overwrite: true);
                done += f.Size;
            }
            catch
            {
                if (File.Exists(part)) File.Delete(part);
                throw;
            }
        }
    }

    private async Task<byte[]> GetBytes(Uri uri, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(uri, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"{uri}: сервер відповів {(int)resp.StatusCode} {resp.ReasonPhrase}.", null, resp.StatusCode);
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }
}
