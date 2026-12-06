using System;
using System.Linq;
using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Extensions;
using Jellyfin.Server.Implementations.Extensions;

namespace Jellyfin.Server.Implementations.Item;

/// <summary>
/// Builds predicates for title searches.
/// </summary>
public static class TitleSearch
{
    private const string Apostrophes = "['‘’]";

    /// <summary>
    /// Matches titles when apostrophes or possessive suffixes are omitted from a search.
    /// </summary>
    /// <param name="searchTerm">The original search term.</param>
    /// <returns>A predicate that can be translated by the library database.</returns>
    public static Expression<Func<BaseItemEntity, bool>> ApostropheFallback(string searchTerm)
    {
        var foldedSearch = (" " + searchTerm.ToLowerInvariant() + " ").Replace('’', '\'').Replace('‘', '\'');
        var searchHasApostrophe = foldedSearch.Contains('\'', StringComparison.Ordinal);
        var joinedWords = foldedSearch.Replace("'", string.Empty, StringComparison.Ordinal);
        var patterns = GetWordPatterns(joinedWords);
        if (patterns.Length == 0)
        {
            return _ => false;
        }

        var withoutPossessives = foldedSearch.Replace("'s ", " ", StringComparison.Ordinal).Replace("'", string.Empty, StringComparison.Ordinal);
        var alternatePatterns = string.Equals(withoutPossessives, joinedWords, StringComparison.Ordinal)
            ? Array.Empty<string>()
            : GetWordPatterns(withoutPossessives);
        Expression<Func<string?, bool>> matchTitle = title => title != null
            && (searchHasApostrophe || title.Contains('\'') || title.Contains('‘') || title.Contains('’'))
            && (patterns.All(pattern => Regex.IsMatch(title, pattern))
                || (alternatePatterns.Length > 0 && alternatePatterns.All(pattern => Regex.IsMatch(title, pattern))));

        return Match(e => e.Name, matchTitle).Or(Match(e => e.OriginalTitle, matchTitle));
    }

    private static string[] GetWordPatterns(string text)
        => text.GetCleanValue().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal)
            .Select(word => $@"(?i)\b{string.Join(Apostrophes + "?", word.Select(c => Regex.Escape(c.ToString())))}(?:{Apostrophes}s)?\b")
            .ToArray();

    private static Expression<Func<BaseItemEntity, bool>> Match(
        Expression<Func<BaseItemEntity, string?>> title,
        Expression<Func<string?, bool>> predicate)
        => Expression.Lambda<Func<BaseItemEntity, bool>>(Expression.Invoke(predicate, title.Body), title.Parameters);
}
