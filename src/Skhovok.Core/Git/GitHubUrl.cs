using System.Text.RegularExpressions;

namespace Skhovok.Core.Git;

/// <summary>Адреси проєктів: чи це GitHub, і адреса без логіна й токена.</summary>
public static partial class GitHubUrl
{
    [GeneratedRegex(@"^(https?|ssh|git)://(?:[^/@\s]+@)?(?:www\.|ssh\.)?github\.com(?::\d+)?/[^/\s]+/[^/\s]+?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex WithScheme();
    [GeneratedRegex(@"^(?:[\w.\-]+@)?github\.com:[^/\s]+/[^/\s]+?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex Scp();
    [GeneratedRegex(@"(?<=://)[^/@\s]+@")]
    private static partial Regex UserInfo();

    public static bool IsGitHub(string url) => WithScheme().IsMatch(url) || Scp().IsMatch(url);

    /// <summary>«https://токен@github.com/…» → «https://github.com/…». Для ssh «git@» — не таємниця і потрібен.</summary>
    public static string Clean(string url) =>
        url.StartsWith("ssh://git@", StringComparison.OrdinalIgnoreCase) ? url : UserInfo().Replace(url, "");

    public static string HideSecrets(string text) => UserInfo().Replace(text, "");
}
