using System.Collections.Concurrent;
using System.Text.Json;

namespace ArchiveMediaDrive.Core;

public interface IArchiveFileCatalog
{
    Task<IReadOnlyList<RawNode>> ListRootAsync(string identifier, CancellationToken cancellationToken);
}

public sealed class ArchiveFileCatalog : IArchiveFileCatalog
{
    private readonly HttpClient _http;
    private readonly string? _cacheDirectory;
    private readonly ConcurrentDictionary<string, IReadOnlyList<RawNode>> _memory = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<RawNode>>>> _inFlight = new(StringComparer.Ordinal);

    public ArchiveFileCatalog(HttpClient http, string? cacheDirectory = null)
    {
        _http = http;
        _cacheDirectory = cacheDirectory;
    }

    public async Task<IReadOnlyList<RawNode>> ListRootAsync(string identifier, CancellationToken cancellationToken)
    {
        if (_memory.TryGetValue(identifier, out var cached))
            return cached;

        if (_cacheDirectory is not null)
        {
            var disk = await TryReadDisk(identifier, cancellationToken).ConfigureAwait(false);
            if (disk is not null)
            {
                _memory[identifier] = disk;
                return disk;
            }
        }

        var fetch = _inFlight.GetOrAdd(
            identifier,
            id => new Lazy<Task<IReadOnlyList<RawNode>>>(() => FetchCore(id, CancellationToken.None)));
        return await WaitWithCancellation(fetch.Value, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T> WaitWithCancellation<T>(Task<T> task, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled || task.IsCompleted)
            return await task.ConfigureAwait(false);

        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
        {
            if (await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false) != task)
                throw new OperationCanceledException(cancellationToken);
        }

        return await task.ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<RawNode>> FetchCore(string identifier, CancellationToken cancellationToken)
    {
        try
        {
            var url = "https://archive.org/metadata/" + Uri.EscapeDataString(identifier) + "/files";
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_http.Timeout != Timeout.InfiniteTimeSpan)
                timeoutCts.CancelAfter(_http.Timeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "ArchiveMediaDrive/0.1");
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);

            var nodes = ParseFiles(identifier, doc.RootElement);
            _memory[identifier] = nodes;
            await TryWriteDisk(identifier, nodes, cancellationToken).ConfigureAwait(false);
            return nodes;
        }
        finally
        {
            _inFlight.TryRemove(identifier, out _);
        }
    }

    internal static IReadOnlyList<RawNode> ParseFiles(string identifier, JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("result", out var result))
                root = result;
            else if (root.TryGetProperty("files", out var files))
                root = files;
        }

        if (root.ValueKind != JsonValueKind.Array)
            return Array.Empty<RawNode>();

        var nodes = new List<RawNode>(root.GetArrayLength());
        foreach (var file in root.EnumerateArray())
        {
            var name = file.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (string.IsNullOrEmpty(name) || name!.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0)
                continue;

            long? size = null;
            if (file.TryGetProperty("size", out var s))
            {
                if (s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var sv))
                    size = sv;
                else if (s.ValueKind == JsonValueKind.String && long.TryParse(s.GetString(), out var ss))
                    size = ss;
            }

            nodes.Add(new RawNode
            {
                Kind = RawNodeKind.File,
                Name = name,
                Path = name,
                Identifier = identifier,
                Size = size,
                Format = file.TryGetProperty("format", out var f) ? f.GetString() : null,
            });
        }

        return nodes;
    }

    private async Task<IReadOnlyList<RawNode>?> TryReadDisk(string identifier, CancellationToken cancellationToken)
    {
        try
        {
            var path = DiskPath(identifier);
            if (path is null || !File.Exists(path))
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            return ParseFiles(identifier, doc.RootElement);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task TryWriteDisk(string identifier, IReadOnlyList<RawNode> nodes, CancellationToken cancellationToken)
    {
        if (_cacheDirectory is null)
            return;
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            var finalPath = DiskPath(identifier)!;
            var tempPath = finalPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    var writer = new Utf8JsonWriter(stream);
                    writer.WriteStartObject();
                    writer.WritePropertyName("result");
                    writer.WriteStartArray();
                    foreach (var node in nodes)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("name", node.Path);
                        if (node.Size is { } size)
                            writer.WriteString("size", size.ToString());
                        else
                            writer.WriteNull("size");
                        if (node.Format is { } format)
                            writer.WriteString("format", format);
                        else
                            writer.WriteNull("format");
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                AtomicFile.Replace(tempPath, finalPath);
            }
            catch
            {
                AtomicFile.TryDelete(tempPath);
            }
        }
        catch
        {
        }
    }

    private string? DiskPath(string identifier)
    {
        if (_cacheDirectory is null)
            return null;
        var safe = AtomicFile.SanitizeFileName(identifier, "item");
        return Path.Combine(_cacheDirectory, safe + ".json");
    }
}
