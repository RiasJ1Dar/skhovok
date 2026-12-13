using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Skhovok.Core.Update;

namespace Skhovok.Checks;

/// <summary>Самооновлення у форматі ota-sign 2: підпис, маніфест, завантаження, підміна і відкат.</summary>
public static class UpdateChecks
{
    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Оновлення: версії «v0.6.0», «0.6.0+коміт»; новіша лише більша", Versions);
        yield return ("Оновлення: підпис Ed25519 маніфесту — чужий ключ і змінений байт не проходять", Signature);
        yield return ("Оновлення: маніфест іншої програми, формату чи з «..»/«\\»/«C:» — відхилено", ManifestRules);
        yield return ("Оновлення: качаються лише змінені файли, підмінений блоб не потрапляє на диск", CheckAndStage);
        yield return ("Оновлення: відкат повертає старі файли, прибираються лише .old від оновлення", SwapAndRollback);
        yield return ("Оновлення: маніфест від справжнього `ota-sign publish` приймається", RealOtaSign);
    }

    static void Versions()
    {
        Assert.Equal(new Version(0, 6, 0), Updater.ParseVersion("v0.6.0"), "тег з v");
        Assert.Equal(new Version(0, 5, 3), Updater.ParseVersion("0.5.3+8935947aec"), "версія з комітом");
        Assert.True(Updater.ParseVersion("0.6") is null && Updater.ParseVersion("0.6.0-beta") is null && Updater.ParseVersion("") is null,
            "неповні й передрелізні версії не беруться");
        Assert.True(Updater.IsNewer(new(0, 6, 0), new(0, 5, 3)) && Updater.IsNewer(new(0, 10, 0), new(0, 9, 9)), "новіша — так (і числово, не рядком)");
        Assert.True(!Updater.IsNewer(new(0, 5, 3), new(0, 5, 3)) && !Updater.IsNewer(new(0, 5, 2), new(0, 5, 3)), "та сама чи старіша — ні");
    }

    sealed record Keys(string PublicHex, Ed25519PrivateKeyParameters Private);

    static Keys NewKeys()
    {
        var g = new Ed25519KeyPairGenerator();
        g.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var kp = g.GenerateKeyPair();
        return new(Convert.ToHexStringLower(((Ed25519PublicKeyParameters)kp.Public).GetEncoded()), (Ed25519PrivateKeyParameters)kp.Private);
    }

    static string Sign(byte[] body, Keys k)
    {
        var s = new Ed25519Signer();
        s.Init(true, k.Private);
        s.BlockUpdate(body, 0, body.Length);
        return Convert.ToHexStringLower(s.GenerateSignature());
    }

    static string Sha(byte[] data) => Convert.ToHexStringLower(SHA512.HashData(data));

    static byte[] Manifest(string version, params (string Path, byte[] Data)[] files) => Encoding.UTF8.GetBytes(
        "{\n  \"format\": 2,\n  \"app\": \"Skhovok\",\n  \"version\": \"" + version + "\",\n  \"files\": [\n" +
        string.Join(",\n", files.Select(f => $"    {{\n      \"path\": \"{f.Path}\",\n      \"sha512\": \"{Sha(f.Data)}\",\n      \"size\": {f.Data.Length}\n    }}")) +
        "\n  ]\n}");

    static void Signature()
    {
        var k = NewKeys();
        var body = Manifest("0.6.0", ("Skhovok.exe", [1, 2, 3]));
        var sig = Sign(body, k);
        Assert.True(Updater.VerifyManifest(body, sig, k.PublicHex), "свій підпис проходить");
        Assert.True(!Updater.VerifyManifest(body, sig, NewKeys().PublicHex), "чужий ключ — ні");
        var tampered = (byte[])body.Clone();
        tampered[^5] ^= 1;
        Assert.True(!Updater.VerifyManifest(tampered, sig, k.PublicHex), "змінений байт маніфесту — ні");
        Assert.True(!Updater.VerifyManifest(body, "не hex", k.PublicHex) && !Updater.VerifyManifest(body, sig[..64], k.PublicHex),
            "пошкоджений чи обрізаний підпис — ні, без винятку");
        Assert.Equal(64, Updater.ReleaseKey.Length, "вшитий ключ — 32 байти hex");
    }

    static void ManifestRules()
    {
        var ok = Manifest("0.6.0", ("Skhovok.exe", [1]), ("LICENSE.txt", [2]));
        Assert.Equal(2, Updater.ParseManifest(ok).Files.Count, "правильний маніфест");
        foreach (var bad in new[] { "../x.exe", "a/../x", "/abs", "a//b", "./x", "a\\..\\..\\x", "C:x", "a/b:stream" })
            Assert.Throws<InvalidDataException>(() => Updater.ParseManifest(Manifest("0.6.0", (bad.Replace("\\", "\\\\"), [1]))), $"шлях «{bad}»");
        Assert.Throws<InvalidDataException>(() => Updater.ParseManifest(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ok).Replace("\"Skhovok\"", "\"Other\""))), "інша програма");
        Assert.Throws<InvalidDataException>(() => Updater.ParseManifest(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ok).Replace("\"format\": 2", "\"format\": 1"))), "інший формат");
        Assert.Throws<InvalidDataException>(() => Updater.ParseManifest(Encoding.UTF8.GetBytes("{ не json")), "не JSON");
        Assert.Throws<InvalidDataException>(() => Updater.ParseManifest(Manifest("0.6.0-beta", ("Skhovok.exe", [1]))), "передрелізна версія");
    }

    /// <summary>Канал у пам'яті: адреса → байти, лічильник запитів до блобів.</summary>
    sealed class FakeChannel : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Files = [];
        public readonly List<string> Requested = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var name = request.RequestUri!.Segments[^1];
            Requested.Add(name);
            return Task.FromResult(Files.TryGetValue(name, out var data)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    static void CheckAndStage()
    {
        var k = NewKeys();
        var root = Path.Combine(Path.GetTempPath(), "skhovok-upd-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var install = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
            byte[] exeOld = [1, 1, 1], exeNew = [2, 2, 2, 2], lic = [9, 9];
            File.WriteAllBytes(Path.Combine(install, "Skhovok.exe"), exeOld);
            File.WriteAllBytes(Path.Combine(install, "LICENSE.txt"), lic);
            var body = Manifest("0.6.0", ("Skhovok.exe", exeNew), ("LICENSE.txt", lic));
            var fake = new FakeChannel();
            fake.Files["manifest.json"] = body;
            fake.Files["manifest.sig"] = Encoding.ASCII.GetBytes(Sign(body, k));
            fake.Files[Sha(exeNew) + ".bin"] = exeNew;
            var channel = UpdateChannel.Flat(new Uri("https://example.invalid/ch/"));
            using var u = new Updater(channel, k.PublicHex, fake);

            Assert.True(u.CheckAsync(new(0, 6, 0), install).GetAwaiter().GetResult() is null, "та сама версія — оновлення немає");
            var offer = u.CheckAsync(new(0, 5, 3), install).GetAwaiter().GetResult() ?? throw new Exception("оновлення не знайдено");
            Assert.Equal(1, offer.ToFetch.Count, "качається лише змінений exe, ліцензія вже така сама");
            Assert.Equal("Skhovok.exe", offer.ToFetch[0].Path, "саме exe");

            var stage = Path.Combine(root, "stage");
            u.StageAsync(offer, stage).GetAwaiter().GetResult();
            Assert.True(File.ReadAllBytes(Path.Combine(stage, "Skhovok.exe")).SequenceEqual(exeNew), "завантажено новий exe");

            // Блоб підмінено на сервері: на диску не лишається нічого, ні .part.
            fake.Files[Sha(exeNew) + ".bin"] = [6, 6, 6, 6];
            var stage2 = Path.Combine(root, "stage2");
            Assert.Throws<InvalidDataException>(() => u.StageAsync(offer, stage2).GetAwaiter().GetResult(), "підмінений блоб");
            Assert.True(!Directory.EnumerateFiles(stage2).Any(), "підмінений файл не лишився на диску");
            // Сервер віддає більше, ніж обіцяє маніфест.
            fake.Files[Sha(exeNew) + ".bin"] = new byte[1 << 20];
            Assert.Throws<InvalidDataException>(() => u.StageAsync(offer, stage2).GetAwaiter().GetResult(), "завеликий блоб");

            // Підпис від чужого ключа: нічого не качається взагалі.
            fake.Files["manifest.sig"] = Encoding.ASCII.GetBytes(Sign(body, NewKeys()));
            fake.Requested.Clear();
            Assert.Throws<CryptographicException>(() => u.CheckAsync(new(0, 5, 3), install).GetAwaiter().GetResult(), "чужий підпис");
            Assert.True(!fake.Requested.Any(r => r.EndsWith(".bin")), "з непідтвердженим маніфестом блоби не запитуються");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    static void SwapAndRollback()
    {
        var root = Path.Combine(Path.GetTempPath(), "skhovok-swap-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var install = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
            var stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
            byte[] exeOld = [1], exeNew = [2, 2], extra = [3, 3, 3];
            File.WriteAllBytes(Path.Combine(install, "Skhovok.exe"), exeOld);
            File.WriteAllBytes(Path.Combine(install, "чуже.old"), [7]); // не наше — не чіпати
            File.WriteAllBytes(Path.Combine(stage, "Skhovok.exe"), exeNew);
            File.WriteAllBytes(Path.Combine(stage, "NEW.txt"), extra);
            OtaFile F(string p, byte[] d) => new(p, Sha(d), d.Length);
            var files = new[] { F("Skhovok.exe", exeNew), F("NEW.txt", extra) };

            var swapped = UpdateSwap.Apply(stage, install, files);
            Assert.True(File.ReadAllBytes(Path.Combine(install, "Skhovok.exe")).SequenceEqual(exeNew), "новий exe на місці");
            Assert.True(File.ReadAllBytes(Path.Combine(install, "Skhovok.exe.old")).SequenceEqual(exeOld), "старий — у .old");

            UpdateSwap.Rollback(swapped);
            Assert.True(File.ReadAllBytes(Path.Combine(install, "Skhovok.exe")).SequenceEqual(exeOld), "відкат повернув старий exe");
            Assert.True(!File.Exists(Path.Combine(install, "NEW.txt")) && !File.Exists(Path.Combine(install, "Skhovok.exe.old")), "нове прибрано, .old не лишилось");

            // Файл у теці завантаження змінився після перевірки — підміна не починається, тека програми недоторкана.
            File.WriteAllBytes(Path.Combine(stage, "NEW.txt"), [0]);
            Assert.Throws<InvalidDataException>(() => UpdateSwap.Apply(stage, install, files), "змінений завантажений файл");
            Assert.True(File.ReadAllBytes(Path.Combine(install, "Skhovok.exe")).SequenceEqual(exeOld), "після невдалої підміни — старий exe");
            // Та сама довжина, інший вміст: ловить хеш, порахований з тих самих байтів, що лягли в теку програми.
            File.WriteAllBytes(Path.Combine(stage, "NEW.txt"), [3, 3, 4]);
            Assert.Throws<InvalidDataException>(() => UpdateSwap.Apply(stage, install, files), "підмінений вміст тієї ж довжини");
            Assert.True(File.ReadAllBytes(Path.Combine(install, "Skhovok.exe")).SequenceEqual(exeOld) && !File.Exists(Path.Combine(install, "NEW.txt")),
                "після невдалої підміни — старий exe, нового файлу немає");
            File.WriteAllBytes(Path.Combine(stage, "NEW.txt"), extra);

            swapped = UpdateSwap.Apply(stage, install, files);
            var left = UpdateSwap.CleanupOld(UpdateSwap.OldFiles(swapped));
            Assert.Equal(0, left.Count, "усі .old від оновлення прибрано");
            Assert.True(!File.Exists(Path.Combine(install, "Skhovok.exe.old")), "Skhovok.exe.old прибрано");
            Assert.True(File.Exists(Path.Combine(install, "чуже.old")), "чужий .old у теці не чіпається");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>Справжній CLI ota-sign (той, що в build.ps1): keygen → publish → наш клієнт приймає підпис і маніфест.</summary>
    static void RealOtaSign()
    {
        var exe = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(d => Path.Combine(d.Trim('"'), "ota-sign.exe")).FirstOrDefault(File.Exists);
        if (exe is null) throw new SkipException("ota-sign не встановлено (cargo install --git https://github.com/RiasJ1Dar/ota-sign).");
        var root = Path.Combine(Path.GetTempPath(), "skhovok-ota-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var src = Directory.CreateDirectory(Path.Combine(root, "files")).FullName;
            File.WriteAllBytes(Path.Combine(src, "Skhovok.exe"), RandomNumberGenerator.GetBytes(5000));
            File.WriteAllText(Path.Combine(src, "LICENSE.txt"), "GPL");
            Run(exe, "keygen", Path.Combine(root, "test"));
            Run(exe, "publish", "--source", src, "--out", Path.Combine(root, "channel"), "--app", "Skhovok", "--version", "0.6.0",
                "--secret", Path.Combine(root, "test.secret"));
            var body = File.ReadAllBytes(Path.Combine(root, "channel", "manifest.json"));
            var sig = File.ReadAllText(Path.Combine(root, "channel", "manifest.sig"));
            var pub = File.ReadAllText(Path.Combine(root, "test.public")).Trim();
            Assert.True(Updater.VerifyManifest(body, sig, pub), "підпис ota-sign перевіряється нашим клієнтом");
            var m = Updater.ParseManifest(body);
            Assert.Equal("0.6.0", m.Version, "версія з маніфесту");
            foreach (var f in m.Files)
                Assert.Equal(f.Sha512, Updater.Sha512Hex(Path.Combine(root, "channel", "blobs", f.Sha512 + ".bin")), $"блоб {f.Path}");
            Assert.True(!Updater.VerifyManifest(body, sig, Updater.ReleaseKey), "тестовий ключ — не ключ релізів");
        }
        finally { Directory.Delete(root, recursive: true); }

        static void Run(string exe, params string[] args)
        {
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new Exception($"ota-sign {args[0]}: код {p.ExitCode}: {err}");
        }
    }
}
