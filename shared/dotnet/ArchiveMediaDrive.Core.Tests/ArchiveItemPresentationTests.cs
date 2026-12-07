using ArchiveMediaDrive.Core;
using Xunit;

namespace ArchiveMediaDrive.Core.Tests;

public sealed class ArchiveItemPresentationTests
{
    [Theory]
    [InlineData("10 min", 10)]
    [InlineData("00:10:00", 10)]
    [InlineData("1:23:45", 83.75)]
    [InlineData("7:05", 7 + 5.0 / 60)]
    public void ParseRuntimeTicks_understands_common_archive_formats(string runtime, double minutes)
    {
        var ticks = ArchiveItemPresentation.ParseRuntimeTicks(runtime);
        Assert.NotNull(ticks);
        Assert.Equal(TimeSpan.FromMinutes(minutes).Ticks, ticks!.Value);
    }

    [Fact]
    public void Thumbnail_and_download_urls_use_stable_archive_org_paths()
    {
        Assert.Equal("https://archive.org/services/img/YourTown1940", ArchiveItemPresentation.ThumbnailUrl("YourTown1940"));
        Assert.Equal(
            "https://archive.org/download/YourTown1940/YourTown1940.mp4",
            ArchiveItemPresentation.DownloadUrl("YourTown1940", "YourTown1940.mp4"));
        Assert.Equal("mp4", ArchiveItemPresentation.ContainerFromFileName("film.m4v"));
    }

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

    [Fact]
    public void HasMultipleDistinctVideos_ignores_derivatives_of_the_same_film()
    {
        var same = new[]
        {
            new RawNode { Name = "000696or697.mp4", Path = "000696or697.mp4" },
            new RawNode { Name = "000696or697.ia.mp4", Path = "000696or697.ia.mp4" },
            new RawNode { Name = "000696or697.ogv", Path = "000696or697.ogv" },
        };
        Assert.False(ArchiveItemPresentation.HasMultipleDistinctVideos(same));

        var parts = new[]
        {
            new RawNode { Name = "reel1.mp4", Path = "reel1.mp4" },
            new RawNode { Name = "reel2.mp4", Path = "reel2.mp4" },
        };
        Assert.True(ArchiveItemPresentation.HasMultipleDistinctVideos(parts));
    }

    [Theory]
    [InlineData("Movie_512kb.mp4", "movie")]
    [InlineData("Movie.ia.mp4", "movie")]
    [InlineData("_ia.mp4", "")]
    [InlineData("_512kb.mp4", "")]
    public void DerivativeBaseName_strips_derivative_suffixes(string filename, string expected)
    {
        Assert.Equal(expected, ArchiveItemPresentation.DerivativeBaseName(filename));
    }
}
