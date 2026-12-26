using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArchiveMediaDrive.Core;
using Xunit;

namespace ArchiveMediaDrive.Core.Tests;

public sealed class IaSourceResolverTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<Uri> Calls { get; } = new();

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(request.RequestUri!);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_respond(request));
        }
    }

    private sealed class BlockingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class NeverRespondsHandler : HttpMessageHandler
    {
        public int Calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode code = HttpStatusCode.OK)
        => new(code) { Content = JsonContent.Create(body) };

    private static object SearchResponse(IEnumerable<string> identifiers, int numFound, int start, string? cursor = null)
    {
        var items = identifiers.Select(id => new { identifier = id }).ToArray();
        var body = new Dictionary<string, object?>
        {
            ["items"] = items,
            ["count"] = items.Length,
            ["total"] = numFound,
        };
        if (cursor is not null) body["cursor"] = cursor;
        return body;
    }

    [Fact]
    public async Task Item_source_returns_single_normalized_identifier_without_network()
    {
        var handler = new FakeHandler(_ => Json(SearchResponse(Array.Empty<string>(), 0, 0)));
        var resolver = new IaSourceResolver(new HttpClient(handler));

        var result = await resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Item, Value = "https://archive.org/details/TripDown1905" },
            CancellationToken.None);

        Assert.Equal(new[] { "TripDown1905" }, result.Select(i => i.Identifier));
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Collection_pages_until_complete_preserving_order_and_deduplicating()
    {
        var page = 0;
        var handler = new FakeHandler(req =>
        {
            page++;
            var ids = page switch
            {
                1 => new[] { "alpha", "beta" },
                2 => new[] { "beta", "gamma" },
                _ => Array.Empty<string>(),
            };
            var start = (page - 1) * 2;
            return Json(SearchResponse(ids, numFound: 3, start, cursor: page == 1 ? "c1" : null));
        });
        var resolver = new IaSourceResolver(new HttpClient(handler));

        var result = await resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Collection, Value = "prelinger" },
            CancellationToken.None);

        Assert.Equal(new[] { "alpha", "beta", "gamma" }, result.Select(i => i.Identifier));
        Assert.True(handler.Calls.Count >= 2);
    }

    [Fact]
    public async Task Search_query_is_passed_through_verbatim()
    {
        var captured = string.Empty;
        var handler = new FakeHandler(req =>
        {
            captured = req.RequestUri!.Query;
            return Json(SearchResponse(new[] { "zeta" }, numFound: 1, start: 0));
        });
        var resolver = new IaSourceResolver(new HttpClient(handler));

        await resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Search, Value = "mediatype:movies AND collection:prelinger" },
            CancellationToken.None);

        Assert.Contains("mediatype%3Amovies", captured);
        Assert.Contains("collection%3Aprelinger", captured);
    }

    [Fact]
    public async Task Favorites_query_uses_fav_prefix()
    {
        var captured = string.Empty;
        var handler = new FakeHandler(req =>
        {
            captured = req.RequestUri!.Query;
            return Json(SearchResponse(new[] { "zeta" }, numFound: 1, start: 0));
        });
        var resolver = new IaSourceResolver(new HttpClient(handler));

        await resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Favorites, Value = "fav-david" },
            CancellationToken.None);

        Assert.Contains("collection%3Afav-david", captured);
    }

    [Fact]
    public async Task Cancellation_stops_pagination()
    {
        var page = 0;
        using var cts = new CancellationTokenSource();
        var handler = new FakeHandler(req =>
        {
            page++;
            if (page >= 2)
            {
                cts.Cancel();
                throw new OperationCanceledException();
            }
            return Json(SearchResponse(new[] { "alpha" }, numFound: 100, start: 0, cursor: "more"));
        });
        var resolver = new IaSourceResolver(new HttpClient(handler));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Collection, Value = "prelinger" },
            cts.Token));
    }

    [Fact]
    public async Task Retries_transient_503_then_succeeds()
    {
        var attempts = 0;
        var handler = new FakeHandler(req =>
        {
            attempts++;
            return attempts < 2
                ? Json(SearchResponse(Array.Empty<string>(), 0, 0), HttpStatusCode.ServiceUnavailable)
                : Json(SearchResponse(new[] { "alpha" }, numFound: 1, start: 0));
        });
        var resolver = new IaSourceResolver(new HttpClient(handler))
        {
            MaxRetries = 3,
            RetryDelay = TimeSpan.FromMilliseconds(1),
        };

        var result = await resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Search, Value = "x" },
            CancellationToken.None);

        Assert.Equal(new[] { "alpha" }, result.Select(i => i.Identifier));
        Assert.True(attempts >= 2);
    }

    [Fact]
    public async Task Stalled_response_body_uses_request_timeout_and_retries()
    {
        var attempts = 0;
        var handler = new FakeHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new BlockingReadStream()),
                };
            }
            return Json(SearchResponse(new[] { "alpha" }, numFound: 1, start: 0));
        });
        var resolver = new IaSourceResolver(new HttpClient(handler))
        {
            MaxRetries = 2,
            RetryDelay = TimeSpan.FromMilliseconds(1),
            RequestTimeout = TimeSpan.FromMilliseconds(100),
        };

        var result = await resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Search, Value = "x" },
            CancellationToken.None);

        Assert.Equal(new[] { "alpha" }, result.Select(i => i.Identifier));
        Assert.True(attempts >= 2);
    }

    [Fact]
    public async Task Stalled_response_body_timeout_after_retries_is_not_cancellation()
    {
        var attempts = 0;
        var handler = new FakeHandler(_ =>
        {
            attempts++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new BlockingReadStream()),
            };
        });
        var resolver = new IaSourceResolver(new HttpClient(handler))
        {
            MaxRetries = 1,
            RetryDelay = TimeSpan.FromMilliseconds(1),
            RequestTimeout = TimeSpan.FromMilliseconds(100),
        };

        var ex = await Assert.ThrowsAsync<SourceContractException>(() => resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Search, Value = "x" },
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(2, attempts);
        Assert.Contains("timed out", ex.Message);
    }

    [Fact]
    public async Task Stalled_response_headers_timeout_after_retries_is_not_cancellation()
    {
        var handler = new NeverRespondsHandler();
        var resolver = new IaSourceResolver(new HttpClient(handler))
        {
            MaxRetries = 1,
            RetryDelay = TimeSpan.FromMilliseconds(1),
            RequestTimeout = TimeSpan.FromMilliseconds(100),
        };

        var ex = await Assert.ThrowsAsync<SourceContractException>(() => resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Search, Value = "x" },
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(2, handler.Calls);
        Assert.Contains("timed out", ex.Message);
    }

    [Fact]
    public async Task ResolveAsync_throws_when_response_is_not_json()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("not json"),
        });
        var resolver = new IaSourceResolver(new HttpClient(handler));

        await Assert.ThrowsAnyAsync<JsonException>(() => resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Collection, Value = "prelinger" },
            CancellationToken.None));
    }

    [Fact]
    public async Task ResolveAsync_returns_empty_for_zero_items()
    {
        var handler = new FakeHandler(_ => Json(SearchResponse(Array.Empty<string>(), 0, 0)));
        var resolver = new IaSourceResolver(new HttpClient(handler)) { RetryDelay = TimeSpan.FromMilliseconds(1) };

        var result = await resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Collection, Value = "prelinger" },
            CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task ResolveAsync_returns_more_than_ten_thousand_items_with_cursor_paging()
    {
        const int total = 10580;
        var requests = new List<Uri>();
        var handler = new FakeHandler(req =>
        {
            var uri = req.RequestUri!;
            requests.Add(uri);
            if (uri.AbsolutePath.Contains("advancedsearch"))
                return Json(new { error = "[DEEP_PAGING]" }, HttpStatusCode.InsufficientStorage);

            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var start = query["cursor"] is { } c ? int.Parse(c) : 0;
            var take = Math.Min(5000, total - start);
            var ids = Enumerable.Range(start, take).Select(i => $"id{i}").ToArray();
            var next = start + take < total ? (start + take).ToString() : null;
            return Json(SearchResponse(ids, numFound: total - start, start, next));
        });
        var resolver = new IaSourceResolver(new HttpClient(handler)) { RetryDelay = TimeSpan.FromMilliseconds(1) };

        var result = await resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Collection, Value = "prelinger" },
            CancellationToken.None);

        Assert.Equal(total, result.Count);
        Assert.Equal("id0", result[0].Identifier);
        Assert.Equal($"id{total - 1}", result[total - 1].Identifier);
        Assert.All(requests, r => Assert.Contains("/services/search/v1/scrape", r.AbsolutePath));
        Assert.Contains("cursor=5000", requests[1].Query);
    }

    [Fact]
    public async Task ResolveAsync_surfaces_archive_error_body_instead_of_returning_empty()
    {
        var handler = new FakeHandler(_ => Json(new { error = "bad query" }));
        var resolver = new IaSourceResolver(new HttpClient(handler)) { RetryDelay = TimeSpan.FromMilliseconds(1) };

        var ex = await Assert.ThrowsAsync<SourceContractException>(() => resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Search, Value = "x" },
            CancellationToken.None));

        Assert.Contains("bad query", ex.Message);
    }

    [Fact]
    public async Task ResolveAsync_handles_all_source_kinds()
    {
        var handler = new FakeHandler(req =>
        {
            var query = req.RequestUri!.Query;
            if (query.Contains("collection%3Aprelinger"))
                return Json(SearchResponse(new[] { "alpha" }, numFound: 1, start: 0));
            if (query.Contains("collection%3Afav-david"))
                return Json(SearchResponse(new[] { "beta" }, numFound: 1, start: 0));
            if (query.Contains("mediatype%3Aaudio"))
                return Json(SearchResponse(new[] { "gamma" }, numFound: 1, start: 0));
            return Json(SearchResponse(Array.Empty<string>(), 0, 0));
        });
        var resolver = new IaSourceResolver(new HttpClient(handler)) { RetryDelay = TimeSpan.FromMilliseconds(1) };

        var item = await resolver.ResolveAsync(
            new SourceDefinition { Id = "s1", Name = "S", Kind = SourceKind.Item, Value = "TripDown1905" },
            CancellationToken.None);
        var collection = await resolver.ResolveAsync(
            new SourceDefinition { Id = "s2", Name = "S", Kind = SourceKind.Collection, Value = "prelinger" },
            CancellationToken.None);
        var favorites = await resolver.ResolveAsync(
            new SourceDefinition { Id = "s3", Name = "S", Kind = SourceKind.Favorites, Value = "fav-david" },
            CancellationToken.None);
        var search = await resolver.ResolveAsync(
            new SourceDefinition { Id = "s4", Name = "S", Kind = SourceKind.Search, Value = "mediatype:audio" },
            CancellationToken.None);

        Assert.Equal(new[] { "TripDown1905" }, item.Select(i => i.Identifier));
        Assert.Equal(new[] { "alpha" }, collection.Select(i => i.Identifier));
        Assert.Equal(new[] { "beta" }, favorites.Select(i => i.Identifier));
        Assert.Equal(new[] { "gamma" }, search.Select(i => i.Identifier));
    }

    [Fact]
    public async Task Collection_scrape_request_asks_for_title_and_metadata_fields()
    {
        var captured = string.Empty;
        var handler = new FakeHandler(req =>
        {
            captured = req.RequestUri!.Query;
            return Json(new
            {
                items = new[]
                {
                    new { identifier = "YourTown1940", title = "Your Town", year = 1940, description = "A civic film.", runtime = "10 min" },
                },
                count = 1,
                total = 1,
            });
        });
        var resolver = new IaSourceResolver(new HttpClient(handler)) { RetryDelay = TimeSpan.FromMilliseconds(1) };

        var result = await resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Collection, Value = "prelinger" },
            CancellationToken.None);

        Assert.Contains("fields=", captured);
        Assert.Contains("title", captured);
        Assert.Contains("year", captured);
        Assert.Contains("description", captured);
        var item = Assert.Single(result);
        Assert.Equal("YourTown1940", item.Identifier);
        Assert.Equal("Your Town", item.Title);
        Assert.Equal(1940, item.Year);
        Assert.Equal("A civic film.", item.Description);
        Assert.Equal("10 min", item.Runtime);
    }

    [Fact]
    public void ReadItem_truncates_long_descriptions_and_parses_year_from_identifier()
    {
        var description = string.Join(" ", Enumerable.Repeat("word", 400));
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            identifier = "YourThri1948",
            title = "Your Thrift Ways",
            description,
        }));
        var item = IaSourceResolver.ReadItem(doc.RootElement);
        Assert.NotNull(item);
        Assert.Equal("Your Thrift Ways", item!.Title);
        Assert.Equal(1948, item.Year);
        Assert.True(item.Description!.Length <= ArchiveItemPresentation.MaxDescriptionLength + 1);
        Assert.EndsWith("…", item.Description);
    }

    [Fact]
    public void ReadItem_reads_scalar_values_from_nested_array_metadata()
    {
        using var doc = JsonDocument.Parse("""
            {"identifier":[["nested-id"]],"title":[["Nested Title"]],"year":[["1948"]],"runtime":[["10 min"]]}
            """);
        var item = IaSourceResolver.ReadItem(doc.RootElement);

        Assert.NotNull(item);
        Assert.Equal("nested-id", item!.Identifier);
        Assert.Equal("Nested Title", item.Title);
        Assert.Equal(1948, item.Year);
        Assert.Equal("10 min", item.Runtime);
    }

    [Fact]
    public async Task Collection_query_uses_the_shared_identifier_normalizer()
    {
        var captured = string.Empty;
        var handler = new FakeHandler(req =>
        {
            captured = req.RequestUri!.Query;
            return Json(SearchResponse(new[] { "alpha" }, numFound: 1, start: 0));
        });
        var resolver = new IaSourceResolver(new HttpClient(handler));

        await resolver.ResolveAsync(
            new SourceDefinition { Id = "s", Name = "S", Kind = SourceKind.Collection, Value = "https://archive.org/details/prelinger" },
            CancellationToken.None);

        Assert.Contains("collection%3Aprelinger", captured);
    }
}

