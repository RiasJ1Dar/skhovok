using Skhovok.Core.Settings;

namespace Skhovok.Checks;

/// <summary>Додавання й прибирання тек агентом (MCP): ті самі правила, що у вікні, і службові теки — під забороною.</summary>
public static class SourceEditorChecks
{
    public static IEnumerable<(string Name, Action Run)> All()
    {
        yield return ("MCP-джерела: тека і файл додаються, назва унікальна, повтор шляху — відмова", AddRules);
        yield return ("MCP-джерела: тека з ключем і сховище (і все довкола них) не додаються; відносний і неіснуючий шлях — відмова", Forbidden);
        yield return ("MCP-джерела: прибрати за назвою чи шляхом, автопошук не поверне; додати знову — знято з ігнору", RemoveRules);
        yield return ("Таблиця «Що зберігати»: правки людини і зміни ззовні (агент, автопошук) зливаються, не затираються", MergeRules);
        yield return ("Таблиця «Що зберігати»: один рядок змінили і людина, і агент — зливаються окремі поля", MergeFields);
        yield return ("MCP-джерела: зміна винятків, профілю, увімкнено, GitHub — решта полів на місці; хибні винятки — відмова", UpdateRules);
    }

    static SourceSetting Src(string name, string path, bool on = true) => new() { Name = name, Path = path, Enabled = on };

    static void MergeRules()
    {
        // Таблицю заповнено з A, B, C. Людина: вимкнула A, перейменувала B, додала D.
        // Тим часом ззовні: агент додав E (з назвою, що збігається з D), автопошук прибрав C, хтось прибрав B.
        var baseList = new[] { Src("A", @"C:\a"), Src("B", @"C:\b"), Src("C", @"C:\c") };
        var edited = new[] { Src("A", @"C:\a", on: false), Src("Б", @"C:\b"), Src("C", @"C:\c"), Src("D", @"C:\d") };
        var disk = new[] { Src("A", @"C:\a"), Src("D", @"C:\e\"), Src("E2", @"c:\E2") };
        var (merged, added, removed) = SourceEditor.MergeEdited(baseList, edited, disk);
        string Show(IEnumerable<SourceSetting> l) => string.Join(", ", l.Select(x => $"{x.Name}={x.Path}{(x.Enabled ? "" : "(off)")}"));

        Assert.Equal(@"A=C:\a(off), Б=C:\b, D=C:\d, D (2)=C:\e\, E2=c:\E2", Show(merged),
            "людина перемагає (A вимкнено, Б перейменовано — лишається), C прибрано ззовні, E і E2 додано, назва D не дублюється");
        Assert.Equal(@"D (2)=C:\e\, E2=c:\E2", Show(added), "додане ззовні");
        Assert.Equal(@"C=C:\c", Show(removed), "прибране ззовні — лише нечіпане людиною");

        // Нічого не змінилось ззовні — таблиця як є.
        var (same, a2, r2) = SourceEditor.MergeEdited(baseList, edited, baseList);
        Assert.Equal(Show(edited), Show(same), "без зовнішніх змін — таблиця людини без змін");
        Assert.True(a2.Count == 0 && r2.Count == 0, "без зовнішніх змін нічого не додано й не прибрано");

        // Людина сама додала шлях, який тим часом додав і агент, — один рядок, назва людини.
        var (dup, a3, _) = SourceEditor.MergeEdited([], [Src("Мій", @"C:\x")], [Src("x", @"C:\X\")]);
        Assert.Equal(@"Мій=C:\x", Show(dup), "той самий шлях двічі не додається");
        Assert.True(a3.Count == 0, "і не рахується доданим ззовні");
    }

    static void MergeFields()
    {
        SourceSetting Full(bool on, SourceProfile p, bool gh, params string[] ex) => new() { Name = "A", Path = @"C:\a", Enabled = on, Profile = p, GitHubLinks = gh, ExtraExcludes = [.. ex] };
        SourceSetting Merge(SourceSetting was, SourceSetting table, SourceSetting disk) => SourceEditor.MergeEdited([was], [table], [disk]).Merged.Single();
        var was = Full(true, SourceProfile.Documents, false, "x");
        Assert.True(Merge(was, Full(false, SourceProfile.Documents, false, "x"), Full(true, SourceProfile.Code, true, "x", "artifacts")).Same(Full(false, SourceProfile.Code, true, "x", "artifacts")),
            "людина вимкнула теку, агент додав виняток, профіль і GitHub — лишається все");
        Assert.True(Merge(was, Full(true, SourceProfile.Documents, false, "моє"), Full(true, SourceProfile.Documents, false, "x", "агента")).Same(Full(true, SourceProfile.Documents, false, "моє")),
            "те саме поле змінили обоє — перемагає людина");
        Assert.True(Merge(was, was.Copy(), Full(true, SourceProfile.Documents, true)).Same(Full(true, SourceProfile.Documents, true)), "людина рядка не чіпала — зміна ззовні");
    }

    static void UpdateRules()
    {
        var root = Temp();
        try
        {
            var a = Directory.CreateDirectory(Path.Combine(root, "Проєкт")).FullName;
            var f = Path.Combine(root, "звіт.pdf");
            File.WriteAllText(f, "1");
            var s = new AppSettings();
            SourceEditor.Add(s, a, null, SourceProfile.Code, []);
            SourceEditor.Add(s, f, null, SourceProfile.Documents, []);
            s.Sources[0].ExtraExcludes = ["старе:дивне"]; // записане колись у вікні

            var (before, after) = SourceEditor.Update(s, "проєкт", addExcludes: ["artifacts", @"vendor\big*", "/bin", "ARTIFACTS"]);
            Assert.Equal("старе:дивне; artifacts; vendor/big*; /bin", string.Join("; ", after.ExtraExcludes), "додані до наявних, без повторів, «\\» → «/»");
            Assert.Equal(1, before.ExtraExcludes.Count, "«було» — окрема копія");
            Assert.True(after.Profile == SourceProfile.Code && after.Enabled && !after.GitHubLinks && after.Path == a && after.Name == "Проєкт", "решта полів на місці");
            SourceEditor.Update(s, a + "\\", removeExcludes: ["Artifacts"], gitHubLinks: true);
            Assert.Equal("старе:дивне; vendor/big*; /bin", string.Join("; ", s.Sources[0].ExtraExcludes), "прибрано один, за шляхом");
            SourceEditor.Update(s, a, profile: SourceProfile.Agent, enabled: false);
            Assert.True(s.Sources[0] is { Profile: SourceProfile.Agent, Enabled: false, GitHubLinks: true, ExtraExcludes.Count: 3 }, "профіль і «вимкнено», решта на місці");
            SourceEditor.Update(s, a, excludes: []);
            Assert.Equal(0, s.Sources[0].ExtraExcludes.Count, "порожній список — прибрати всі");
            Assert.True(AppSettings.Parse(s.Serialize()).Sources[0].Same(s.Sources[0]), "новий прапорець переживає запис у файл");

            foreach (var bad in new[] { "", "*", "**", "*.*", @"C:\a", "../x", "a//b", "a;b", @"\\server\x" })
                Assert.Throws<ArgumentException>(() => SourceEditor.Update(s, a, addExcludes: ["добре", bad]), $"виняток «{bad}»");
            Assert.Equal(0, s.Sources[0].ExtraExcludes.Count, "після відмови список не змінено");
            Assert.Throws<ArgumentException>(() => SourceEditor.Update(s, a), "нічого не вказано");
            Assert.Throws<ArgumentException>(() => SourceEditor.Update(s, "немає", enabled: false), "невідома назва");
            Assert.Throws<ArgumentException>(() => SourceEditor.Update(s, a, removeExcludes: ["немає"]), "винятку немає");
            Assert.Throws<ArgumentException>(() => SourceEditor.Update(s, a, excludes: ["x"], addExcludes: ["y"]), "заміна й додавання разом");
            Assert.Throws<ArgumentException>(() => SourceEditor.Update(s, f, addExcludes: ["x"]), "винятки окремому файлу");
            SourceEditor.Update(s, f, enabled: false);
            Assert.True(!s.Sources[1].Enabled, "файл можна вимкнути");
        }
        finally { Directory.Delete(root, true); }
    }

    static string Temp()
    {
        var d = Path.Combine(Path.GetTempPath(), "skhovok-src-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    static void AddRules()
    {
        var root = Temp();
        try
        {
            var a = Directory.CreateDirectory(Path.Combine(root, "x", "Проєкт")).FullName;
            var b = Directory.CreateDirectory(Path.Combine(root, "y", "Проєкт")).FullName;
            var f = Path.Combine(root, "звіт.pdf");
            File.WriteAllText(f, "1");
            var s = new AppSettings();
            Assert.Equal("Проєкт", SourceEditor.Add(s, a, null, SourceProfile.Code, []).Name, "назва — ім'я теки");
            Assert.Equal("Проєкт (2)", SourceEditor.Add(s, b + "\\", null, SourceProfile.Documents, []).Name, "друга така сама назва — «(2)», кінцевий «\\» прибрано");
            Assert.Equal("звіт", SourceEditor.Add(s, f, null, SourceProfile.Documents, []).Name, "файл — ім'я без розширення");
            Assert.Equal(SourceProfile.Code, s.Sources[0].Profile, "профіль збережено");
            Assert.Throws<ArgumentException>(() => SourceEditor.Add(s, a.ToUpperInvariant(), null, SourceProfile.Documents, []), "той самий шлях іншим регістром");
            var c = Directory.CreateDirectory(Path.Combine(root, "z")).FullName;
            Assert.Throws<ArgumentException>(() => SourceEditor.Add(s, c, "звіт", SourceProfile.Documents, []), "явна назва, що вже зайнята");
            Assert.Equal("Мої документи", SourceEditor.Add(s, c, "Мої: документи", SourceProfile.Documents, []).Name, "заборонені символи з назви прибрано");
        }
        finally { Directory.Delete(root, true); }
    }

    static void Forbidden()
    {
        var root = Temp();
        try
        {
            var home = Directory.CreateDirectory(Path.Combine(root, "Skhovok")).FullName;
            var repo = Directory.CreateDirectory(Path.Combine(root, "сховище")).FullName;
            var inside = Directory.CreateDirectory(Path.Combine(home, "abc")).FullName;
            var s = new AppSettings();
            string[] no = [home, repo];
            Assert.Throws<ArgumentException>(() => SourceEditor.Add(s, home, null, SourceProfile.Documents, no), "тека налаштувань і ключа");
            Assert.Throws<ArgumentException>(() => SourceEditor.Add(s, inside, null, SourceProfile.Documents, no), "тека всередині неї");
            Assert.Throws<ArgumentException>(() => SourceEditor.Add(s, root, null, SourceProfile.Documents, no), "тека, що її містить");
            Assert.Throws<ArgumentException>(() => SourceEditor.Add(s, repo, null, SourceProfile.Documents, no), "локальне сховище");
            Assert.Throws<ArgumentException>(() => SourceEditor.Add(s, "Документи", null, SourceProfile.Documents, no), "відносний шлях");
            Assert.Throws<ArgumentException>(() => SourceEditor.Add(s, Path.Combine(root, "немає"), null, SourceProfile.Documents, no), "неіснуючий шлях");
            var sibling = Directory.CreateDirectory(Path.Combine(root, "Skhovok-інше")).FullName;
            Assert.Equal(1, SourceEditor.Add(s, sibling, null, SourceProfile.Documents, no) is not null ? s.Sources.Count : 0,
                "сусідня тека з тим самим початком імені — можна (межа теки, а не рядка)");
        }
        finally { Directory.Delete(root, true); }
    }

    static void RemoveRules()
    {
        var root = Temp();
        try
        {
            var a = Directory.CreateDirectory(Path.Combine(root, "Нотатки")).FullName;
            var b = Directory.CreateDirectory(Path.Combine(root, "Код")).FullName;
            var s = new AppSettings();
            SourceEditor.Add(s, a, null, SourceProfile.Documents, []);
            SourceEditor.Add(s, b, null, SourceProfile.Code, []);
            Assert.Equal(a, SourceEditor.Remove(s, "нотатки").Path, "за назвою, без огляду на регістр");
            Assert.Equal(b, SourceEditor.Remove(s, b + "\\").Path, "за шляхом");
            Assert.Equal(0, s.Sources.Count, "список порожній");
            Assert.True(s.AutoDiscover.Ignored.Contains(a) && s.AutoDiscover.Ignored.Contains(b), "прибране — в ігнорі автопошуку");
            Assert.Throws<ArgumentException>(() => SourceEditor.Remove(s, "Нотатки"), "чого немає — відмова");
            Assert.True(Directory.Exists(a) && Directory.Exists(b), "самі теки на диску не чіпались");
            SourceEditor.Add(s, a, null, SourceProfile.Documents, []);
            Assert.True(!s.AutoDiscover.Ignored.Contains(a), "додали знову — знято з ігнору");
        }
        finally { Directory.Delete(root, true); }
    }
}
