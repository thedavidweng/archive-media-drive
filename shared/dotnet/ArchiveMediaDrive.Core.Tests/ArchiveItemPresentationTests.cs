using ArchiveMediaDrive.Core;
using Xunit;

namespace ArchiveMediaDrive.Core.Tests;

public sealed class ArchiveItemPresentationTests
{
    [Fact]
    public void SelectPreferredPlayable_prefers_h264_mp4_over_mpeg_and_audio_copies()
    {
        var nodes = new[]
        {
            new RawNode { Name = "film_512kb.mp4", Path = "film_512kb.mp4", Size = 5_000_000, Format = "MPEG4" },
            new RawNode { Name = "film.mpeg", Path = "film.mpeg", Size = 80_000_000, Format = "MPEG" },
            new RawNode { Name = "film.mp3", Path = "film.mp3", Size = 3_000_000, Format = "MP3" },
            new RawNode { Name = "film.mp4", Path = "film.mp4", Size = 40_000_000, Format = "h.264" },
        };

        var chosen = Assert.Single(ArchiveItemPresentation.SelectPreferredPlayable(nodes, atItemRoot: true));
        Assert.Equal("film.mp4", chosen.Name);

        var all = ArchiveItemPresentation.SelectPreferredPlayable(nodes, atItemRoot: false);
        Assert.Equal(4, all.Count);
    }
}
