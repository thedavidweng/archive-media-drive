using System.Net;
using System.Net.Http;
using System.Text;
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

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_respond(request));
    }

    private sealed class GatedHandler : HttpMessageHandler
    {
        public readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            await Release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"result":[{"name":"a.mp4","format":"MPEG4","size":"10"}]}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public async Task ListRootAsync_shares_one_fetch_and_one_cancelled_caller_does_not_fail_others()
    {
        var handler = new GatedHandler();
        var catalog = new ArchiveFileCatalog(new HttpClient(handler));
        using var firstCts = new CancellationTokenSource();

        var first = catalog.ListRootAsync("item", firstCts.Token);
        var second = catalog.ListRootAsync("item", CancellationToken.None);
        firstCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        handler.Release.SetResult(true);
        var nodes = await second;

        Assert.Single(nodes);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Disk_cache_round_trips_entries_and_avoids_a_second_network_fetch()
    {
        var dir = Path.Combine(Path.GetTempPath(), "amd-catalog-" + Guid.NewGuid().ToString("N"));
        try
        {
            var calls = 0;
            var handler = new DelegateHandler(_ =>
            {
                calls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"result":[{"name":"a.mp4","format":"MPEG4","size":"10"}]}""", Encoding.UTF8, "application/json"),
                };
            });
            var identifier = "item/with spaces";
            var firstCatalog = new ArchiveFileCatalog(new HttpClient(handler), dir);

            var first = await firstCatalog.ListRootAsync(identifier, CancellationToken.None);

            Assert.Single(first);
            Assert.True(File.Exists(Path.Combine(dir, "item-with-spaces.json")));

            var failingHandler = new DelegateHandler(_ => throw new InvalidOperationException("network must not be used"));
            var secondCatalog = new ArchiveFileCatalog(new HttpClient(failingHandler), dir);
            var second = await secondCatalog.ListRootAsync(identifier, CancellationToken.None);

            Assert.Equal(first.Select(n => n.Path), second.Select(n => n.Path));
            Assert.Equal(first.Select(n => n.Size), second.Select(n => n.Size));
            Assert.Equal(1, calls);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }
}
