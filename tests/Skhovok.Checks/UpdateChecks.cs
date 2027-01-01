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

/// <summary>Самооновлення у форматі ota-sign 2 і 3: підпис, маніфест, завантаження, підміна і відкат.</summary>
public static class UpdateChecks
{
    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Оновлення: версії «v0.6.0», «0.6.0+коміт»; новіша лише більша", Versions);
        yield return ("Оновлення: підпис Ed25519 маніфесту — чужий ключ і змінений байт не проходять", Signature);
        yield return ("Оновлення: маніфест іншої програми, формату чи з «..»/«\\»/«C:» — відхилено", ManifestRules);
        yield return ("Оновлення: формат 3 з 0.7.0 — лічильник, строк дії; не той формат для версії — відхилено", Format3Rules);
        yield return ("Оновлення: качаються лише змінені файли, підмінений блоб не потрапляє на диск", CheckAndStage);
        yield return ("Оновлення: відкат повертає старі файли, прибираються лише .old від оновлення", SwapAndRollback);
        yield return ("Оновлення: друге поспіль проходить, поки процеси з попередніх версій ще працюють", SwapWhileOldRuns);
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

    /// <summary>Маніфест того формату, якого вимагає версія: до 0.7.0 — 2, з неї — 3 з лічильником <see cref="Updater.SequenceFor"/>.</summary>
    static byte[] Manifest(string version, params (string Path, byte[] Data)[] files)
    {
        var v = Updater.ParseVersion(version);
        return v is not null && v >= Updater.Format3From
            ? ManifestOf(3, version, $"  \"sequence\": {Updater.SequenceFor(v)},\n", files)
            : ManifestOf(2, version, "", files);
    }

    static byte[] ManifestOf(int format, string version, string extra, params (string Path, byte[] Data)[] files) => Encoding.UTF8.GetBytes(
        "{\n  \"format\": " + format + ",\n  \"app\": \"Skhovok\",\n  \"version\": \"" + version + "\",\n" + extra + "  \"files\": [\n" +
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

    static void Format3Rules()
    {
        (string, byte[]) exe = ("Skhovok.exe", [1]);
        var m = Updater.ParseManifest(Manifest("0.7.0", exe));
        Assert.True(m.Format == 3 && m.Sequence == 7000 && m.ExpiresAt is null, "0.7.0 — формат 3, лічильник 7000, без строку");
        Assert.Equal(1_002_003UL, Updater.SequenceFor(new(1, 2, 3)), "лічильник з версії");
        Assert.True(Updater.SequenceFor(new(0, 10, 0)) > Updater.SequenceFor(new(0, 9, 999)), "лічильник росте з версією");

        // Формат визначає версія: перехідний реліз ще 2, з 0.7.0 — лише 3.
        Assert.Throws<InvalidDataException>(() => Updater.ParseManifest(ManifestOf(2, "0.7.0", "", exe)), "0.7.0 у форматі 2");
        Assert.Throws<InvalidDataException>(() => Updater.ParseManifest(ManifestOf(3, "0.6.2", "  \"sequence\": 6002,\n", exe)), "0.6.2 у форматі 3 — старі програми не прийняли б");
        Assert.Throws<InvalidDataException>(() => Updater.ParseManifest(ManifestOf(3, "0.7.0", "", exe)), "формат 3 без лічильника");
        Assert.Throws<InvalidDataException>(() => Updater.ParseManifest(ManifestOf(3, "0.7.0", "  \"sequence\": 0,\n", exe)), "лічильник 0");
        Assert.Throws<InvalidDataException>(() => Updater.ParseManifest(ManifestOf(3, "0.7.0", "  \"sequence\": -1,\n", exe)), "від'ємний лічильник");

        // Строк дії: до нього приймається, з нього — ні.
        var exp = ManifestOf(3, "0.7.0", "  \"sequence\": 7000,\n  \"expires_at\": 2000000000,\n", exe);
        Assert.Equal(2000000000L, Updater.ParseManifest(exp, DateTimeOffset.FromUnixTimeSeconds(1999999999)).ExpiresAt, "до строку — приймається");
        Assert.Throws<InvalidDataException>(() => Updater.ParseManifest(exp, DateTimeOffset.FromUnixTimeSeconds(2000000000)), "прострочений маніфест");
        var nul = ManifestOf(3, "0.7.0", "  \"sequence\": 7000,\n  \"expires_at\": null,\n", exe);
        Assert.True(Updater.ParseManifest(nul).ExpiresAt is null, "expires_at: null — без строку");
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

    /// <summary>
    /// MCP-сервер живе стільки, скільки відкритий чат, тож переживає оновлення і тримає свій образ — «Skhovok.exe.old».
    /// Наступне оновлення не мусить через це падати (0.7.2 → 0.8.0: «Access to the path …Skhovok.exe.old is denied»).
    /// Процеси тут справжні: копія cmd.exe, що чекає на ввід. Звичайне відкриття файлу поводиться інакше, ніж запущений exe.
    /// </summary>
    static void SwapWhileOldRuns()
    {
        if (!OperatingSystem.IsWindows()) throw new SkipException("запущений exe блокує файл лише на Windows.");
        var root = Path.Combine(Path.GetTempPath(), "skhovok-busy-" + Guid.NewGuid().ToString("N")[..8]);
        var running = new List<Process>();
        try
        {
            var install = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
            var stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
            var exe = Path.Combine(install, "Skhovok.exe");
            var cmd = File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
            byte[] Version(byte n) => [.. cmd, n]; // дописаний байт запуску не заважає, а «версії» розрізняє
            void Start()
            {
                var p = Process.Start(new ProcessStartInfo(exe, "/d /q /k") { RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true })!;
                running.Add(p);
                Assert.True(!p.WaitForExit(300), "процес зі старого образу працює");
            }
            IReadOnlyList<SwappedFile> Update(byte n)
            {
                var data = Version(n);
                File.WriteAllBytes(Path.Combine(stage, "Skhovok.exe"), data);
                return UpdateSwap.Apply(stage, install, [new("Skhovok.exe", Sha(data), data.Length)]);
            }
            int Olds() => Directory.EnumerateFiles(install, "*.old").Count();

            File.WriteAllBytes(exe, Version(1));
            File.WriteAllBytes(Path.Combine(install, "Skhovok.exe.мій.old"), [7]); // схожа назва, але не від оновлення
            Start();
            Assert.Equal(1, UpdateSwap.CleanupOld(UpdateSwap.OldFiles(Update(2))).Count, "образ версії 1 зайнятий");
            Start();

            var swapped = Update(3);
            Assert.True(File.ReadAllBytes(exe).SequenceEqual(Version(3)), "друге оновлення лягло, хоча .old зайнятий");
            UpdateSwap.Rollback(swapped);
            Assert.True(File.ReadAllBytes(exe).SequenceEqual(Version(2)), "відкат повертає попередню версію, а не найстарішу");
            Assert.Equal(2, Olds(), "після відкату — лише зайнятий образ версії 1 і чужий файл");

            swapped = Update(3);
            Start();
            swapped = Update(4);
            var old = UpdateSwap.OldFiles(swapped);
            Assert.Equal(3, UpdateSwap.CleanupOld(old).Count, "у списку прибирання — всі зайняті образи, і давніші теж");

            foreach (var p in running) { p.Kill(); p.WaitForExit(); }
            Assert.Equal(0, UpdateSwap.CleanupOld(old).Count, "процеси завершились — прибрано все");
            Assert.Equal(1, Olds(), "чужий .old лишився");
            Assert.True(File.ReadAllBytes(exe).SequenceEqual(Version(4)), "на місці — остання версія");
        }
        finally
        {
            foreach (var p in running) { if (!p.HasExited) { p.Kill(); p.WaitForExit(); } p.Dispose(); }
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Справжній CLI ota-sign — ті самі, що в build.ps1: з PATH (0.2+, формат 3 для 0.7.0) і окремо поставлена 0.1
    /// (формат 2 для перехідного 0.6.2). keygen → publish → наш клієнт приймає підпис і маніфест, а програма
    /// перехідної версії знаходить у каналі формату 3 оновлення.
    /// </summary>
    static void RealOtaSign()
    {
        var fromPath = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(d => Path.Combine(d.Trim('"'), "ota-sign.exe")).FirstOrDefault(File.Exists);
        var legacy = new[] { Environment.GetEnvironmentVariable("OTA_SIGN_LEGACY"), @"D:\Tools\ota-sign-0.1\bin\ota-sign.exe" }
            .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
        if (fromPath is null && legacy is null)
            throw new SkipException("ota-sign не встановлено (cargo install ota-sign --features cli).");
        var checkedAny = false;
        foreach (var exe in new[] { fromPath, legacy }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var format3 = Run(exe, "publish", "--help").Contains("--sequence");
            PublishAndCheck(exe, format3);
            checkedAny = true;
        }
        Assert.True(checkedAny, "перевірено хоча б одну ota-sign");

        static void PublishAndCheck(string exe, bool format3)
        {
            var version = format3 ? "0.7.0" : "0.6.2";
            var root = Path.Combine(Path.GetTempPath(), "skhovok-ota-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var src = Directory.CreateDirectory(Path.Combine(root, "files")).FullName;
                File.WriteAllBytes(Path.Combine(src, "Skhovok.exe"), RandomNumberGenerator.GetBytes(5000));
                File.WriteAllText(Path.Combine(src, "LICENSE.txt"), "GPL");
                Run(exe, "keygen", Path.Combine(root, "test"));
                string[] extra = format3 ? ["--sequence", Updater.SequenceFor(new(0, 7, 0)).ToString(), "--expires-at", "4102444800"] : [];
                Run(exe, ["publish", "--source", src, "--out", Path.Combine(root, "channel"), "--app", "Skhovok", "--version", version,
                    "--secret", Path.Combine(root, "test.secret"), .. extra]);
                var body = File.ReadAllBytes(Path.Combine(root, "channel", "manifest.json"));
                var sig = File.ReadAllText(Path.Combine(root, "channel", "manifest.sig"));
                var pub = File.ReadAllText(Path.Combine(root, "test.public")).Trim();
                Assert.True(Updater.VerifyManifest(body, sig, pub), $"підпис ota-sign ({exe}) перевіряється нашим клієнтом");
                var m = Updater.ParseManifest(body);
                Assert.Equal(version, m.Version, "версія з маніфесту");
                Assert.Equal(format3 ? 3 : 2, m.Format, $"формат маніфесту від {exe}");
                if (format3) Assert.True(m.Sequence == 7000 && m.ExpiresAt == 4102444800, "лічильник і строк дії з ota-sign");
                foreach (var f in m.Files)
                    Assert.Equal(f.Sha512, Updater.Sha512Hex(Path.Combine(root, "channel", "blobs", f.Sha512 + ".bin")), $"блоб {f.Path}");
                Assert.True(!Updater.VerifyManifest(body, sig, Updater.ReleaseKey), "тестовий ключ — не ключ релізів");

                // Програма попередньої версії бачить оновлення в цьому каналі: 0.6.1 → 0.6.2 (формат 2), перехідна 0.6.2 → 0.7.0 (формат 3).
                var fake = new FakeChannel();
                fake.Files["manifest.json"] = body;
                fake.Files["manifest.sig"] = Encoding.ASCII.GetBytes(sig);
                foreach (var b in Directory.EnumerateFiles(Path.Combine(root, "channel", "blobs"))) fake.Files[Path.GetFileName(b)] = File.ReadAllBytes(b);
                var install = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
                using var u = new Updater(UpdateChannel.Flat(new Uri("https://example.invalid/ch/")), pub, fake);
                Version from = format3 ? new(0, 6, 2) : new(0, 6, 1);
                var offer = u.CheckAsync(from, install).GetAwaiter().GetResult();
                Assert.True(offer is not null && offer.Version.ToString(3) == version && offer.ToFetch.Count == 2,
                    $"програма {from.ToString(3)} бачить оновлення до {version}, обидва файли");
                u.StageAsync(offer!, Path.Combine(root, "stage")).GetAwaiter().GetResult();
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        static string Run(string exe, params string[] args)
        {
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new Exception($"ota-sign {args[0]}: код {p.ExitCode}: {err.Result}");
            return output;
        }
    }
}
