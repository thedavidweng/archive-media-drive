using System.Globalization;

namespace ArchiveMediaDrive.Core;

public sealed record CatalogGroup(string Key, string Name, int Count);

public static class CatalogGrouping
{
    public const int FlatLimit = 1000;
    public const int MaxGroupSize = 2000;

    private const int MinYear = 1880;
    private const int MaxYear = 2030;
    private const int MinDecade = MinYear / 10 * 10;
    private const int MaxDecade = MaxYear / 10 * 10;
    private const int DecadeSlotCount = (MaxDecade - MinDecade) / 10 + 1;
    private const int DecadeYearSlotCount = 10;
    private const int TokenSlotCount = 28;
    private const int NumberTokenIndex = 26;
    private const int OtherTokenIndex = 27;

    public static bool ShouldGroup(int itemCount) => itemCount > FlatLimit;

    public static IReadOnlyList<CatalogGroup> BuildGroups(IReadOnlyList<ResolvedItem> items)
    {
        Span<int> datedPrimaryCounts = stackalloc int[DecadeSlotCount];
        Span<int> datedSecondaryCounts = stackalloc int[DecadeSlotCount * DecadeYearSlotCount];
        Span<int> undatedPrimaryCounts = stackalloc int[TokenSlotCount];
        Span<int> undatedSecondaryCounts = stackalloc int[TokenSlotCount * TokenSlotCount];
        datedPrimaryCounts.Clear();
        datedSecondaryCounts.Clear();
        undatedPrimaryCounts.Clear();
        undatedSecondaryCounts.Clear();

        foreach (var item in items)
        {
            ClassifyItem(item, out var dated, out var primaryIndex, out var secondaryIndex);
            if (dated)
            {
                datedPrimaryCounts[primaryIndex]++;
                var yearIndex = secondaryIndex - (MinDecade + primaryIndex * 10);
                datedSecondaryCounts[primaryIndex * DecadeYearSlotCount + yearIndex]++;
            }
            else
            {
                undatedPrimaryCounts[primaryIndex]++;
                undatedSecondaryCounts[primaryIndex * TokenSlotCount + secondaryIndex]++;
            }
        }

        var groups = new List<CatalogGroup>();
        for (var decadeIndex = 0; decadeIndex < DecadeSlotCount; decadeIndex++)
        {
            var count = datedPrimaryCounts[decadeIndex];
            if (count == 0)
                continue;

            var decade = MinDecade + decadeIndex * 10;
            var primaryKey = "y" + decade.ToString(CultureInfo.InvariantCulture);
            if (count <= MaxGroupSize)
            {
                groups.Add(new CatalogGroup(primaryKey, PrimaryName(primaryKey), count));
                continue;
            }

            for (var yearIndex = 0; yearIndex < DecadeYearSlotCount; yearIndex++)
            {
                var subCount = datedSecondaryCounts[decadeIndex * DecadeYearSlotCount + yearIndex];
                if (subCount == 0)
                    continue;

                var year = (decade + yearIndex).ToString(CultureInfo.InvariantCulture);
                groups.Add(new CatalogGroup(primaryKey + "/" + year, year, subCount));
            }
        }

        for (var tokenIndex = 0; tokenIndex < TokenSlotCount; tokenIndex++)
        {
            var count = undatedPrimaryCounts[tokenIndex];
            if (count == 0)
                continue;

            var primaryKey = "n" + TokenKey(tokenIndex);
            if (count <= MaxGroupSize)
            {
                groups.Add(new CatalogGroup(primaryKey, PrimaryName(primaryKey), count));
                continue;
            }

            for (var secondaryIndex = 0; secondaryIndex < TokenSlotCount; secondaryIndex++)
            {
                var subCount = undatedSecondaryCounts[tokenIndex * TokenSlotCount + secondaryIndex];
                if (subCount == 0)
                    continue;

                var secondaryKey = TokenKey(secondaryIndex);
                groups.Add(new CatalogGroup(primaryKey + "/" + secondaryKey, SecondaryName(primaryKey, secondaryKey), subCount));
            }
        }

        return groups;
    }

    public static IReadOnlyList<ResolvedItem> SelectGroup(IReadOnlyList<ResolvedItem> items, string key)
    {
        if (!TryParseGroupKey(key, out var keyDated, out var keyPrimaryIndex, out var keySecondaryIndex, out var hasSecondary))
            return Array.Empty<ResolvedItem>();

        var selected = new List<ResolvedItem>();
        foreach (var item in items)
        {
            ClassifyItem(item, out var dated, out var primaryIndex, out var secondaryIndex);
            if (dated != keyDated || primaryIndex != keyPrimaryIndex)
                continue;
            if (hasSecondary && secondaryIndex != keySecondaryIndex)
                continue;
            selected.Add(item);
        }

        selected.Sort(CompareItems);
        return selected;
    }

    private static int CompareItems(ResolvedItem a, ResolvedItem b)
    {
        var byName = string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        if (byName != 0)
            return byName;
        return string.Compare(a.Identifier, b.Identifier, StringComparison.Ordinal);
    }

    internal static string PrimaryKey(ResolvedItem item)
    {
        if (item.Year is { } year && year >= MinYear && year <= MaxYear)
            return "y" + (year / 10 * 10).ToString(CultureInfo.InvariantCulture);

        TokenIndexes(item.DisplayName, out var first, out _);
        return "n" + TokenKey(first);
    }

    private static void ClassifyItem(ResolvedItem item, out bool dated, out int primaryIndex, out int secondaryIndex)
    {
        if (item.Year is { } year && year >= MinYear && year <= MaxYear)
        {
            dated = true;
            primaryIndex = (year / 10 * 10 - MinDecade) / 10;
            secondaryIndex = year;
            return;
        }

        dated = false;
        TokenIndexes(item.DisplayName, out primaryIndex, out secondaryIndex);
    }

    private static void TokenIndexes(string title, out int first, out int second)
    {
        first = OtherTokenIndex;
        second = OtherTokenIndex;
        var seenFirst = false;
        foreach (var c in title)
        {
            if (!char.IsLetterOrDigit(c))
                continue;

            var token = TokenIndex(c);
            if (!seenFirst)
            {
                first = token;
                seenFirst = true;
                continue;
            }

            second = token;
            return;
        }
    }

    private static int TokenIndex(char c)
    {
        if (char.IsDigit(c))
            return NumberTokenIndex;

        var upper = char.ToUpperInvariant(c);
        return upper >= 'A' && upper <= 'Z' ? upper - 'A' : OtherTokenIndex;
    }

    private static string TokenKey(int token) => token switch
    {
        NumberTokenIndex => "num",
        OtherTokenIndex => "other",
        _ => ((char)('A' + token)).ToString(),
    };

    private static bool TryParseGroupKey(string key, out bool dated, out int primaryIndex, out int secondaryIndex, out bool hasSecondary)
    {
        dated = false;
        primaryIndex = -1;
        secondaryIndex = -1;
        hasSecondary = false;

        var slash = key.IndexOf('/');
        var primaryLength = slash < 0 ? key.Length : slash;
        if (primaryLength == 0)
            return false;

        if (key[0] == 'y')
        {
            if (primaryLength != 5 || !TryParseDigits(key, 1, 4, out var decade) || decade < MinDecade || decade > MaxDecade || decade % 10 != 0)
                return false;

            dated = true;
            primaryIndex = (decade - MinDecade) / 10;
            if (slash < 0)
                return true;

            var secondaryLength = key.Length - slash - 1;
            if (secondaryLength != 4 || !TryParseDigits(key, slash + 1, 4, out var year))
                return false;

            secondaryIndex = year;
            hasSecondary = true;
            return true;
        }

        if (key[0] != 'n' || !TryParseToken(key, 1, primaryLength - 1, out primaryIndex))
            return false;

        if (slash < 0)
            return true;

        if (!TryParseToken(key, slash + 1, key.Length - slash - 1, out secondaryIndex))
            return false;

        hasSecondary = true;
        return true;
    }

    private static bool TryParseDigits(string value, int start, int length, out int number)
    {
        number = 0;
        if (start < 0 || length < 0 || start + length > value.Length)
            return false;

        for (var i = start; i < start + length; i++)
        {
            var c = value[i];
            if (c < '0' || c > '9')
                return false;
            number = number * 10 + c - '0';
        }

        return true;
    }

    private static bool TryParseToken(string value, int start, int length, out int token)
    {
        token = -1;
        if (start < 0 || length < 0 || start + length > value.Length)
            return false;

        if (length == 1)
        {
            var c = value[start];
            if (c < 'A' || c > 'Z')
                return false;
            token = c - 'A';
            return true;
        }

        if (length == 3 && value[start] == 'n' && value[start + 1] == 'u' && value[start + 2] == 'm')
        {
            token = NumberTokenIndex;
            return true;
        }

        if (length == 5 && value[start] == 'o' && value[start + 1] == 't' && value[start + 2] == 'h' && value[start + 3] == 'e' && value[start + 4] == 'r')
        {
            token = OtherTokenIndex;
            return true;
        }

        return false;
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
