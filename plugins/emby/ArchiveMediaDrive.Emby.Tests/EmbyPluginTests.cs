using ArchiveMediaDrive.Core;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;

namespace ArchiveMediaDrive.Emby.Tests;

public sealed class EmbyPluginTests
{
    [Fact]
    public void CreatePagedResult_counts_every_playable_item_and_returns_the_requested_slice()
    {
        var pageItems = Enumerable.Range(0, 40)
            .Select(i => new ChannelItemDto
            {
                Name = $"item{i:00}",
                Id = $"play/item{i:00}",
                Kind = i == 39 ? ChannelItemKind.NonPlayable : ChannelItemKind.Media,
                MediaType = "Video",
                MediaUrl = $"https://archive.org/download/item/item{i:00}.mp4",
            })
            .ToList();

        var result = ArchiveMediaDriveChannel.CreatePagedResult(pageItems, 8, 5);

        Assert.Equal(39, result.TotalRecordCount);
        Assert.Equal(new[] { "item08", "item09", "item10", "item11", "item12" }, result.Items.Select(i => i.Name));
        Assert.All(result.Items, item => Assert.Equal(ChannelItemType.Media, item.Type));
    }

    [Fact]
    public void CreatePagedResult_without_a_limit_returns_every_playable_item()
    {
        var pageItems = new[]
        {
            new ChannelItemDto { Name = "first", Id = "play/first", Kind = ChannelItemKind.Media, MediaType = "Video" },
            new ChannelItemDto { Name = "hidden", Id = "hidden", Kind = ChannelItemKind.NonPlayable },
            new ChannelItemDto { Name = "second", Id = "play/second", Kind = ChannelItemKind.Media, MediaType = "Audio" },
        };

        var result = ArchiveMediaDriveChannel.CreatePagedResult(pageItems, null, null);

        Assert.Equal(2, result.TotalRecordCount);
        Assert.Equal(new[] { "first", "second" }, result.Items.Select(i => i.Name));
        Assert.Equal(ChannelMediaType.Video, result.Items[0].MediaType);
        Assert.Equal(ChannelMediaType.Audio, result.Items[1].MediaType);
    }

    [Fact]
    public async Task GetChannelItems_without_a_plugin_instance_returns_an_empty_page()
    {
        var channel = new ArchiveMediaDriveChannel();

        var result = await channel.GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None);

        Assert.Empty(result.Items);
        Assert.Equal(0, result.TotalRecordCount);
    }

    [Fact]
    public void PluginOptions_defaults_enable_the_channel_and_name_the_managed_library()
    {
        var options = new PluginOptions();

        Assert.True(options.ChannelEnabled);
        Assert.False(options.ManagedLibraryEnabled);
        Assert.Equal("Internet Archive", options.ManagedLibraryName);
        Assert.Empty(options.Sources);
    }
}
