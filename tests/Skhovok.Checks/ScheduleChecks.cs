using Skhovok.Core.Backup;
using Skhovok.Core.Crypto;
using Skhovok.Core.Maintenance;
using Skhovok.Core.Repo;
using Skhovok.Core.Settings;
using Skhovok.Core.Storage;

namespace Skhovok.Checks;

/// <summary>Тижневий бекап: коли він прострочений, звірка хешів незмінених за датою файлів, дві версії — цей і минулий тиждень.</summary>
public static class ScheduleChecks
{
    static readonly Argon2Settings FastArgon = new(8 * 1024, 1, 1, Primitives.Random(32));
    const string Password = "дуже-довгий тестовий пароль";

    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("Розклад: щонеділі 21:00 — пропущений бекап доганяється, зайвий не робиться", WeeklyDue);
        yield return ("Розклад: щодня — прострочка рахується від учорашнього моменту; наступний момент", DailyDue);
        yield return ("Політика версій людською мовою (відмінки)", RetentionDescribe);
        yield return ("Звірка хешів: вміст змінено без зміни дати й розміру — нова версія, рядок у журналі", VerifyHashesCatchesSilentChange);
        yield return ("Політика за замовчуванням: лишаються версії за цей і за минулий тиждень", TwoWeeksRetention);
    }

    // 22.11.2026 — неділя.
    static DateTime L(int day, int h, int m = 0) => new(2026, 11, day, h, m, 0, DateTimeKind.Local);

    static void WeeklyDue()
    {
        var s = new ScheduleSetting();
        Assert.Equal(DayOfWeek.Sunday, s.Day!.Value, "за замовчуванням — неділя");
        Assert.Equal("щотижня, у неділю о 21:00", s.Describe(), "опис для людини");
        Assert.Equal(L(15, 21), s.LastSlot(L(22, 20, 59)), "до 21:00 неділі — ще минулотижневий момент");
        Assert.Equal(L(22, 21), s.LastSlot(L(22, 21)), "рівно о 21:00 — уже цей");
        Assert.Equal(L(22, 21), s.LastSlot(L(25, 9)), "у середу — минула неділя");

        Assert.True(s.BackupDue(null, L(22, 12)), "бекапу ще не було — прострочено");
        Assert.True(!s.BackupDue(L(15, 21, 10), L(22, 20)), "неділя 20:00, минулого тижня був — ще рано");
        Assert.True(s.BackupDue(L(15, 21, 10), L(22, 20, 59, 30)), "за пів хвилини до 21:00 Планувальник може смикнути — вже пора");
        Assert.True(s.BackupDue(L(15, 21, 10), L(22, 21, 0, 5)), "неділя 21:00 — пора");
        // ПК був вимкнений у неділю — у понеділок при вході в Windows бекап прострочено.
        Assert.True(s.BackupDue(L(15, 21, 10), L(23, 9)), "понеділок після пропущеної неділі — доганяти");
        Assert.True(!s.BackupDue(L(23, 9, 5), L(24, 9)), "догнали в понеділок — у вівторок вже ні");
        Assert.True(!s.BackupDue(L(23, 9, 5), L(29, 20)), "і до наступної неділі 21:00 — ні");
        Assert.True(s.BackupDue(L(23, 9, 5), L(29, 21, 1)), "наступна неділя — знову");
        // Ручний бекап після моменту теж зараховується.
        Assert.True(!s.BackupDue(L(22, 22), L(23, 9)), "ручний бекап у неділю ввечері — понеділок не прострочений");

        var round = AppSettings.Parse(new AppSettings { Schedule = new ScheduleSetting { Day = DayOfWeek.Wednesday, Time = "07:30", VerifyHashes = false } }.Serialize());
        Assert.Equal(DayOfWeek.Wednesday, round.Schedule.Day!.Value, "день зберігається");
        Assert.Equal(new TimeOnly(7, 30), round.Schedule.At, "час зберігається");
        Assert.True(!round.Schedule.VerifyHashes, "прапорець звірки зберігається");
        Assert.True(AppSettings.Parse("{\"Schedule\":{\"Enabled\":true}}"u8.ToArray()).Schedule.VerifyHashes, "звірка хешів увімкнена за замовчуванням");
    }

    static DateTime L(int day, int h, int m, int sec) => new(2026, 11, day, h, m, sec, DateTimeKind.Local);

    static void DailyDue()
    {
        var s = new ScheduleSetting { Day = null, Time = "21:00" };
        Assert.Equal("щодня о 21:00", s.Describe(), "опис");
        Assert.Equal(L(22, 21), s.LastSlot(L(23, 10)), "уранці — учорашній момент");
        Assert.True(!s.BackupDue(L(22, 21, 10), L(23, 10)), "учора ввечері був — не прострочено");
        Assert.True(s.BackupDue(L(21, 21, 10), L(23, 10)), "позавчора — прострочено");
        Assert.True(AppSettings.Parse(new AppSettings { Schedule = s }.Serialize()).Schedule.Day is null, "«щодня» зберігається як null");
        Assert.Equal(L(23, 21), s.NextSlot(L(23, 10)), "щодня: наступний — сьогодні ввечері");
        var w = new ScheduleSetting();
        Assert.Equal(L(29, 21), w.NextSlot(L(23, 10)), "щотижня: наступна неділя");
        Assert.Equal(L(29, 21), w.NextSlot(L(22, 21, 0, 30)), "щойно минув — через тиждень");
        Assert.Equal(L(22, 21), w.NextSlot(L(22, 20)), "у неділю до 21:00 — сьогодні");
        Assert.Equal("неділя", ScheduleSetting.DayName(DayOfWeek.Sunday), "назва дня");
    }

    static void RetentionDescribe()
    {
        Assert.Equal("Лишатимуться: найновіша версія; по одній за кожен із 2 останніх тижнів. Старіші видаляються з хмари назавжди.",
            new RetentionPolicy().Describe(), "політика за замовчуванням");
        Assert.Equal("Лишатимуться: 3 останні версії; по одній за кожен із 7 останніх днів; по одній за останній тиждень; по одній за кожен із 12 останніх місяців. Старіші видаляються з хмари назавжди.",
            new RetentionPolicy { KeepLast = 3, KeepDaily = 7, KeepWeekly = 1, KeepMonthly = 12 }.Describe(), "відмінки й усі види");
        Assert.True(new RetentionPolicy { KeepLast = 5, KeepWeekly = 0 }.Describe().StartsWith("Лишатимуться: 5 останніх версій."), "5 — «останніх версій»");
    }

    static void VerifyHashesCatchesSilentChange()
    {
        var root = Path.Combine(Path.GetTempPath(), "skhovok-checks", Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var data = Path.Combine(root, "дані");
            Directory.CreateDirectory(data);
            var f = Path.Combine(data, "звіт.bin");
            var before = Primitives.Random(200_000);
            File.WriteAllBytes(f, before);
            File.WriteAllBytes(Path.Combine(data, "інший.bin"), Primitives.Random(50_000));
            var src = new SourceSetting { Name = "Тест", Path = data };
            var (repo, _) = Repository.Create(new FolderStorage(Path.Combine(root, "сховище")), Password, FastArgon);
            using (repo)
            {
                var cache = FileCache.InMemory();
                new BackupEngine(repo, cache, new BackupProgress()).Run([src]);

                // Той самий розмір і та сама дата, але інший вміст (так буває після збою диска чи «тихої» правки).
                var info = new FileInfo(f);
                var mtime = info.LastWriteTimeUtc;
                var after = (byte[])before.Clone();
                after[100_000] ^= 0x5A;
                File.WriteAllBytes(f, after);
                File.SetLastWriteTimeUtc(f, mtime);

                var trusting = new BackupProgress();
                var s1 = new BackupEngine(repo, cache, trusting).Run([src]);
                Assert.Equal(2L, trusting.FromCache, "без звірки обидва файли взято з кешу (вірить даті)");
                Assert.True(Entry(s1, "Тест/звіт.bin").Kupyna512.AsSpan().SequenceEqual(Primitives.Kupyna512(before)), "без звірки зміну НЕ видно");

                var verifying = new BackupProgress();
                var s2 = new BackupEngine(repo, cache, verifying) { VerifyHashes = true }.Run([src]);
                Assert.Equal(0L, verifying.FromCache, "зі звіркою з кешу не береться нічого");
                Assert.Equal(2L, verifying.Rehashed, "перечитано обидва");
                Assert.Equal(1L, verifying.SilentChanges, "знайдено одну тиху зміну");
                Assert.True(Entry(s2, "Тест/звіт.bin").Kupyna512.AsSpan().SequenceEqual(Primitives.Kupyna512(after)), "у знімку — новий вміст");
                Assert.True(verifying.Log.Any(l => l.Contains("без зміни дати") && l.Contains("звіт.bin")), "рядок у журналі з іменем файлу");
                Assert.True(verifying.BytesNew < 9 * 1024 * 1024, $"незмінені блоки не заливаються вдруге (нових {verifying.BytesNew} Б)");
            }
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    static SnapshotEntry Entry(Snapshot s, string path) =>
        s.Entries.Single(e => e.Path == path);

    static void TwoWeeksRetention()
    {
        var p = new RetentionPolicy();
        Assert.Equal(2, p.KeepWeekly, "за замовчуванням — 2 тижні");
        // Тижневі бекапи щонеділі 21:00 за 5 тижнів + ручний у середу цього тижня (час — UTC, як в іменах знімків).
        var times = new[] { L(1, 21), L(8, 21), L(15, 21), L(22, 21), L(25, 12) }.Select(t => t.ToUniversalTime()).ToList();
        var names = times.Select(t => $"{t:yyyyMMdd-HHmmss}-00000000").ToList();
        var keep = Retention.SelectToKeep(names, p);
        string N(DateTime local) => names[times.IndexOf(local.ToUniversalTime())];
        // ISO-тиждень: пн–нд. Неділя 22.11 — кінець тижня 16–22.11, середа 25.11 — уже наступний.
        Assert.True(keep.Contains(N(L(25, 12))), "найновіший (цей тиждень) лишається");
        Assert.True(keep.Contains(N(L(22, 21))), "минулий тиждень лишається — є куди відкотитися");
        Assert.Equal(2, keep.Count, "лише дві версії");
    }
}
