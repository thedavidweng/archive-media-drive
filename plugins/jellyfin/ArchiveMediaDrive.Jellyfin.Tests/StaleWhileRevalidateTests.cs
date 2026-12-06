using ArchiveMediaDrive.Core;
using ArchiveMediaDrive.Jellyfin;
using MediaBrowser.Controller.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ArchiveMediaDrive.Jellyfin.Tests;

public sealed class StaleWhileRevalidateTests
{
    private sealed class MemoryStore : ISourceSnapshotStore
    {
        private readonly Dictionary<string, SourceSnapshot> _snapshots = new();

        public Task<SourceSnapshot?> GetAsync(string sourceId, CancellationToken cancellationToken)
            => Task.FromResult(_snapshots.TryGetValue(sourceId, out var s) ? s : null);

        public Task SaveAsync(SourceSnapshot snapshot, CancellationToken cancellationToken)
        {
            _snapshots[snapshot.SourceId] = snapshot;
            return Task.CompletedTask;
        }
    }

    private sealed class GatedResolver : IIaSourceResolver
    {
        private readonly TaskCompletionSource<bool> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public bool Fail;
        public bool Blocked = true;
        public IReadOnlyList<ResolvedItem> Result = new[] { new ResolvedItem { Identifier = "new-one", Title = "New One" } };

        public void Release() => _gate.TrySetResult(true);

        public async Task<IReadOnlyList<ResolvedItem>> ResolveAsync(SourceDefinition source, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            if (Blocked)
                await _gate.Task;
            if (Fail)
                throw new SourceContractException("Internet Archive search failed: 503");
            return Result;
        }
    }

    private sealed class NoGateway : IRcloneGateway
    {
        public Task<IReadOnlyList<RawNode>> ListAsync(string identifier, string relativePath, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RawNode>>(Array.Empty<RawNode>());

        public Task<Uri> GetPublicLinkAsync(string identifier, string relativePath, CancellationToken cancellationToken)
            => Task.FromResult(new Uri("https://archive.org/"));

        public Task<RcloneProbe> ProbeAsync(CancellationToken cancellationToken)
            => Task.FromResult(new RcloneProbe());
    }

    private static readonly SourceDefinition[] Sources =
    {
        new() { Id = "prelinger", Name = "Prelinger", Kind = SourceKind.Collection, Value = "prelinger", RefreshMinutes = 10080 },
    };

    private static SourceSnapshot Old(DateTimeOffset refreshedAt, string? error = null, DateTimeOffset? attempt = null) => new(
        "prelinger", "collection:prelinger", new[] { "old-one" }, refreshedAt, attempt ?? refreshedAt, 1, error,
        Items: new[] { new ResolvedItem { Identifier = "old-one", Title = "Old One" } });

    private static (ChannelMappingService Mapping, MemoryStore Store, GatedResolver Resolver) Create()
    {
        var store = new MemoryStore();
        var resolver = new GatedResolver();
        var mapping = new ChannelMappingService(new SourceRefreshService(resolver, store), store, new NoGateway());
        return (mapping, store, resolver);
    }

    private static SourceWarmupHostedService CreateWarmup(ChannelMappingService mapping)
        => new(mapping, () => Sources, () => new PluginConfiguration(), NullLogger<SourceWarmupHostedService>.Instance);

    [Fact]
    public async Task A_stale_list_is_served_immediately_while_a_refresh_runs_in_the_background()
    {
        var (mapping, store, resolver) = Create();
        await store.SaveAsync(Old(DateTimeOffset.UtcNow.AddDays(-9)), CancellationToken.None);

        var page = await mapping.GetItemsAsync("source/prelinger", Sources, CancellationToken.None);

        Assert.Equal("item/old-one", Assert.Single(page.Items).Id);
        Assert.Null(page.Warning);

        resolver.Release();
        await mapping.WaitForBackgroundRefreshesAsync();

        var after = await mapping.GetItemsAsync("source/prelinger", Sources, CancellationToken.None);
        Assert.Equal("item/new-one", Assert.Single(after.Items).Id);
        Assert.Equal(1, resolver.Calls);
    }

    [Fact]
    public async Task Many_requests_while_stale_start_only_one_refresh()
    {
        var (mapping, store, resolver) = Create();
        await store.SaveAsync(Old(DateTimeOffset.UtcNow.AddDays(-9)), CancellationToken.None);

        for (var i = 0; i < 5; i++)
            await mapping.GetItemsAsync("source/prelinger", Sources, CancellationToken.None);
        resolver.Release();
        await mapping.WaitForBackgroundRefreshesAsync();

        Assert.Equal(1, resolver.Calls);
    }

    [Fact]
    public async Task A_fresh_list_does_not_refresh_at_all()
    {
        var (mapping, store, resolver) = Create();
        await store.SaveAsync(Old(DateTimeOffset.UtcNow.AddDays(-2)), CancellationToken.None);

        await mapping.GetItemsAsync("source/prelinger", Sources, CancellationToken.None);
        await mapping.WaitForBackgroundRefreshesAsync();

        Assert.Equal(0, resolver.Calls);
    }

    [Fact]
    public async Task A_failed_background_refresh_keeps_the_last_good_list()
    {
        var (mapping, store, resolver) = Create();
        resolver.Fail = true;
        resolver.Blocked = false;
        await store.SaveAsync(Old(DateTimeOffset.UtcNow.AddDays(-9)), CancellationToken.None);

        await mapping.GetItemsAsync("source/prelinger", Sources, CancellationToken.None);
        await mapping.WaitForBackgroundRefreshesAsync();

        var page = await mapping.GetItemsAsync("source/prelinger", Sources, CancellationToken.None);
        Assert.Equal("item/old-one", Assert.Single(page.Items).Id);
        Assert.Contains("503", page.Warning);
    }

    [Fact]
    public async Task A_recent_failure_with_a_good_list_is_not_retried_on_every_click()
    {
        var (mapping, store, resolver) = Create();
        await store.SaveAsync(Old(DateTimeOffset.UtcNow.AddDays(-9), "boom", DateTimeOffset.UtcNow), CancellationToken.None);

        for (var i = 0; i < 3; i++)
        {
            var page = await mapping.GetItemsAsync("source/prelinger", Sources, CancellationToken.None);
            Assert.Single(page.Items);
        }

        await mapping.WaitForBackgroundRefreshesAsync();
        Assert.Equal(0, resolver.Calls);
    }

    [Fact]
    public async Task A_source_that_never_loaded_waits_for_its_first_load()
    {
        var (mapping, _, resolver) = Create();
        resolver.Blocked = false;

        var page = await mapping.GetItemsAsync("source/prelinger", Sources, CancellationToken.None);

        Assert.Equal("item/new-one", Assert.Single(page.Items).Id);
        Assert.Equal(1, resolver.Calls);
    }

    [Fact]
    public async Task Big_collections_open_as_decade_and_alphabet_folders_with_the_items_inside()
    {
        var (mapping, store, resolver) = Create();
        var items = Enumerable.Range(0, 3000).Select(i => new ResolvedItem
        {
            Identifier = "film" + i,
            Title = (char)('A' + i % 26) + " film " + i,
            Year = i % 2 == 0 ? 1940 + i % 30 : null,
        }).ToList();
        await store.SaveAsync(new SourceSnapshot("prelinger", "collection:prelinger", items.Select(i => i.Identifier).ToList(),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, items.Count, null, Items: items), CancellationToken.None);
        var service = new ChannelService(mapping, () => Sources, NullLogger<ChannelService>.Instance);

        var root = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "source/prelinger" }, CancellationToken.None);

        Assert.True(root.Items.Count is > 3 and < 100, $"expected a short list of folders, got {root.Items.Count}");
        Assert.All(root.Items, i => Assert.Equal(ChannelItemType.Folder, i.Type));
        Assert.Contains(root.Items, i => i.Name.StartsWith("1940s (", StringComparison.Ordinal));

        var inside = 0;
        var seen = new HashSet<string>();
        foreach (var folder in root.Items)
        {
            var page = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = folder.Id }, CancellationToken.None);
            Assert.True(page.Items.Count <= CatalogGrouping.MaxGroupSize);
            foreach (var item in page.Items)
            {
                Assert.StartsWith("item/film", item.Id);
                Assert.True(seen.Add(item.Id), "an item appeared in two folders");
                inside++;
            }
        }

        Assert.Equal(3000, inside);
        Assert.Equal(0, resolver.Calls);
    }

    [Fact]
    public async Task Small_collections_stay_a_flat_list()
    {
        var (mapping, store, _) = Create();
        await store.SaveAsync(Old(DateTimeOffset.UtcNow), CancellationToken.None);
        var service = new ChannelService(mapping, () => Sources, NullLogger<ChannelService>.Instance);

        var page = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "source/prelinger" }, CancellationToken.None);

        Assert.Equal("item/old-one", Assert.Single(page.Items).Id);
    }

    [Fact]
    public async Task Nightly_warm_up_refreshes_a_source_that_goes_stale_within_a_day_but_not_a_young_one()
    {
        var (mapping, store, resolver) = Create();
        resolver.Blocked = false;
        var warm = CreateWarmup(mapping);

        await store.SaveAsync(Old(DateTimeOffset.UtcNow.AddDays(-2)), CancellationToken.None);
        await warm.WarmAsync(SourceWarmupHostedService.NightlyLookAhead, "nightly", CancellationToken.None);
        Assert.Equal(0, resolver.Calls);

        await store.SaveAsync(Old(DateTimeOffset.UtcNow.AddDays(-6.5)), CancellationToken.None);
        await warm.WarmAsync(SourceWarmupHostedService.NightlyLookAhead, "nightly", CancellationToken.None);
        Assert.Equal(1, resolver.Calls);
        Assert.Equal("new-one", (await store.GetAsync("prelinger", CancellationToken.None))!.Catalog[0].Identifier);
    }

    [Fact]
    public async Task Startup_warm_up_loads_without_refreshing_a_fresh_list()
    {
        var (mapping, store, resolver) = Create();
        await store.SaveAsync(Old(DateTimeOffset.UtcNow.AddHours(-1)), CancellationToken.None);
        var warm = CreateWarmup(mapping);

        await warm.WarmAsync(TimeSpan.Zero, "startup", CancellationToken.None);

        Assert.Equal(0, resolver.Calls);
    }
}
