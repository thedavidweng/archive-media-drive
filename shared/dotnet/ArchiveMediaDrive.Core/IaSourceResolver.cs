using System.Net;
using System.Text.Json;

namespace ArchiveMediaDrive.Core;

public sealed class IaSourceResolver : IIaSourceResolver
{
    private const string SearchEndpoint = "https://archive.org/services/search/v1/scrape";
    private const int PageSize = 5000;
    private const int MaxPagesSafety = 200;
    private const string SearchFields = "identifier,title,year,date,description,runtime";
    private static readonly string EscapedSearchFields = Uri.EscapeDataString(SearchFields);

    private readonly HttpClient _httpClient;
    private readonly string _userAgent;

    public int MaxRetries { get; set; } = 3;
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public IaSourceResolver(HttpClient httpClient) : this(httpClient, "ArchiveMediaDrive/0.1")
    {
    }

    public IaSourceResolver(HttpClient httpClient, string userAgent)
    {
        _httpClient = httpClient;
        _userAgent = userAgent;
    }

    public async Task<IReadOnlyList<ResolvedItem>> ResolveAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        if (source.Kind == SourceKind.Item)
        {
            var identifier = SourceNormalizer.NormalizeValue(SourceKind.Item, source.Value);
            return new[] { new ResolvedItem { Identifier = identifier } };
        }

        var query = BuildQuery(source);
        var catalog = new List<ResolvedItem>();
        var seen = new HashSet<string>();

        var baseUri = $"{SearchEndpoint}?q={Uri.EscapeDataString(query)}&fields={EscapedSearchFields}&count={PageSize}";
        string? cursor = null;
        for (var page = 1; page <= MaxPagesSafety; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var uri = baseUri;
            if (!string.IsNullOrEmpty(cursor))
                uri += $"&cursor={Uri.EscapeDataString(cursor!)}";

            using var doc = await SendWithRetryAsync(uri, cancellationToken);
            var root = doc.RootElement;

            if (!root.TryGetProperty("items", out var items))
            {
                var detail = root.TryGetProperty("error", out var err) ? err.ToString() : "unexpected response";
                throw new SourceContractException($"Internet Archive search failed: {detail}");
            }

            if (items.ValueKind == JsonValueKind.Array)
                catalog.Capacity = Math.Max(catalog.Capacity, catalog.Count + items.GetArrayLength());

            var received = 0;
            foreach (var entry in items.EnumerateArray())
            {
                received++;
                var resolved = ReadItem(entry);
                if (resolved is null)
                    continue;
                if (seen.Add(resolved.Identifier))
                    catalog.Add(resolved);
            }

            cursor = root.TryGetProperty("cursor", out var cursorEl) ? cursorEl.GetString() : null;
            if (string.IsNullOrEmpty(cursor) || received == 0)
                break;
        }

        return catalog;
    }

    internal static ResolvedItem? ReadItem(JsonElement entry)
    {
        var identifier = ReadString(entry, "identifier");
        if (string.IsNullOrWhiteSpace(identifier))
            return null;

        var title = ReadString(entry, "title");
        if (string.Equals(title, identifier, StringComparison.Ordinal))
            title = null;

        return new ResolvedItem
        {
            Identifier = identifier!,
            Title = string.IsNullOrWhiteSpace(title) ? null : title,
            Year = ReadYear(entry) ?? ArchiveItemPresentation.ParseYearValue(identifier) ?? ArchiveItemPresentation.ParseYearValue(title),
            Description = ArchiveItemPresentation.TruncateDescription(ReadString(entry, "description")),
            Runtime = ReadString(entry, "runtime") ?? ReadString(entry, "length"),
        };
    }

    private static string? ReadString(JsonElement entry, string name)
    {
        if (!entry.TryGetProperty(name, out var el))
            return null;
        var scalar = FirstScalar(el);
        return scalar.ValueKind switch
        {
            JsonValueKind.String => scalar.GetString(),
            JsonValueKind.Number => scalar.ToString(),
            _ => null,
        };
    }

    private static JsonElement FirstScalar(JsonElement element)
    {
        while (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() > 0)
            element = element[0];
        return element;
    }

    private static int? ReadYear(JsonElement entry)
    {
        if (entry.TryGetProperty("year", out var yearEl))
        {
            var year = ParseYearElement(yearEl);
            if (year is not null)
                return year;
        }

        if (entry.TryGetProperty("date", out var dateEl))
            return ParseYearElement(dateEl);

        return null;
    }

    private static int? ParseYearElement(JsonElement el)
    {
        var scalar = FirstScalar(el);
        if (scalar.ValueKind == JsonValueKind.Number && scalar.TryGetInt32(out var number) && number is >= 1800 and <= 2100)
            return number;
        if (scalar.ValueKind == JsonValueKind.String)
            return ArchiveItemPresentation.ParseYearValue(scalar.GetString());
        return null;
    }

    private static string BuildQuery(SourceDefinition source)
    {
        if (source.Kind is SourceKind.Collection or SourceKind.Favorites or SourceKind.Search)
            return SourceQuery.For(source);
        throw new SourceContractException($"unsupported source kind for search: {source.Kind}");
    }

    private async Task<JsonDocument> SendWithRetryAsync(string uri, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(RequestTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd(_userAgent);

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt >= MaxRetries)
                    throw new SourceContractException("Internet Archive search timed out");
                await Task.Delay(DelayWithJitter(RetryDelay), cancellationToken);
                continue;
            }

            TimeSpan delay = RetryDelay;
            var retryAfterTimeout = false;
            try
            {
                if (response.IsSuccessStatusCode)
                {
                    try
                    {
                        using var stream = await response.Content.ReadAsStreamAsync();
                        return await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        if (attempt >= MaxRetries)
                            throw new SourceContractException("Internet Archive search timed out");
                        retryAfterTimeout = true;
                    }
                }

                if (!retryAfterTimeout)
                {
                    if (!IsTransient(response.StatusCode) || attempt >= MaxRetries)
                        throw new SourceContractException($"Internet Archive search failed: {(int)response.StatusCode} {response.StatusCode}");

                    if (response.Headers.TryGetValues("Retry-After", out var retryAfter))
                    {
                        var first = retryAfter.FirstOrDefault();
                        if (first != null && int.TryParse(first, out var seconds))
                            delay = TimeSpan.FromSeconds(seconds);
                    }
                }
            }
            finally
            {
                response.Dispose();
            }

            await Task.Delay(DelayWithJitter(delay), cancellationToken);
        }
    }

    private static TimeSpan DelayWithJitter(TimeSpan delay)
        => delay + TimeSpan.FromMilliseconds(Jitter());

    private static int Jitter()
    {
        lock (JitterRandom) return JitterRandom.Next(0, 250);
    }

    private static bool IsTransient(HttpStatusCode statusCode)
        => statusCode == HttpStatusCode.ServiceUnavailable
            || statusCode == HttpStatusCode.GatewayTimeout
            || statusCode == (HttpStatusCode)429
            || statusCode == HttpStatusCode.InternalServerError;

    private static readonly Random JitterRandom = new();
}
