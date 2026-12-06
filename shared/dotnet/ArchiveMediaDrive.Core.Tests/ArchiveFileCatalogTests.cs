using System.Text.Json;
using ArchiveMediaDrive.Core;
using Xunit;

namespace ArchiveMediaDrive.Core.Tests;

public sealed class ArchiveFileCatalogTests
{
    [Fact]
    public void ParseFiles_keeps_root_videos_and_skips_thumbs_and_history()
    {
        const string json = """
            {"files":[
              {"name":"000696or697.mp4","format":"MPEG4","size":"1460919152","length":"938.94"},
              {"name":"000696or697.ia.mp4","format":"h.264 IA","size":"82122262"},
              {"name":"__ia_thumb.jpg","format":"Item Tile","size":"6125"},
              {"name":"000696or697_meta.xml","format":"Metadata"},
              {"name":"000696or697.thumbs/000696or697_000001.jpg","format":"Thumbnail"},
              {"name":"history/files/x","format":"Storj Upload Trigger"}
            ]}
            """;
        var nodes = ArchiveFileCatalog.ParseFiles("000696or697", JsonDocument.Parse(json).RootElement);

        Assert.Equal(new[] { "000696or697.mp4", "000696or697.ia.mp4", "__ia_thumb.jpg", "000696or697_meta.xml" },
            nodes.Select(n => n.Name));
        Assert.Equal(1460919152, nodes[0].Size);
        Assert.True(ChannelMappingService.IsVideo(nodes[0]));
        Assert.False(ChannelMappingService.IsVideo(nodes[2]));
    }
}
