using ArchiveMediaDrive.Core;
using Xunit;

namespace ArchiveMediaDrive.Core.Tests;

public sealed class CatalogGroupingTests
{
    private static List<ResolvedItem> Catalog(int count)
    {
        var items = new List<ResolvedItem>();
        var letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        for (var i = 0; i < count; i++)
        {
            var year = i % 3 == 0 ? 1930 + (i % 60) : (int?)null;
            items.Add(new ResolvedItem
            {
                Identifier = "id" + i,
                Title = letters[i % 26] + "title " + i,
                Year = year,
            });
        }

        return items;
    }

    [Fact]
    public void Small_collections_stay_flat()
    {
        Assert.False(CatalogGrouping.ShouldGroup(CatalogGrouping.FlatLimit));
        Assert.True(CatalogGrouping.ShouldGroup(CatalogGrouping.FlatLimit + 1));
    }

    [Fact]
    public void Items_with_a_year_go_to_a_decade_and_the_rest_to_an_alphabet_folder()
    {
        var items = new List<ResolvedItem>
        {
            new() { Identifier = "a", Title = "Alpha", Year = 1947 },
            new() { Identifier = "b", Title = "Beta" },
            new() { Identifier = "c", Title = "7 Days" },
            new() { Identifier = "d", Title = "!!! Wow" },
            new() { Identifier = "e", Title = "Épée" },
        };

        var names = CatalogGrouping.BuildGroups(items).Select(g => g.Name).ToArray();

        Assert.Equal(new[] { "1940s", "Undated - B", "Undated - W", "Undated - 0-9", "Undated - Other" }, names);
        Assert.Equal(new[] { "a" }, CatalogGrouping.SelectGroup(items, "y1940").Select(i => i.Identifier));
        Assert.Equal(new[] { "c" }, CatalogGrouping.SelectGroup(items, "nnum").Select(i => i.Identifier));
    }

    [Fact]
    public void Decades_are_listed_before_undated_folders()
    {
        var groups = CatalogGrouping.BuildGroups(Catalog(2000));

        var firstUndated = groups.ToList().FindIndex(g => g.Name.StartsWith("Undated", StringComparison.Ordinal));
        Assert.True(firstUndated > 0);
        Assert.All(groups.Take(firstUndated), g => Assert.EndsWith("s", g.Name));
        Assert.All(groups.Skip(firstUndated), g => Assert.StartsWith("Undated", g.Name));
    }

    [Fact]
    public void Every_item_lands_in_exactly_one_group_and_no_group_is_too_big()
    {
        var items = Catalog(12000);

        var groups = CatalogGrouping.BuildGroups(items);

        Assert.All(groups, g => Assert.True(g.Count <= CatalogGrouping.MaxGroupSize, $"{g.Name} has {g.Count}"));
        Assert.Equal(items.Count, groups.Sum(g => g.Count));
        Assert.Equal(groups.Count, groups.Select(g => g.Key).Distinct().Count());

        var selected = groups.SelectMany(g => CatalogGrouping.SelectGroup(items, g.Key)).Select(i => i.Identifier).ToList();
        Assert.Equal(items.Count, selected.Count);
        Assert.Equal(items.Count, selected.Distinct().Count());
        foreach (var g in groups)
            Assert.Equal(g.Count, CatalogGrouping.SelectGroup(items, g.Key).Count);
    }

    [Fact]
    public void An_oversized_letter_folder_is_split_by_the_second_letter()
    {
        var items = Enumerable.Range(0, 3000)
            .Select(i => new ResolvedItem { Identifier = "t" + i, Title = "T" + (char)('a' + i % 20) + i })
            .ToList();

        var groups = CatalogGrouping.BuildGroups(items);

        Assert.True(groups.Count > 1);
        Assert.All(groups, g => Assert.StartsWith("Undated - T", g.Name));
        Assert.Contains(groups, g => g.Name == "Undated - Ta");
    }

    [Fact]
    public void An_oversized_decade_is_split_by_year()
    {
        var items = Enumerable.Range(0, 4500)
            .Select(i => new ResolvedItem { Identifier = "f" + i, Title = "Film " + i, Year = 1950 + i % 10 })
            .ToList();

        var groups = CatalogGrouping.BuildGroups(items);

        Assert.Equal(10, groups.Count);
        Assert.Equal(Enumerable.Range(1950, 10).Select(y => y.ToString()), groups.Select(g => g.Name));
        Assert.Equal(450, CatalogGrouping.SelectGroup(items, "y1950/1953").Count);
    }

    [Fact]
    public void Boundary_years_use_the_extreme_decades()
    {
        var items = new[]
        {
            new ResolvedItem { Identifier = "first", Title = "First", Year = 1880 },
            new ResolvedItem { Identifier = "last", Title = "Last", Year = 2030 },
        };

        var groups = CatalogGrouping.BuildGroups(items);

        Assert.Equal(new[] { "y1880", "y2030" }, groups.Select(g => g.Key));
        Assert.Equal(new[] { "first" }, CatalogGrouping.SelectGroup(items, "y1880").Select(i => i.Identifier));
        Assert.Equal(new[] { "last" }, CatalogGrouping.SelectGroup(items, "y2030").Select(i => i.Identifier));
    }

    [Fact]
    public void Malformed_group_keys_select_nothing()
    {
        var items = new[]
        {
            new ResolvedItem { Identifier = "a", Title = "Alpha", Year = 1947 },
            new ResolvedItem { Identifier = "b", Title = "Beta" },
        };

        Assert.Empty(CatalogGrouping.SelectGroup(items, "y1940/1947/extra"));
        Assert.Empty(CatalogGrouping.SelectGroup(items, "nB/"));
        Assert.Empty(CatalogGrouping.SelectGroup(items, "not-a-group"));
    }

    [Fact]
    public void Nonsense_years_are_treated_as_undated()
    {
        var groups = CatalogGrouping.BuildGroups(new[]
        {
            new ResolvedItem { Identifier = "x", Title = "Xylophone", Year = 17 },
            new ResolvedItem { Identifier = "y", Title = "Yacht", Year = 9999 },
        });

        Assert.All(groups, g => Assert.StartsWith("Undated", g.Name));
    }
}
