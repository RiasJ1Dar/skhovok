using System.Reflection;

namespace Skhovok.App;

/// <summary>Версія програми і заголовки вікон. Береться з &lt;Version&gt; у Skhovok.App.csproj.</summary>
internal static class AppInfo
{
    /// <summary>Повна версія збірки: «0.5.0+44bb679…» (після «+» — коміт, з якого зібрано).</summary>
    public static string Informational { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    /// <summary>Коротка версія для людей: «0.5.0».</summary>
    public static string Version { get; } = Informational.Split('+')[0];

    /// <summary>Коміт, з якого зібрано (перші 7 символів), або порожньо.</summary>
    public static string Commit { get; } = Informational.Contains('+') ? Informational.Split('+')[1][..Math.Min(7, Informational.Split('+')[1].Length)] : "";

    /// <summary>До 1.0 програма ще змінюється — версію видно просто в заголовку, щоб було ясно, з якою працюємо.</summary>
    public static bool ShowVersionInTitle { get; } = !System.Version.TryParse(Version, out var v) || v.Major < 1;

    /// <summary>«Сховок 0.5.0 — що це за вікно» (до 1.0) або «Сховок — що це за вікно».</summary>
    public static string Title(string what) => (ShowVersionInTitle ? $"Сховок {Version}" : "Сховок") + " — " + what;

    public const string Site = "https://tertipliatsky.github.io/skhovok-site/";

    /// <summary>Вихідний код — GPL вимагає вказати, де його взяти.</summary>
    public const string Source = "https://github.com/Tertipliatsky/skhovok";
}
