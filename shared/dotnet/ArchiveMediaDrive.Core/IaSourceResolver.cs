using System.Net;
using System.Text.Json;

namespace ArchiveMediaDrive.Core;

public sealed class IaSourceResolver : IIaSourceResolver
{
    private const string SearchEndpoint = "https://archive.org/services/search/v1/scrape";
    private const int PageSize = 5000;
    private const int MaxPagesSafety = 200;
    private const string SearchFields = "identifier,title,year,date,description,runtime";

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

        string? cursor = null;
        for (var page = 1; page <= MaxPagesSafety; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var uri = $"{SearchEndpoint}?q={Uri.EscapeDataString(query)}&fields={Uri.EscapeDataString(SearchFields)}&count={PageSize}";
            if (!string.IsNullOrEmpty(cursor))
                uri += $"&cursor={Uri.EscapeDataString(cursor!)}";

            using var doc = await SendWithRetryAsync(uri, cancellationToken);
            var root = doc.RootElement;

            if (!root.TryGetProperty("items", out var items))
            {
                var detail = root.TryGetProperty("error", out var err) ? err.ToString() : "unexpected response";
                throw new SourceContractException($"Internet Archive search failed: {detail}");
            }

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
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.ToString(),
            JsonValueKind.Array when el.GetArrayLength() > 0 => el[0].ValueKind == JsonValueKind.String ? el[0].GetString() : el[0].ToString(),
            _ => null,
        };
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
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var number) && number is >= 1800 and <= 2100)
            return number;
        if (el.ValueKind == JsonValueKind.String)
            return ArchiveItemPresentation.ParseYearValue(el.GetString());
        if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() > 0)
            return ParseYearElement(el[0]);
        return null;
    }

    private static string BuildQuery(SourceDefinition source)
    {
        return source.Kind switch
        {
            SourceKind.Collection => $"collection:{SourceNormalizer.NormalizeValue(SourceKind.Collection, source.Value)}",
            SourceKind.Favorites => $"collection:fav-{SourceNormalizer.NormalizeValue(SourceKind.Favorites, source.Value)}",
            SourceKind.Search => source.Value,
            _ => throw new SourceContractException($"unsupported source kind for search: {source.Kind}"),
        };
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
                if (attempt >= MaxRetries) throw;
                await Task.Delay(RetryDelay + TimeSpan.FromMilliseconds(Jitter()), cancellationToken);
                continue;
            }

            TimeSpan delay = RetryDelay;
            try
            {
                if (response.IsSuccessStatusCode)
                {
                    using var stream = await response.Content.ReadAsStreamAsync();
                    return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                }

                if (!IsTransient(response.StatusCode) || attempt >= MaxRetries)
                    throw new SourceContractException($"Internet Archive search failed: {(int)response.StatusCode} {response.StatusCode}");

                if (response.Headers.TryGetValues("Retry-After", out var retryAfter))
                {
                    var first = retryAfter.FirstOrDefault();
                    if (first != null && int.TryParse(first, out var seconds))
                        delay = TimeSpan.FromSeconds(seconds);
                }
            }
            finally
            {
                response.Dispose();
            }

            await Task.Delay(delay + TimeSpan.FromMilliseconds(Jitter()), cancellationToken);
        }
    }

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
