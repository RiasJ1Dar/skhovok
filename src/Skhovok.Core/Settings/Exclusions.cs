using System.Text.RegularExpressions;

namespace Skhovok.Core.Settings;

/// <summary>
/// Винятки джерела. Шаблон без «/» порівнюється з ім'ям кожної теки і файлу на будь-якій глибині
/// («node_modules», «*.tmp»). Шаблон із «/» — шлях від кореня джерела («vendor/winapi*», «build/out»).
/// «/bin» — лише в самому корені джерела. Регістр не враховується.
/// </summary>
public sealed class Exclusions
{
    private readonly List<Regex> _byName = [];
    private readonly List<Regex> _byPath = [];

    public Exclusions(IEnumerable<string> patterns)
    {
        foreach (var raw in patterns)
        {
            var full = raw.Trim().Replace('\\', '/');
            var p = full.Trim('/');
            if (p.Length == 0) continue;
            var rx = new Regex("^" + Regex.Escape(p).Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
            (p.Contains('/') || full.StartsWith('/') ? _byPath : _byName).Add(rx);
        }
    }

    public static Exclusions For(SourceSetting s) =>
        new(AppSettings.ProfileExcludes[s.Profile].Concat(s.ExtraExcludes));

    /// <param name="relPath">Шлях від кореня джерела через «/».</param>
    public bool IsExcluded(string relPath, string name) =>
        _byName.Exists(r => r.IsMatch(name)) || _byPath.Exists(r => r.IsMatch(relPath));
}
