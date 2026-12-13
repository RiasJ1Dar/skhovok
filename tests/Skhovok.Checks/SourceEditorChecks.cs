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
