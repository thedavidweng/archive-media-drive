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

    public Task<IReadOnlyList<RawNode>> ListRootAsync(string identifier, CancellationToken cancellationToken)
    {
        if (_memory.TryGetValue(identifier, out var cached))
            return Task.FromResult(cached);

        if (_cacheDirectory is not null)
        {
            var disk = TryReadDisk(identifier);
            if (disk is not null)
            {
                _memory[identifier] = disk;
                return Task.FromResult(disk);
            }
        }

        // One shared fetch per identifier. It does not use any single caller's
        // token, so one cancelled request cannot fail the others; each caller
        // still stops waiting when its own token is cancelled.
        var fetch = _inFlight.GetOrAdd(
            identifier,
            id => new Lazy<Task<IReadOnlyList<RawNode>>>(() => FetchCore(id, CancellationToken.None)));
        return WaitWithCancellation(fetch.Value, cancellationToken);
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
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "ArchiveMediaDrive/0.1");
            using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            var nodes = ParseFiles(identifier, doc.RootElement);
            _memory[identifier] = nodes;
            TryWriteDisk(identifier, nodes);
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
                Name = Path.GetFileName(name),
                Path = name,
                Identifier = identifier,
                Size = size,
                Format = file.TryGetProperty("format", out var f) ? f.GetString() : null,
            });
        }

        return nodes;
    }

    private IReadOnlyList<RawNode>? TryReadDisk(string identifier)
    {
        try
        {
            var path = DiskPath(identifier);
            if (path is null || !File.Exists(path))
                return null;
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            return ParseFiles(identifier, doc.RootElement);
        }
        catch
        {
            return null;
        }
    }

    private void TryWriteDisk(string identifier, IReadOnlyList<RawNode> nodes)
    {
        if (_cacheDirectory is null)
            return;
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            var payload = new { result = nodes.Select(n => new { name = n.Path, size = n.Size?.ToString(), format = n.Format }) };
            var finalPath = DiskPath(identifier)!;
            var tempPath = finalPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(tempPath, JsonSerializer.Serialize(payload));
                if (File.Exists(finalPath))
                    File.Replace(tempPath, finalPath, null);
                else
                    File.Move(tempPath, finalPath);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                }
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
        var safe = new string(identifier.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray()).Trim('-');
        if (string.IsNullOrEmpty(safe))
            safe = "item";
        return Path.Combine(_cacheDirectory, safe + ".json");
    }
}
