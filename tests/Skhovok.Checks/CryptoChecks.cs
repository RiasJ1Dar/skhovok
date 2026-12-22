using System.Diagnostics;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Skhovok.Core.Crypto;
using Skhovok.Core.Hashing;

namespace Skhovok.Checks;

/// <summary>
/// Тест-вектори взято з офіційних тестів BouncyCastle C# (crypto/test/src/crypto/test/DSTU7624Test.cs
/// і DSTU7564Test.cs), куди їх перенесено зі стандартів ДСТУ 7624:2014 і ДСТУ 7564:2014.
/// </summary>
public static class CryptoChecks
{
    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("ДСТУ 7624 Калина-512/512, вектор 4 (один блок)", Kalyna512Block);
        yield return ("ДСТУ 7624 KCTR (режим гамування), вектор 24", KalynaCtrVector);
        yield return ("ДСТУ 7564 Купина-512, вектори 1 і 2", Kupyna512Vectors);
        yield return ("ДСТУ 7564 MAC Купина-512, вектор 3", KupynaMacVector);
        yield return ("Звичайні хеші: MD5, SHA-1, SHA-2, SHA-3 — вектори «abc» з RFC 1321 / FIPS 180 / FIPS 202", StandardVectors);
        yield return ("Файли сум: створити → перевірити → змінений і зниклий файли помічено", ChecksumFileRoundTrip);
        yield return ("Файли сум: формати GNU і BSD, хибний рядок — помилка", ChecksumFileFormats);
        yield return ("Хешування файлу: усі алгоритми за один прохід = еталонні реалізації", FileHasherMatchesReference);
        yield return ("Хешування файлу: звірка ігнорує формат і розпізнає зворотний порядок", HashCompareRules);
        yield return ("EXLIBRIS: формат, детермінований, ім'я і дата входять у КС", ExlibrisBehaviour);
        yield return ("Файли .hash HASH_Counter: Windows-1251, ГОСТ у зворотному порядку", HashCounterFormat);
        yield return ("Хешування файлу і .hash: збіг з HashCli.exe, зокрема EXLIBRIS (необов'язково)", HashesMatchHashCli);
        yield return ("Каскад: шифрування і розшифрування, різні довжини", SealRoundTrip);
        yield return ("Каскад: зміна будь-якого байта виявляється", SealDetectsTampering);
        yield return ("Каскад: тип і aad входять у MAC", SealBindsKindAndAad);
        yield return ("Каскад: однаковий текст дає різні шифротексти", SealIsRandomized);
        yield return ("Каскад: обидва шари справді шифрують", CascadeBothLayers);
        yield return ("Argon2id: детермінований, пароль і сіль впливають", Argon2Behaviour);
        yield return ("Ключ відновлення: формат, розбір, помилки введення", RecoveryCodeBehaviour);
    }

    static byte[] H(string hex) => Convert.FromHexString(hex);

    static void Kalyna512Block()
    {
        var e = new Dstu7624Engine(512);
        e.Init(true, new KeyParameter(H("000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F202122232425262728292A2B2C2D2E2F303132333435363738393A3B3C3D3E3F")));
        var pt = H("404142434445464748494A4B4C4D4E4F505152535455565758595A5B5C5D5E5F606162636465666768696A6B6C6D6E6F707172737475767778797A7B7C7D7E7F");
        var ct = new byte[64];
        e.ProcessBlock(pt, 0, ct, 0);
        Assert.Hex("4A26E31B811C356AA61DD6CA0596231A67BA8354AA47F3A13E1DEEC320EB56B895D0F417175BAB662FD6F134BB15C86CCB906A26856EFEB7C5BC6472940DD9D9", ct, "Калина-512");
    }

    static void KalynaCtrVector()
    {
        var c = new KCtrBlockCipher(new Dstu7624Engine(128));
        c.Init(true, new ParametersWithIV(new KeyParameter(H("000102030405060708090A0B0C0D0E0F")), H("101112131415161718191A1B1C1D1E1F")));
        var pt = H("202122232425262728292A2B2C2D2E2F303132333435363738393A3B3C3D3E3F404142434445464748");
        var ct = new byte[pt.Length];
        c.ProcessBytes(pt, ct);
        Assert.Hex("A90A6B9780ABDFDFF64D14F5439E88F266DC50EDD341528DD5E698E2F000CE21F872DAF9FE1811844A", ct, "KCTR");
    }

    static void Kupyna512Vectors()
    {
        Assert.Hex("3813E2109118CDFB5A6D5E72F7208DCCC80A2DFB3AFDFB02F46992B5EDBE536B3560DD1D7E29C6F53978AF58B444E37BA685C0DD910533BA5D78EFFFC13DE62A",
            Primitives.Kupyna512(H("000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F202122232425262728292A2B2C2D2E2F303132333435363738393A3B3C3D3E3F")), "Купина-512 вектор 1");
        Assert.Hex("76ED1AC28B1D0143013FFA87213B4090B356441263C13E03FA060A8CADA32B979635657F256B15D5FCA4A174DE029F0B1B4387C878FCC1C00E8705D783FD7FFE",
            Primitives.Kupyna512(H("000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F202122232425262728292A2B2C2D2E2F303132333435363738393A3B3C3D3E3F404142434445464748494A4B4C4D4E4F505152535455565758595A5B5C5D5E5F606162636465666768696A6B6C6D6E6F707172737475767778797A7B7C7D7E7F")), "Купина-512 вектор 2");
    }

    static void KupynaMacVector()
    {
        var mac = Primitives.KupynaMac512(
            H("3F3E3D3C3B3A393837363534333231302F2E2D2C2B2A292827262524232221201F1E1D1C1B1A191817161514131211100F0E0D0C0B0A09080706050403020100"),
            H("000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E"));
        Assert.Hex("F270043C06A5C37E65D9D791C5FBFB966E5EE709F8F54019C9A55B76CA40B70100579F269CEC24E347A9D864614CF3ABBF6610742E4DB3BD2ABC000387C49D24", mac, "MAC Купина-512");
    }

    /// <summary>
    /// Додаткова незалежна звірка з HashCli.exe (HASH_Counter), якщо він є на ПК: усі спільні алгоритми,
    /// зокрема порядок байтів ГОСТ. Сховок від HashCli НЕ залежить — без нього перевірка гучно
    /// пропускається (SKIP), а правильність тримають офіційні вектори ДСТУ вище.
    /// </summary>
    static void HashesMatchHashCli()
    {
        // Шлях до HashCli — зі змінної середовища: розташування програм на конкретному ПК в репозиторій не пишемо.
        var cli = Environment.GetEnvironmentVariable("SKHOVOK_HASHCLI");
        if (string.IsNullOrEmpty(cli)) throw new SkipException("не задано SKHOVOK_HASHCLI (шлях до HashCli.exe) — перехресну звірку не виконано");
        if (!File.Exists(cli)) throw new SkipException("немає " + cli + " — перехресну звірку не виконано");
        var file = Path.Combine(Path.GetTempPath(), "skhovok-hash-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(file, RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 17));
        try
        {
            var ids = new[] { "KUPINA-256", "KUPINA-384", "KUPINA-512", "GOST-UA", "GOST-TEST", "EXLIBRIS" };
            var ours = FileHasher.ComputeFile(file, ids);
            foreach (var r in ours)
            {
                var psi = new ProcessStartInfo(cli, ["compute", r.AlgorithmId, file]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                using var p = Process.Start(psi)!;
                var stdout = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                Assert.Equal(0, p.ExitCode, $"код виходу HashCli ({r.AlgorithmId}): " + p.StandardError.ReadToEnd());
                Assert.True(stdout.Contains(r.Hex, StringComparison.OrdinalIgnoreCase), $"{r.AlgorithmId}: HashCli має містити {r.Hex}, а вивів:\n{stdout}");
            }
            // .hash-файли, які пише сам HASH_Counter, Сховок читає і перевіряє (ГОСТ там у зворотному порядку).
            foreach (var alg in new[] { "KUPINA-512", "GOST-UA" })
            {
                var hashFile = Path.Combine(Path.GetTempPath(), $"skhovok-{alg}-{Guid.NewGuid():N}.hash");
                var psi = new ProcessStartInfo(cli, ["compute", alg, file, "--out", hashFile]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                using (var p = Process.Start(psi)!) { p.StandardOutput.ReadToEnd(); p.WaitForExit(); Assert.Equal(0, p.ExitCode, "HashCli --out " + alg); }
                try
                {
                    var v = ChecksumFile.Verify(hashFile);
                    Assert.True(v.Count == 1 && v[0].Status == ChecksumStatus.Ok, $".hash від HashCli ({alg}): {string.Join(", ", v.Select(x => x.Status + " " + x.FullPath))}");
                }
                finally { File.Delete(hashFile); }
            }
        }
        finally { File.Delete(file); }
    }

    static void ExlibrisBehaviour()
    {
        var dir = Path.Combine(Path.GetTempPath(), "skhovok-exl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            // Латинські імена: EXLIBRIS пише ім'я в кодовій сторінці ANSI самої Windows (як «Екслібрис»), а на
            // англійській Windows (GitHub Actions — 1252) кирилиця в ній не записується — це очікувана відмова.
            var a = Path.Combine(dir, "akt.txt");
            File.WriteAllBytes(a, RandomNumberGenerator.GetBytes(100_000));
            File.SetLastWriteTime(a, new DateTime(2026, 11, 21, 10, 30, 0));
            var k1 = FileHasher.ComputeFile(a, ["EXLIBRIS"])[0].Hex;
            Assert.True(System.Text.RegularExpressions.Regex.IsMatch(k1, "^[0-9A-HK-NP-Z]{4}-[0-9A-HK-NP-Z]{4}$"), "формат XXXX-XXXX: " + k1);
            Assert.Equal(k1, FileHasher.ComputeFile(a, ["EXLIBRIS"])[0].Hex, "детермінований");
            Assert.Equal(HashMatch.Match, FileHasher.Compare(k1.Replace("-", "").ToLowerInvariant(), new HashResult("EXLIBRIS", k1)), "звірка без дефіса й регістру");
            var b = Path.Combine(dir, "akt2.txt");
            File.Copy(a, b);
            File.SetLastWriteTime(b, File.GetLastWriteTime(a));
            Assert.True(k1 != FileHasher.ComputeFile(b, ["EXLIBRIS"])[0].Hex, "інше ім'я — інша КС (метадані входять)");
            File.SetLastWriteTime(a, new DateTime(2026, 11, 21, 10, 32, 0));
            Assert.True(k1 != FileHasher.ComputeFile(a, ["EXLIBRIS"])[0].Hex, "інша дата — інша КС");
            // EXLIBRIS разом зі звичайними — порядок результатів як у запиті.
            var mix = FileHasher.ComputeFile(b, ["SHA-256", "EXLIBRIS", "MD5"]);
            Assert.Equal("SHA-256,EXLIBRIS,MD5", string.Join(",", mix.Select(m => m.AlgorithmId)), "порядок результатів");
        }
        finally { Directory.Delete(dir, true); }
    }

    static void HashCounterFormat()
    {
        var dir = Path.Combine(Path.GetTempPath(), "skhovok-hc-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(dir, "Тека"));
        try
        {
            var f = Path.Combine(dir, "Тека", "звіт.pdf");
            File.WriteAllBytes(f, RandomNumberGenerator.GetBytes(50_000));
            var gost = FileHasher.ComputeFile(f, ["GOST-UA"])[0].Hex;
            var rev = FileHasher.ReverseBytes(gost);
            var display = string.Join(' ', Enumerable.Range(0, 8).Select(i => rev.Substring(8 * i, 8)));
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var hc = Path.Combine(dir, "list.hash");
            File.WriteAllBytes(hc, System.Text.Encoding.GetEncoding(1251).GetBytes($"*ALG=GOST,DKE={FileHasher.UaSbox}\r\nТека\\звіт.pdf*{display}\r\n"));
            var v = ChecksumFile.Verify(hc);
            Assert.True(v.Count == 1 && v[0].Status == ChecksumStatus.Ok, ".hash у Windows-1251, ГОСТ у зворотному порядку з пробілами: " + v[0].Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>Модуль хешування: один прохід дає те саме, що окремі незалежні реалізації.</summary>
    static void FileHasherMatchesReference()
    {
        var file = Path.Combine(Path.GetTempPath(), "skhovok-hash-" + Guid.NewGuid().ToString("N") + ".bin");
        var data = RandomNumberGenerator.GetBytes(5 * 1024 * 1024 + 3); // більше за буфер 1 МіБ — кілька проходів циклу
        File.WriteAllBytes(file, data);
        try
        {
            var r = FileHasher.ComputeFile(file, FileHasher.All.Select(a => a.Id).ToList()).ToDictionary(x => x.AlgorithmId, x => x.Hex);
            Assert.Equal(Convert.ToHexString(Primitives.Kupyna512(data)), r["KUPINA-512"], "KUPINA-512 = перевірена векторами ДСТУ реалізація");
            Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), r["SHA-256"], "SHA-256 = реалізація Windows");
            Assert.Equal(Convert.ToHexString(SHA512.HashData(data)), r["SHA-512"], "SHA-512 = реалізація Windows");
            Assert.Equal(64, r["KUPINA-256"].Length, "довжина KUPINA-256");
            Assert.Equal(96, r["KUPINA-384"].Length, "довжина KUPINA-384");
            Assert.True(r["GOST-UA"] != r["GOST-TEST"], "різні S-блоки дають різні ГОСТ-хеші");
            // один алгоритм окремо = той самий результат, що й у паралельному проході
            Assert.Equal(r["GOST-UA"], FileHasher.ComputeFile(file, ["gost-ua"])[0].Hex, "GOST-UA окремо");
        }
        finally { File.Delete(file); }
    }

    static void StandardVectors()
    {
        var file = Path.Combine(Path.GetTempPath(), "skhovok-abc-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllBytes(file, "abc"u8.ToArray());
        try
        {
            var r = FileHasher.ComputeFile(file, ["md5", "sha1", "SHA256", "sha-384", "SHA-512", "sha3_256", "SHA3-512"]).ToDictionary(x => x.AlgorithmId, x => x.Hex);
            Assert.Equal("900150983CD24FB0D6963F7D28E17F72", r["MD5"], "MD5(abc)");
            Assert.Equal("A9993E364706816ABA3E25717850C26C9CD0D89D", r["SHA-1"], "SHA-1(abc)");
            Assert.Equal("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", r["SHA-256"], "SHA-256(abc)");
            Assert.Equal("CB00753F45A35E8BB5A03D699AC65007272C32AB0EDED1631A8B605A43FF5BED8086072BA1E7CC2358BAECA134C825A7", r["SHA-384"], "SHA-384(abc)");
            Assert.Equal("DDAF35A193617ABACC417349AE20413112E6FA4E89A97EA20A9EEEE64B55D39A2192992A274FC1A836BA3C23A3FEEBBD454D4423643CE80E2A9AC94FA54CA49F", r["SHA-512"], "SHA-512(abc)");
            Assert.Equal("3A985DA74FE225B2045C172D6BD390BD855F086E3E9D525B46BFE24511431532", r["SHA3-256"], "SHA3-256(abc)");
            Assert.Equal("B751850B1A57168A5693CD924B6B096E08F621827444F70D884F5D0240D2712E10E116E9192AF3C91A7EC57647E3934057340B4CF408D5A56592F8274EEC53F0", r["SHA3-512"], "SHA3-512(abc)");
        }
        finally { File.Delete(file); }
    }

    static void ChecksumFileRoundTrip()
    {
        // Лише тимчасова тека з вигаданими файлами — оригінали користувача тест не відкриває.
        var dir = Path.Combine(Path.GetTempPath(), "skhovok-sums-" + Guid.NewGuid().ToString("N")[..8], "Акти");
        Directory.CreateDirectory(Path.Combine(dir, "Тека-1"));
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "звіт.pdf"), RandomNumberGenerator.GetBytes(300_000));
            File.WriteAllText(Path.Combine(dir, "Тека-1", "акт з пробілом.txt"), "тест");
            File.WriteAllBytes(Path.Combine(dir, "порожній.bin"), []);
            var sha = Path.Combine(dir, "Акти.sha256");
            var md5 = Path.Combine(dir, "Акти.md5");
            Assert.Equal(3, ChecksumFile.Create(dir, "SHA-256", sha, alsoSkip: [md5]), "файлів у .sha256");
            Assert.Equal(3, ChecksumFile.Create(dir, "MD5", md5, alsoSkip: [sha]), "файл .sha256 не потрапив у .md5");
            Assert.True(File.ReadAllText(md5).Contains(Convert.ToHexString(MD5.HashData(File.ReadAllBytes(Path.Combine(dir, "звіт.pdf")))).ToLowerInvariant() + " *звіт.pdf"), "формат md5sum: «хеш *ім'я»");
            Assert.True(ChecksumFile.Verify(sha).All(r => r.Status == ChecksumStatus.Ok), "свіжий файл сум — усе OK");

            File.AppendAllText(Path.Combine(dir, "Тека-1", "акт з пробілом.txt"), "!");
            File.Delete(Path.Combine(dir, "порожній.bin"));
            var res = ChecksumFile.Verify(md5).ToDictionary(r => r.Entry.RelPath, r => r.Status);
            Assert.Equal(ChecksumStatus.Mismatch, res["Тека-1/акт з пробілом.txt"], "змінений файл");
            Assert.Equal(ChecksumStatus.Missing, res["порожній.bin"], "зниклий файл");
            Assert.Equal(ChecksumStatus.Ok, res["звіт.pdf"], "незмінений файл");
        }
        finally { Directory.Delete(Path.GetDirectoryName(dir)!, true); }
    }

    static void ChecksumFileFormats()
    {
        var dir = Path.Combine(Path.GetTempPath(), "skhovok-fmt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "abc.txt"), "abc"u8.ToArray());
            var bsd = Path.Combine(dir, "sums.txt");
            File.WriteAllText(bsd, "# коментар\nSHA256 (abc.txt) = ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad\nMD5 (abc.txt) = 900150983cd24fb0d6963f7d28e17f72\n");
            Assert.True(ChecksumFile.Verify(bsd).All(r => r.IsOk), "BSD-формат, кілька алгоритмів в одному файлі");
            var gnu = Path.Combine(dir, "SHA1SUMS");
            File.WriteAllText(gnu, "a9993e364706816aba3e25717850c26c9cd0d89d  abc.txt\r\n");
            Assert.Equal("SHA-1", ChecksumFile.Read(gnu)[0].AlgorithmId, "алгоритм за довжиною, коли немає розширення");
            Assert.True(ChecksumFile.Verify(gnu)[0].IsOk, "GNU-формат, два пробіли, CRLF");
            var bad = Path.Combine(dir, "bad.sha256");
            File.WriteAllText(bad, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad *abc.txt\nце не хеш\n");
            Assert.True(Assert.Throws<FormatException>(() => ChecksumFile.Read(bad), "хибний рядок").Message.Contains("Рядок 2"), "номер хибного рядка в повідомленні");
        }
        finally { Directory.Delete(dir, true); }
    }

    static void HashCompareRules()
    {
        var h = new HashResult("GOST-UA", "00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF");
        Assert.Equal(HashMatch.Match, FileHasher.Compare(" 0x0011 2233-4455:6677 8899aabbccddeeff00112233445566778899aabbccddeeff ", h), "пробіли, 0x, дефіси, регістр");
        Assert.Equal(HashMatch.MatchReversed, FileHasher.Compare(FileHasher.ReverseBytes(h.Hex), h), "зворотний порядок байтів");
        Assert.Equal(HashMatch.Mismatch, FileHasher.Compare(h.Hex[..^2] + "00", h), "один змінений байт");
        Assert.Equal(HashMatch.Mismatch, FileHasher.Compare(h.Hex[..32], h), "обрізаний хеш");
        Assert.Throws<ArgumentException>(() => FileHasher.Get("WHIRLPOOL"), "невідомий алгоритм");
    }

    static readonly Sealer TestSealer = new(Primitives.Random(64));

    static void SealRoundTrip()
    {
        foreach (var n in new[] { 0, 1, 15, 16, 17, 63, 64, 65, 1000, 1 << 20 })
        {
            var pt = RandomNumberGenerator.GetBytes(n);
            var sealedData = TestSealer.Seal(BlobKind.Chunk, "aad"u8, pt);
            Assert.True(sealedData.Length >= pt.Length + Sealer.Overhead, $"довжина для {n}");
            var back = TestSealer.Open(BlobKind.Chunk, "aad"u8, sealedData);
            Assert.True(back.AsSpan().SequenceEqual(pt), $"розшифроване збігається для {n} байтів");
        }
    }

    static void SealDetectsTampering()
    {
        var pt = RandomNumberGenerator.GetBytes(300);
        var s = TestSealer.Seal(BlobKind.Chunk, "x"u8, pt);
        // Кожна позиція: IV Калини, IV AES, шифротекст, MAC.
        for (int i = 0; i < s.Length; i++)
        {
            var bad = (byte[])s.Clone();
            bad[i] ^= 0x01;
            Assert.Throws<TamperedException>(() => TestSealer.Open(BlobKind.Chunk, "x"u8, bad), $"зміна байта {i}");
        }
        Assert.Throws<TamperedException>(() => TestSealer.Open(BlobKind.Chunk, "x"u8, s.AsSpan(0, s.Length - 16)), "обрізаний");
        Assert.Throws<TamperedException>(() => new Sealer(Primitives.Random(64)).Open(BlobKind.Chunk, "x"u8, s), "чужий ключ");
    }

    static void SealBindsKindAndAad()
    {
        var s = TestSealer.Seal(BlobKind.Index, "id-1"u8, "дані"u8);
        Assert.Throws<TamperedException>(() => TestSealer.Open(BlobKind.Snapshot, "id-1"u8, s), "інший тип");
        Assert.Throws<TamperedException>(() => TestSealer.Open(BlobKind.Index, "id-2"u8, s), "інший aad");
    }

    static void SealIsRandomized()
    {
        var a = TestSealer.Seal(BlobKind.Chunk, default, "однаково"u8);
        var b = TestSealer.Seal(BlobKind.Chunk, default, "однаково"u8);
        Assert.True(!a.AsSpan().SequenceEqual(b), "два шифрування одного тексту різні");
    }

    /// <summary>Якщо котрийсь шар випадково вимкнеться (помилка в коді), відкритий текст не має з'явитися.</summary>
    static void CascadeBothLayers()
    {
        var pt = new byte[4096]; // нулі: будь-який «пропущений» шар одразу видно
        var s = TestSealer.Seal(BlobKind.Chunk, default, pt);
        var ct = s.AsSpan(80, 4096);
        int zeros = 0;
        foreach (var b in ct) if (b == 0) zeros++;
        Assert.True(zeros < 64, $"шифротекст від нулів не схожий на нулі (нулів {zeros})");
        Assert.Equal(80 + 4096 + 16 + 64, s.Length, "довжина: IV 64+16, AES-доповнення 16, MAC 64");
    }

    static void Argon2Behaviour()
    {
        var a = new Argon2Settings(8 * 1024, 2, 2, new byte[32]);
        var k1 = a.DeriveKey("пароль-1");
        var k2 = a.DeriveKey("пароль-1");
        var k3 = a.DeriveKey("пароль-2");
        var k4 = (a with { Salt = Enumerable.Repeat((byte)1, 32).ToArray() }).DeriveKey("пароль-1");
        Assert.True(k1.AsSpan().SequenceEqual(k2), "той самий пароль — той самий ключ");
        Assert.True(!k1.AsSpan().SequenceEqual(k3), "інший пароль — інший ключ");
        Assert.True(!k1.AsSpan().SequenceEqual(k4), "інша сіль — інший ключ");
        Assert.Equal(64, k1.Length, "довжина ключа");
    }

    static void RecoveryCodeBehaviour()
    {
        var (code, key) = RecoveryCode.Create();
        Assert.Equal(64 + 15, code.Length, "64 символи + 15 дефісів");
        Assert.True(RecoveryCode.Parse(code).AsSpan().SequenceEqual(key), "розбір свого ж коду");
        Assert.True(RecoveryCode.Parse(code.ToLowerInvariant().Replace("-", " ")).AsSpan().SequenceEqual(key), "малі літери і пробіли");
        var withO = code.Replace('0', 'O');
        Assert.True(RecoveryCode.Parse(withO).AsSpan().SequenceEqual(key), "O замість 0 приймається");
        // Набрано українською розкладкою: літери-двійники, довге тире з Word, перенесення рядків.
        var cyrillic = string.Concat(code.Select(ch => "ABCEHKMPTXY301".IndexOf(ch) is >= 0 and var i ? "АВСЕНКМРТХУЗОІ"[i] : ch));
        Assert.True(RecoveryCode.Parse(cyrillic).AsSpan().SequenceEqual(key), "кириличні літери-двійники приймаються");
        Assert.True(RecoveryCode.Parse(cyrillic.ToLowerInvariant().Replace("-", " — ") + "\r\n").AsSpan().SequenceEqual(key), "малі кириличні й тире");
        // Кожен виданий ключ читається назад, а одна хибна літера дає інший ключ, а не той самий.
        for (int n = 0; n < 500; n++)
        {
            var (c, k) = RecoveryCode.Create();
            Assert.True(RecoveryCode.Parse(c).AsSpan().SequenceEqual(k), "розбір ключа " + n);
            var at = n % c.Length;
            if (c[at] == '-') continue;
            var typo = c[..at] + (c[at] == '7' ? '8' : '7') + c[(at + 1)..];
            Assert.True(!RecoveryCode.Parse(typo).AsSpan().SequenceEqual(k), "хибна літера на місці " + at);
        }
        Assert.Throws<FormatException>(() => RecoveryCode.Parse(code[..^1]), "закороткий");
        Assert.Throws<FormatException>(() => RecoveryCode.Parse(code[..^1] + "U"), "недопустимий символ");
    }
}
