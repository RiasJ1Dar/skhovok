using Microsoft.Win32;
using Skhovok.Core.Settings;

namespace Skhovok.App;

/// <summary>Кольори однієї теми. Усі контроли беруть колір звідси за роллю, а не «сірий» чи «білий» на місці.</summary>
internal sealed record Palette(
    bool IsDark,
    Color Back, Color Card, Color Side, Color Field, Color Hover,
    Color Text, Color Muted, Color Border, Color ControlBorder,
    Color Accent, Color AccentFill, Color OnAccent, Color AccentSoft,
    Color Good, Color GoodSoft, Color Warn, Color WarnSoft, Color Bad, Color BadSoft, Color BadFill, Color OnBad);

/// <summary>
/// Тема вікон: світла, темна, AMOLED (справжній чорний) або «як у Windows». Застосовується до створення вікон:
/// рідні частини (смуги прокрутки, заголовок, списки) темнішають самі через <see cref="Application.SetColorMode"/>,
/// решту малюють наші контроли з <see cref="Colors"/>. Зміна теми перестворює головне вікно (див. Program).
/// </summary>
internal static class Theme
{
    static Color C(int rgb) => Color.FromArgb(unchecked((int)0xFF000000) | rgb);

    public static readonly Palette Light = new(false,
        Back: C(0xF4F6FA), Card: C(0xFFFFFF), Side: C(0xE9EEF5), Field: C(0xFFFFFF), Hover: C(0xDCE5F1),
        Text: C(0x1B2430), Muted: C(0x515C6B), Border: C(0xD3DAE4), ControlBorder: C(0x7E899A),
        Accent: C(0x0057B8), AccentFill: C(0x0057B8), OnAccent: C(0xFFFFFF), AccentSoft: C(0xDCE9FA),
        Good: C(0x116C33), GoodSoft: C(0xE6F5EB), Warn: C(0x8A4B00), WarnSoft: C(0xFDF2DC),
        Bad: C(0xB01818), BadSoft: C(0xFCE9E9), BadFill: C(0xB91C1C), OnBad: C(0xFFFFFF));

    public static readonly Palette Dark = new(true,
        Back: C(0x171A20), Card: C(0x20252D), Side: C(0x12151A), Field: C(0x14171C), Hover: C(0x2C343F),
        Text: C(0xE8EBF0), Muted: C(0xA9B3C1), Border: C(0x353D48), ControlBorder: C(0x758193),
        Accent: C(0x82BAFF), AccentFill: C(0x5AA2F5), OnAccent: C(0x04172D), AccentSoft: C(0x1D3350),
        Good: C(0x69D893), GoodSoft: C(0x16301F), Warn: C(0xF3BE62), WarnSoft: C(0x33290F),
        Bad: C(0xFF9494), BadSoft: C(0x3B1C1E), BadFill: C(0xF07878), OnBad: C(0x2A0505));

    /// <summary>AMOLED: тло рівно #000000 — такі пікселі на OLED-екрані вимкнені. Картки відділяє рамка, а не заливка.</summary>
    public static readonly Palette Amoled = new(true,
        Back: C(0x000000), Card: C(0x000000), Side: C(0x000000), Field: C(0x0B0D10), Hover: C(0x1B2027),
        Text: C(0xF1F3F6), Muted: C(0xABB4C0), Border: C(0x2C323B), ControlBorder: C(0x707B8B),
        Accent: C(0x82BAFF), AccentFill: C(0x5AA2F5), OnAccent: C(0x04172D), AccentSoft: C(0x10243D),
        Good: C(0x69D893), GoodSoft: C(0x07190E), Warn: C(0xF3BE62), WarnSoft: C(0x1D1604),
        Bad: C(0xFF9494), BadSoft: C(0x240C0D), BadFill: C(0xF07878), OnBad: C(0x2A0505));

    /// <summary>Режим високої контрастності Windows головніший за наші теми: його вмикають, коли інакше не видно.</summary>
    static Palette HighContrast() => new(SystemColors.Window.GetBrightness() < 0.5f,
        SystemColors.Window, SystemColors.Window, SystemColors.Window, SystemColors.Window, SystemColors.Window,
        SystemColors.WindowText, SystemColors.WindowText, SystemColors.WindowText, SystemColors.WindowText,
        SystemColors.HotTrack, SystemColors.Highlight, SystemColors.HighlightText, SystemColors.Window,
        SystemColors.WindowText, SystemColors.Window, SystemColors.WindowText, SystemColors.Window,
        SystemColors.WindowText, SystemColors.Window, SystemColors.Highlight, SystemColors.HighlightText);

    public static Palette Colors { get; private set; } = Light;
    public static ThemeMode Mode { get; private set; } = ThemeMode.System;

    public static readonly (ThemeMode Mode, string Title)[] Choices =
    [
        (ThemeMode.System, "Як у Windows"), (ThemeMode.Light, "Світла"), (ThemeMode.Dark, "Темна"), (ThemeMode.Amoled, "AMOLED (чорна)"),
    ];

    /// <summary>Викликати після ApplicationConfiguration.Initialize і до створення вікон.</summary>
    public static void Apply(ThemeMode mode)
    {
        Mode = mode;
        Colors = Resolve(mode);
        Application.SetColorMode(!SystemInformation.HighContrast && Colors.IsDark ? SystemColorMode.Dark : SystemColorMode.Classic);
    }

    /// <summary>Windows перемкнули між світлою й темною, поки вікно відкрите, а в нас «як у Windows».</summary>
    public static bool IsStale => !ReferenceEquals(Resolve(Mode), Colors) && !SystemInformation.HighContrast;

    static Palette Resolve(ThemeMode mode) =>
        SystemInformation.HighContrast ? HighContrast() : mode switch
        {
            ThemeMode.Light => Light,
            ThemeMode.Dark => Dark,
            ThemeMode.Amoled => Amoled,
            _ => WindowsIsDark() ? Dark : Light,
        };

    static bool WindowsIsDark()
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return k?.GetValue("AppsUseLightTheme") is 0;
    }

    /// <summary>
    /// Пари «текст на тлі», яким бракує контрасту за WCAG AA (4,5:1; межі полів — 3:1). Порожньо — усе читається.
    /// Перевіряється під час рендеру вікон, щоб правка палітри не зробила текст невидимим.
    /// </summary>
    public static IEnumerable<string> ContrastProblems()
    {
        foreach (var (name, p) in new[] { ("світла", Light), ("темна", Dark), ("AMOLED", Amoled) })
        {
            (string What, Color Fore, Color Back, double Min)[] pairs =
            [
                ("текст/тло", p.Text, p.Back, 7), ("текст/картка", p.Text, p.Card, 7), ("текст/меню", p.Text, p.Side, 7), ("текст/поле", p.Text, p.Field, 7),
                ("текст/наведення", p.Text, p.Hover, 4.5), ("текст/вибране", p.Text, p.AccentSoft, 4.5),
                ("пояснення/тло", p.Muted, p.Back, 4.5), ("пояснення/картка", p.Muted, p.Card, 4.5), ("пояснення/меню", p.Muted, p.Side, 4.5),
                ("акцент/тло", p.Accent, p.Back, 4.5), ("акцент/картка", p.Accent, p.Card, 4.5), ("акцент/вибране", p.Accent, p.AccentSoft, 4.5),
                ("кнопка", p.OnAccent, p.AccentFill, 4.5), ("небезпечна кнопка", p.OnBad, p.BadFill, 4.5),
                ("добре", p.Good, p.GoodSoft, 4.5), ("увага", p.Warn, p.WarnSoft, 4.5), ("погано", p.Bad, p.BadSoft, 4.5),
                ("добре/картка", p.Good, p.Card, 4.5), ("увага/картка", p.Warn, p.Card, 4.5), ("погано/картка", p.Bad, p.Card, 4.5),
                ("текст/добре", p.Text, p.GoodSoft, 4.5), ("текст/увага", p.Text, p.WarnSoft, 4.5), ("текст/погано", p.Text, p.BadSoft, 4.5),
                ("межа поля", p.ControlBorder, p.Card, 3),
            ];
            foreach (var (what, fore, back, min) in pairs)
                if (Contrast(fore, back) is var c && c < min) yield return $"{name}: {what} — {c:F2}:1, треба {min}:1";
        }
    }

    static double Contrast(Color a, Color b)
    {
        static double L(Color c)
        {
            static double Ch(int v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
            return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
        }
        var (x, y) = (L(a), L(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }
}
