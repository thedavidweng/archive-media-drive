using ArchiveMediaDrive.Core;
using ArchiveMediaDrive.Jellyfin;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ArchiveMediaDrive.Jellyfin.Tests;

public sealed class ChannelMappingTests
{
    private sealed class FakeResolver : IIaSourceResolver
    {
        public Task<IReadOnlyList<ResolvedItem>> ResolveAsync(SourceDefinition source, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ResolvedItem>>(new[]
            {
                new ResolvedItem { Identifier = "alpha", Title = "Alpha Picture", Year = 1940, Description = "A test film.", Runtime = "10 min" },
                new ResolvedItem { Identifier = "beta" },
            });
    }

    private sealed class FakeGateway : IRcloneGateway
    {
        public Task<IReadOnlyList<RawNode>> ListAsync(string identifier, string relativePath, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RawNode>>(new[]
            {
                new RawNode { Kind = RawNodeKind.File, Name = "alpha.mp4", Path = "alpha.mp4", Identifier = identifier, Size = 1000, Format = "MPEG4" },
                new RawNode { Kind = RawNodeKind.Directory, Name = "thumbs", Path = "thumbs", Identifier = identifier },
                new RawNode { Kind = RawNodeKind.File, Name = "alpha.srt", Path = "alpha.srt", Identifier = identifier, Size = 200, Format = "SubRip" },
            });

        public Task<Uri> GetPublicLinkAsync(string identifier, string relativePath, CancellationToken cancellationToken)
            => Task.FromResult(new Uri($"https://archive.org/download/{identifier}/{relativePath}"));

        public Task<RcloneProbe> ProbeAsync(CancellationToken cancellationToken)
            => Task.FromResult(new RcloneProbe { Version = "v1.74.4", Platform = "linux", Architecture = "arm64" });
    }

    private sealed class FakeStore : ISourceSnapshotStore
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

    private static SourceDefinition[] Sources => new[]
    {
        new SourceDefinition { Id = "prelinger", Name = "Prelinger", Kind = SourceKind.Collection, Value = "prelinger" },
        new SourceDefinition { Id = "tripdown", Name = "Trip Down", Kind = SourceKind.Item, Value = "TripDown1905" },
    };

    private sealed class ConfigurableGateway : IRcloneGateway
    {
        public List<RawNode> Nodes { get; } = new();

        public Task<IReadOnlyList<RawNode>> ListAsync(string identifier, string relativePath, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RawNode>>(Nodes);

        public Task<Uri> GetPublicLinkAsync(string identifier, string relativePath, CancellationToken cancellationToken)
            => Task.FromResult(new Uri($"https://archive.org/download/{identifier}/{relativePath}"));

        public Task<RcloneProbe> ProbeAsync(CancellationToken cancellationToken)
            => Task.FromResult(new RcloneProbe { Version = "v1.74.4", Platform = "linux", Architecture = "arm64" });
    }

    private static ChannelService CreateService(IRcloneGateway? gateway = null)
    {
        var store = new FakeStore();
        var refresh = new SourceRefreshService(new FakeResolver(), store);
        var mapping = new ChannelMappingService(refresh, store, gateway ?? new FakeGateway());
        return new ChannelService(mapping, () => Sources, NullLogger<ChannelService>.Instance);
    }

    [Fact]
    public async Task Root_folder_lists_configured_sources_as_folders()
    {
        var service = CreateService();

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "" }, CancellationToken.None);

        Assert.Equal(2, result.Items.Count);
        Assert.All(result.Items, item => Assert.Equal(ChannelItemType.Folder, item.Type));
        Assert.Contains(result.Items, i => i.Name == "Prelinger");
        Assert.Contains(result.Items, i => i.Name == "Trip Down");
    }

    [Fact]
    public async Task Source_folder_lists_each_title_as_a_playable_video_with_its_real_name()
    {
        var service = CreateService();

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "source/prelinger" }, CancellationToken.None);

        Assert.Equal(2, result.Items.Count);
        Assert.All(result.Items, item => Assert.Equal(ChannelItemType.Media, item.Type));
        var alpha = Assert.Single(result.Items, i => i.Id == "play/alpha");
        Assert.Equal("Alpha Picture", alpha.Name);
        Assert.Equal(ChannelMediaContentType.Movie, alpha.ContentType);
        Assert.Equal("https://archive.org/services/img/alpha", alpha.ImageUrl);
        Assert.Equal(1940, alpha.ProductionYear);
        Assert.Equal("A test film.", alpha.Overview);
        Assert.Equal(TimeSpan.FromMinutes(10).Ticks, alpha.RunTimeTicks);
        Assert.Contains("archive.org/download/alpha/alpha.mp4", Assert.Single(alpha.MediaSources).Path);
        var beta = Assert.Single(result.Items, i => i.Id == "play/beta");
        Assert.Equal("beta", beta.Name);
        Assert.Equal("https://archive.org/services/img/beta", beta.ImageUrl);
    }

    [Fact]
    public async Task Identifier_only_snapshot_is_refreshed_so_titles_are_filled_in()
    {
        var resolver = new FlakyResolver { Fail = false };
        var store = new FakeStore();
        await store.SaveAsync(new SourceSnapshot(
            "prelinger",
            "collection:prelinger",
            new[] { "old-id" },
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            1,
            null,
            Items: null), CancellationToken.None);
        var mapping = new ChannelMappingService(new SourceRefreshService(resolver, store), store, new FakeGateway());

        var page = await mapping.GetItemsAsync("source/prelinger", Sources, CancellationToken.None);

        Assert.Equal(1, resolver.Calls);
        Assert.Equal(new[] { "play/alpha", "play/beta" }, page.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task Item_folder_lists_the_video_and_hides_the_thumbs_folder_and_subtitles()
    {
        var service = CreateService();

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "item/alpha" }, CancellationToken.None);

        var mp4 = Assert.Single(result.Items);
        Assert.Equal("alpha.mp4", mp4.Name);
        Assert.Equal(ChannelItemType.Media, mp4.Type);
    }

    [Fact]
    public async Task Media_item_has_public_url_as_media_source()
    {
        var service = CreateService();

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "item/alpha" }, CancellationToken.None);

        var mp4 = result.Items.First(i => i.Name == "alpha.mp4");
        Assert.NotEmpty(mp4.MediaSources);
        var source = mp4.MediaSources[0];
        Assert.Contains("archive.org/download/alpha/alpha.mp4", source.Path);
    }

    [Fact]
    public async Task Subdirectory_navigation_uses_relative_path()
    {
        var service = CreateService();

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "item/alpha/thumbs" }, CancellationToken.None);

        Assert.NotEmpty(result.Items);
    }

    [Fact]
    public async Task Media_source_is_a_plain_remote_http_source_that_lets_Jellyfin_decide()
    {
        var service = CreateService();

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "item/alpha" }, CancellationToken.None);

        var mp4 = Assert.Single(result.Items, i => i.Type == ChannelItemType.Media);
        var source = Assert.Single(mp4.MediaSources);
        Assert.Equal(MediaProtocol.Http, source.Protocol);
        Assert.True(source.IsRemote);
        Assert.True(source.SupportsProbing);
        Assert.Contains("archive.org/download/alpha/alpha.mp4", source.Path);
        Assert.True(string.IsNullOrEmpty(source.Id));
        Assert.Empty(source.MediaStreams);
        Assert.Null(source.Container);
        Assert.Null(source.Bitrate);
        Assert.Empty(source.RequiredHttpHeaders);
    }

    [Fact]
    public async Task Media_items_have_an_id_so_Jellyfin_does_not_merge_them()
    {
        var service = CreateService();

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "item/alpha" }, CancellationToken.None);

        var media = result.Items.Where(i => i.Type == ChannelItemType.Media).ToArray();
        Assert.NotEmpty(media);
        Assert.All(media, i => Assert.False(string.IsNullOrWhiteSpace(i.Id)));
        Assert.Equal(media.Length, media.Select(i => i.Id).Distinct().Count());
    }

    [Fact]
    public void Channel_asks_Jellyfin_to_probe_the_real_file_so_streams_and_duration_are_known()
    {
        var channel = new ArchiveMediaDriveChannel(CreateService());

        Assert.IsAssignableFrom<ISupportsMediaProbe>(channel);
    }

    [Fact]
    public void Channel_advertises_video_and_audio_content()
    {
        var channel = new ArchiveMediaDriveChannel(CreateService());
        var features = channel.GetChannelFeatures();

        Assert.Contains(ChannelMediaType.Video, features.MediaTypes);
        Assert.Contains(ChannelMediaType.Audio, features.MediaTypes);
        Assert.Contains(ChannelMediaContentType.Movie, features.ContentTypes);
    }

    [Fact]
    public async Task Item_root_keeps_only_the_preferred_mp4()
    {
        var gateway = new ConfigurableGateway
        {
            Nodes =
            {
                new RawNode { Kind = RawNodeKind.File, Name = "film_512kb.mp4", Path = "film_512kb.mp4", Size = 5_000_000, Format = "MPEG4" },
                new RawNode { Kind = RawNodeKind.File, Name = "film.mpeg", Path = "film.mpeg", Size = 80_000_000, Format = "MPEG" },
                new RawNode { Kind = RawNodeKind.File, Name = "film.mp3", Path = "film.mp3", Size = 3_000_000, Format = "MP3" },
                new RawNode { Kind = RawNodeKind.File, Name = "film.mp4", Path = "film.mp4", Size = 40_000_000, Format = "h.264" },
                new RawNode { Kind = RawNodeKind.Directory, Name = "extras", Path = "extras" },
            },
        };
        var service = CreateService(gateway);

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "item/alpha" }, CancellationToken.None);

        var media = result.Items.Where(i => i.Type == ChannelItemType.Media).ToArray();
        var file = Assert.Single(media);
        Assert.Equal("film.mp4", file.Name);
        Assert.Equal(ChannelMediaContentType.Movie, file.ContentType);
        Assert.Equal(ChannelMediaType.Video, file.MediaType);
        Assert.Contains(result.Items, i => i.Name == "extras" && i.Type == ChannelItemType.Folder);
    }

    [Fact]
    public async Task Subdirectory_keeps_every_playable_file()
    {
        var gateway = new ConfigurableGateway
        {
            Nodes =
            {
                new RawNode { Kind = RawNodeKind.File, Name = "clip.mp4", Path = "extras/clip.mp4", Size = 1000, Format = "MPEG4" },
                new RawNode { Kind = RawNodeKind.File, Name = "clip.mpeg", Path = "extras/clip.mpeg", Size = 2000, Format = "MPEG" },
            },
        };
        var service = CreateService(gateway);

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "item/alpha/extras" }, CancellationToken.None);

        Assert.Equal(2, result.Items.Count(i => i.Type == ChannelItemType.Media));
    }

    [Fact]
    public async Task Paginated_browse_counts_all_media_and_returns_only_the_requested_slice()
    {
        var gateway = new PathGateway();
        gateway.Listings["extras"] = Enumerable.Range(0, 30)
            .Select(i => F($"clip{i:00}.mp4", path: $"extras/clip{i:00}.mp4"))
            .ToList();
        var service = CreateService(gateway);

        var result = await service.GetChannelItemsAsync(
            new InternalChannelItemQuery { FolderId = "item/alpha/extras", StartIndex = 7, Limit = 5 },
            CancellationToken.None);

        Assert.Equal(30, result.TotalRecordCount);
        Assert.Equal(new[] { "clip07.mp4", "clip08.mp4", "clip09.mp4", "clip10.mp4", "clip11.mp4" }, result.Items.Select(i => i.Name));
    }

    private sealed class PathGateway : IRcloneGateway
    {
        public Dictionary<string, List<RawNode>> Listings { get; } = new();
        public List<string> Asked { get; } = new();

        public Task<IReadOnlyList<RawNode>> ListAsync(string identifier, string relativePath, CancellationToken cancellationToken)
        {
            Asked.Add(relativePath);
            return Task.FromResult<IReadOnlyList<RawNode>>(Listings.TryGetValue(relativePath, out var l) ? l : new List<RawNode>());
        }

        public Task<Uri> GetPublicLinkAsync(string identifier, string relativePath, CancellationToken cancellationToken)
            => Task.FromResult(new Uri($"https://archive.org/download/{identifier}/{relativePath}"));

        public Task<RcloneProbe> ProbeAsync(CancellationToken cancellationToken)
            => Task.FromResult(new RcloneProbe());
    }

    private static RawNode F(string name, string? format = null, long size = 1000, string? path = null)
        => new() { Kind = RawNodeKind.File, Name = name, Path = path ?? name, Size = size, Format = format };

    private static RawNode D(string name, string? path = null)
        => new() { Kind = RawNodeKind.Directory, Name = name, Path = path ?? name };

    [Fact]
    public async Task Item_folder_shows_only_the_video_file_not_thumbnails_or_history()
    {
        var gateway = new PathGateway();
        gateway.Listings[""] = new List<RawNode>
        {
            F("000696or697.mp4", "h.264", 90_000_000),
            F("000696or697_512kb.mp4", "512Kb MPEG4", 10_000_000),
            F("__ia_thumb.jpg", "Item Tile"),
            F("000696or697_archive.torrent", "Archive BitTorrent"),
            F("000696or697_files.xml", "Metadata"),
            F("000696or697_meta.xml", "Metadata"),
            F("000696or697_meta.sqlite", "Metadata"),
            F("000696or697_reviews.xml", "Metadata"),
            F("poster.png", "PNG"),
            F("anim.gif", "Animated GIF"),
            F("000696or697.mp3", "VBR MP3", 4_000_000),
            D(".thumbs"),
            D("000696or697.thumbs"),
            D("history"),
        };
        var service = CreateService(gateway);

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "item/000696or697" }, CancellationToken.None);

        var only = Assert.Single(result.Items);
        Assert.Equal("000696or697.mp4", only.Name);
        Assert.Equal(ChannelItemType.Media, only.Type);
        Assert.DoesNotContain(".thumbs", gateway.Asked);
        Assert.DoesNotContain("history", gateway.Asked);
        Assert.DoesNotContain("000696or697.thumbs", gateway.Asked);
    }

    [Fact]
    public async Task A_video_two_folders_down_keeps_its_parent_folder_visible()
    {
        var gateway = new PathGateway();
        gateway.Listings[""] = new List<RawNode> { D("extras"), D("junkonly") };
        gateway.Listings["extras"] = new List<RawNode> { D("clips", "extras/clips"), F("readme.txt", path: "extras/readme.txt") };
        gateway.Listings["extras/clips"] = new List<RawNode> { F("a.mp4", path: "extras/clips/a.mp4") };
        gateway.Listings["junkonly"] = new List<RawNode> { D("deep", "junkonly/deep") };
        gateway.Listings["junkonly/deep"] = new List<RawNode> { F("a.jpg", path: "junkonly/deep/a.jpg") };
        var service = CreateService(gateway);

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "item/alpha" }, CancellationToken.None);

        Assert.Equal("extras", Assert.Single(result.Items).Name);
    }

    [Fact]
    public async Task A_subfolder_is_shown_only_when_it_contains_video()
    {
        var gateway = new PathGateway();
        gateway.Listings[""] = new List<RawNode> { F("main.mp4"), D("extras"), D("stills"), D("misc") };
        gateway.Listings["extras"] = new List<RawNode> { F("trailer.mkv", path: "extras/trailer.mkv"), F("notes.txt", path: "extras/notes.txt") };
        gateway.Listings["stills"] = new List<RawNode> { F("a.jpg", path: "stills/a.jpg"), F("b.png", path: "stills/b.png") };
        gateway.Listings["misc"] = new List<RawNode> { F("x.xml", path: "misc/x.xml") };
        var service = CreateService(gateway);

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "item/alpha" }, CancellationToken.None);

        Assert.Equal(new[] { "extras", "main.mp4" }, result.Items.Select(i => i.Name).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Inside_a_subfolder_every_video_is_kept_and_nothing_else()
    {
        var gateway = new PathGateway();
        gateway.Listings["extras"] = new List<RawNode>
        {
            F("a.mp4", path: "extras/a.mp4"), F("b.mpeg", path: "extras/b.mpeg"), F("c.ogv", path: "extras/c.ogv"),
            F("cover.jpg", path: "extras/cover.jpg"), F("a.mp3", path: "extras/a.mp3"),
        };
        var service = CreateService(gateway);

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "item/alpha/extras" }, CancellationToken.None);

        Assert.Equal(new[] { "a.mp4", "b.mpeg", "c.ogv" }, result.Items.Select(i => i.Name).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_audio_only_item_still_shows_its_audio_file()
    {
        var gateway = new PathGateway();
        gateway.Listings[""] = new List<RawNode> { F("song.mp3", "VBR MP3", 3_000_000), F("__ia_thumb.jpg"), D(".thumbs"), D("history") };
        var service = CreateService(gateway);

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "item/alpha" }, CancellationToken.None);

        var only = Assert.Single(result.Items);
        Assert.Equal("song.mp3", only.Name);
        Assert.Equal(ChannelMediaType.Audio, only.MediaType);
    }

    [Theory]
    [InlineData("clip.mp4", null, true)]
    [InlineData("clip.m4v", null, true)]
    [InlineData("clip.mkv", null, true)]
    [InlineData("clip.ogv", null, true)]
    [InlineData("clip.avi", null, true)]
    [InlineData("clip.mpeg", null, true)]
    [InlineData("clip.mpg", null, true)]
    [InlineData("clip.webm", null, true)]
    [InlineData("clip.bin", "MPEG4", true)]
    [InlineData("__ia_thumb.jpg", "Item Tile", false)]
    [InlineData("pic.png", "PNG", false)]
    [InlineData("pic.gif", "Animated GIF", false)]
    [InlineData("x_files.xml", "Metadata", false)]
    [InlineData("x_meta.xml", "Metadata", false)]
    [InlineData("x_reviews.xml", "Metadata", false)]
    [InlineData("x_meta.sqlite", "Metadata", false)]
    [InlineData("x_archive.torrent", "Archive BitTorrent", false)]
    [InlineData("x.srt", "SubRip", false)]
    [InlineData("x.mp3", "VBR MP3", false)]
    public void IsVideo_accepts_video_only(string name, string? format, bool expected)
    {
        Assert.Equal(expected, ChannelMappingService.IsVideo(new RawNode { Kind = RawNodeKind.File, Name = name, Format = format }));
    }

    private sealed class FlakyResolver : IIaSourceResolver
    {
        public int Calls;
        public bool Fail = true;

        public Task<IReadOnlyList<ResolvedItem>> ResolveAsync(SourceDefinition source, CancellationToken cancellationToken)
        {
            Calls++;
            if (Fail) throw new SourceContractException("Internet Archive search failed: 507 InsufficientStorage");
            return Task.FromResult<IReadOnlyList<ResolvedItem>>(ArchiveItemPresentation.FromIdentifiers("alpha", "beta"));
        }
    }

    [Fact]
    public async Task Source_folder_failure_is_reported_not_returned_as_an_empty_list()
    {
        var resolver = new FlakyResolver();
        var store = new FakeStore();
        var mapping = new ChannelMappingService(new SourceRefreshService(resolver, store), store, new FakeGateway());
        var service = new ChannelService(mapping, () => Sources, NullLogger<ChannelService>.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "source/prelinger" }, CancellationToken.None));

        Assert.Contains("507", ex.Message);
    }

    [Fact]
    public async Task Failed_source_refresh_is_retried_instead_of_waiting_for_the_refresh_interval()
    {
        var resolver = new FlakyResolver();
        var store = new FakeStore();
        await store.SaveAsync(new SourceSnapshot("prelinger", "collection:prelinger", Array.Empty<string>(),
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(-5), 0, "Internet Archive search failed: 507"), CancellationToken.None);
        resolver.Fail = false;
        var mapping = new ChannelMappingService(new SourceRefreshService(resolver, store), store, new FakeGateway());
        var service = new ChannelService(mapping, () => Sources, NullLogger<ChannelService>.Instance);

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "source/prelinger" }, CancellationToken.None);

        Assert.Equal(2, result.Items.Count);
        Assert.Equal(1, resolver.Calls);
    }

    [Fact]
    public async Task Failed_refresh_is_not_hammered_on_every_click()
    {
        var resolver = new FlakyResolver();
        var store = new FakeStore();
        var mapping = new ChannelMappingService(new SourceRefreshService(resolver, store), store, new FakeGateway());

        var first = await mapping.GetItemsAsync("source/prelinger", Sources, CancellationToken.None);
        var second = await mapping.GetItemsAsync("source/prelinger", Sources, CancellationToken.None);

        Assert.NotNull(first.Warning);
        Assert.NotNull(second.Warning);
        Assert.Equal(1, resolver.Calls);
    }

    [Fact]
    public async Task Root_collection_folder_uses_the_collection_thumbnail()
    {
        var service = CreateService();

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "" }, CancellationToken.None);

        var prelinger = Assert.Single(result.Items, i => i.Name == "Prelinger");
        Assert.Equal("https://archive.org/services/img/prelinger", prelinger.ImageUrl);
        var trip = Assert.Single(result.Items, i => i.Name == "Trip Down");
        Assert.Equal("https://archive.org/services/img/TripDown1905", trip.ImageUrl);
    }

    [Fact]
    public async Task Media_files_reuse_the_item_thumbnail()
    {
        var service = CreateService();

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "item/alpha" }, CancellationToken.None);

        Assert.All(result.Items, i => Assert.Equal("https://archive.org/services/img/alpha", i.ImageUrl));
    }

    [Fact]
    public void Channel_advertises_primary_images_and_a_new_data_version()
    {
        var channel = new ArchiveMediaDriveChannel(CreateService());

        Assert.Equal("3", channel.DataVersion);
        Assert.Contains(ImageType.Primary, channel.GetSupportedChannelImages());
    }

    [Fact]
    public async Task An_item_with_two_distinct_films_stays_a_folder()
    {
        var gateway = new PathGateway();
        gateway.Listings[""] = new List<RawNode>
        {
            F("reel1.mp4", "h.264", 50_000_000),
            F("reel2.mp4", "h.264", 50_000_000),
        };
        var store = new FakeStore();
        var refresh = new SourceRefreshService(new FakeResolver(), store);
        var mapping = new ChannelMappingService(refresh, store, gateway);
        var service = new ChannelService(mapping, () => Sources, NullLogger<ChannelService>.Instance);

        var result = await service.GetChannelItemsAsync(new InternalChannelItemQuery { FolderId = "source/prelinger" }, CancellationToken.None);

        var alpha = Assert.Single(result.Items, i => i.Name == "Alpha Picture");
        Assert.Equal(ChannelItemType.Folder, alpha.Type);
        Assert.Equal("item/alpha", alpha.Id);
    }
}
