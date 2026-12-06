using System.Globalization;

namespace ArchiveMediaDrive.Core;

public sealed record CatalogGroup(string Key, string Name, int Count);

public static class CatalogGrouping
{
    public const int FlatLimit = 1000;
    public const int MaxGroupSize = 2000;

    private const int MinYear = 1880;
    private const int MaxYear = 2030;

    public static bool ShouldGroup(int itemCount) => itemCount > FlatLimit;

    public static IReadOnlyList<CatalogGroup> BuildGroups(IReadOnlyList<ResolvedItem> items)
    {
        var level1 = items.GroupBy(PrimaryKey, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var groups = new List<CatalogGroup>();

        foreach (var pair in level1)
        {
            if (pair.Value.Count <= MaxGroupSize)
            {
                groups.Add(new CatalogGroup(pair.Key, PrimaryName(pair.Key), pair.Value.Count));
                continue;
            }

            foreach (var sub in pair.Value.GroupBy(i => SecondaryKey(pair.Key, i), StringComparer.Ordinal))
            {
                var key = pair.Key + "/" + sub.Key;
                groups.Add(new CatalogGroup(key, SecondaryName(pair.Key, sub.Key), sub.Count()));
            }
        }

        return groups
            .OrderBy(g => g.Key.StartsWith("y", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
    }

    public static IReadOnlyList<ResolvedItem> SelectGroup(IReadOnlyList<ResolvedItem> items, string key)
    {
        var parts = key.Split(new[] { '/' }, 2);
        var primary = parts[0];
        var secondary = parts.Length > 1 ? parts[1] : null;

        var selected = items.Where(i => string.Equals(PrimaryKey(i), primary, StringComparison.Ordinal));
        if (secondary is not null)
            selected = selected.Where(i => string.Equals(SecondaryKey(primary, i), secondary, StringComparison.Ordinal));

        return selected
            .OrderBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Identifier, StringComparer.Ordinal)
            .ToList();
    }

    internal static string PrimaryKey(ResolvedItem item)
    {
        if (item.Year is { } year && year >= MinYear && year <= MaxYear)
            return "y" + (year / 10 * 10).ToString(CultureInfo.InvariantCulture);
        return "n" + TokenAt(item.DisplayName, 0);
    }

    private static string SecondaryKey(string primary, ResolvedItem item)
        => primary.StartsWith("y", StringComparison.Ordinal)
            ? (item.Year ?? 0).ToString(CultureInfo.InvariantCulture)
            : TokenAt(item.DisplayName, 1);

    private static string TokenAt(string title, int index)
    {
        var seen = 0;
        foreach (var c in title)
        {
            if (!char.IsLetterOrDigit(c))
                continue;
            if (seen++ < index)
                continue;
            if (char.IsDigit(c))
                return "num";
            var upper = char.ToUpperInvariant(c);
            return upper >= 'A' && upper <= 'Z' ? upper.ToString() : "other";
        }

        return "other";
    }

    private static string TokenLabel(string token) => token switch
    {
        "num" => "0-9",
        "other" => "Other",
        _ => token,
    };

    private static string PrimaryName(string key)
        => key.StartsWith("y", StringComparison.Ordinal)
            ? key.Substring(1) + "s"
            : "Undated - " + TokenLabel(key.Substring(1));

    private static string SecondaryName(string primary, string sub)
    {
        if (primary.StartsWith("y", StringComparison.Ordinal))
            return sub;

        var first = primary.Substring(1);
        var label = (first == "num" || first == "other" || sub == "num" || sub == "other")
            ? TokenLabel(first) + " / " + TokenLabel(sub)
            : first + sub.ToLowerInvariant();
        return "Undated - " + label;
    }
}
