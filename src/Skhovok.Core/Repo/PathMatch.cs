using System.Text.RegularExpressions;

namespace Skhovok.Core.Repo;

/// <summary>Пошук файлу у версіях: частина шляху («Тека-1/акт») або шаблон імені («*.docx», «акт ??.pdf»).</summary>
public static class PathMatch
{
    public static Func<string, bool> Create(string query)
    {
        query = query.Trim().Replace('\\', '/');
        if (query.IndexOfAny(['*', '?']) >= 0)
        {
            // Шлях у версії починається з назви джерела, тому шаблон зі «/» прив'язуємо до межі теки, а не до початку.
            var rx = new Regex("(^|/)" + Regex.Escape(query.TrimStart('/')).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            // Шаблон зі «/» — для всього шляху, без — лише для імені файлу.
            return query.Contains('/') ? rx.IsMatch : path => rx.IsMatch(path[(path.LastIndexOf('/') + 1)..]);
        }
        return path => path.Contains(query, StringComparison.CurrentCultureIgnoreCase);
    }
}
