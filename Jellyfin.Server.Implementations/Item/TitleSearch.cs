using System;
using System.Collections.Generic;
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
    private const int MaxFuzzyTerms = 8;
    private const int MinEditableWordLength = 4;
    private const int MaxEditableWordLength = 16;
    private const string Letter = @"\p{L}";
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

    /// <summary>
    /// Matches title words with at most one edit across the query.
    /// </summary>
    /// <param name="searchTerm">The search term after title normalization.</param>
    /// <returns>A predicate that can be translated by the library database.</returns>
    public static Expression<Func<BaseItemEntity, bool>> FuzzyFallback(string searchTerm)
    {
        var words = searchTerm.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxFuzzyTerms + 1)
            .ToArray();
        if (words.Length is 0 or > MaxFuzzyTerms)
        {
            return _ => false;
        }

        var exact = words.Select(WholeWordPattern).ToArray();
        var approximate = words.Select(word => word.Length is >= MinEditableWordLength and <= MaxEditableWordLength
            && word.All(char.IsLetter)
                ? WholeWordPattern(OneEditAlternatives(word))
                : WholeWordPattern(word)).ToArray();

        // Every word must match. At most one word can rely on an edit.
        var requiredExact = words.Length - 1;
        Expression<Func<string?, bool>> matchTitle = title => title != null
            && approximate.All(pattern => Regex.IsMatch(title, pattern))
            && (requiredExact == 0 || exact.Count(pattern => Regex.IsMatch(title, pattern)) >= requiredExact);

        return Match(e => e.CleanName, matchTitle).Or(Match(e => e.OriginalTitle, matchTitle));
    }

    // With a distance limit of one, the Damerau-Levenshtein neighborhood is
    // precisely the union of these insertion, deletion, substitution, and swap patterns.
    private static string OneEditAlternatives(string word)
    {
        var alternatives = new HashSet<string>(StringComparer.Ordinal) { word, word + Letter };
        for (var i = 0; i < word.Length; i++)
        {
            var prefix = word[..i];
            var suffix = word[(i + 1)..];
            alternatives.Add(prefix + Letter + word[i..]);
            alternatives.Add(prefix + suffix);
            alternatives.Add(prefix + Letter + suffix);
            if (suffix.Length > 0)
            {
                alternatives.Add(prefix + suffix[0] + word[i] + suffix[1..]);
            }
        }

        return string.Join('|', alternatives);
    }

    private static string WholeWordPattern(string alternatives)
        => $@"(?i)(?<![\p{{L}}\p{{N}}])(?:{alternatives})(?![\p{{L}}\p{{N}}])";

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
