using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace ArchiveMediaDrive.Core;

public sealed record SourceSnapshot(
    string SourceId,
    string Query,
    IReadOnlyList<string> Identifiers,
    DateTimeOffset RefreshedAt,
    DateTimeOffset LastAttempt,
    int Count,
    string? LastError,
    IReadOnlyList<ResolvedItem>? Items = null)
{
    public IReadOnlyList<ResolvedItem> Catalog =>
        Items is { Count: > 0 }
            ? Items
            : Identifiers.Select(id => new ResolvedItem { Identifier = id }).ToArray();
}

public interface ISourceSnapshotStore
{
    Task<SourceSnapshot?> GetAsync(string sourceId, CancellationToken cancellationToken);
    Task SaveAsync(SourceSnapshot snapshot, CancellationToken cancellationToken);
}

public sealed class SourceRefreshService
{
    private const int MaxIdentifiers = 100000;

    private readonly IIaSourceResolver _resolver;
    private readonly ISourceSnapshotStore _store;

    public SourceRefreshService(IIaSourceResolver resolver, ISourceSnapshotStore store)
    {
        _resolver = resolver;
        _store = store;
    }

    public async Task<SourceSnapshot> RefreshAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        var query = SourceQuery.For(source);
        var previous = await _store.GetAsync(source.Id, cancellationToken);
        var now = DateTimeOffset.UtcNow;

        try
        {
            var resolved = await _resolver.ResolveAsync(source, cancellationToken);
            var limited = SortAndLimit(resolved);
            var snapshot = new SourceSnapshot(
                source.Id,
                query,
                limited.Select(i => i.Identifier).ToList(),
                now,
                now,
                limited.Count,
                LastError: null,
                Items: limited);

            await _store.SaveAsync(snapshot, cancellationToken);
            return snapshot;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var preserved = previous is { } prior ? prior.Identifiers : Array.Empty<string>();
            var preservedItems = previous?.Items;
            var snapshot = new SourceSnapshot(
                source.Id,
                query,
                preserved,
                previous?.RefreshedAt ?? DateTimeOffset.MinValue,
                now,
                preserved.Count,
                LastError: ex.Message,
                Items: preservedItems);

            await _store.SaveAsync(snapshot, cancellationToken);
            return snapshot;
        }
    }

    private static IReadOnlyList<ResolvedItem> SortAndLimit(IReadOnlyList<ResolvedItem> items)
    {
        var sorted = items
            .Where(i => !string.IsNullOrWhiteSpace(i.Identifier))
            .GroupBy(i => i.Identifier, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(i => i.Identifier, StringComparer.Ordinal)
            .ToList();
        if (sorted.Count > MaxIdentifiers)
            sorted.RemoveRange(MaxIdentifiers, sorted.Count - MaxIdentifiers);
        return sorted;
    }
}

public static class SourceQuery
{
    public static string For(SourceDefinition source)
    {
        return source.Kind switch
        {
            SourceKind.Item => SourceNormalizer.NormalizeValue(SourceKind.Item, source.Value),
            SourceKind.Collection => $"collection:{SourceNormalizer.NormalizeValue(SourceKind.Collection, source.Value)}",
            SourceKind.Favorites => $"collection:fav-{SourceNormalizer.NormalizeValue(SourceKind.Favorites, source.Value)}",
            SourceKind.Search => source.Value,
            _ => source.Value,
        };
    }
}

public sealed class FileSystemSourceSnapshotStore : ISourceSnapshotStore
{
    private readonly string _storeDirectory;
    private readonly ConcurrentDictionary<string, CachedSnapshot> _cache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record CachedSnapshot(long LastWriteTicks, long Length, SourceSnapshot Snapshot);

    public FileSystemSourceSnapshotStore(string storeDirectory)
    {
        _storeDirectory = storeDirectory;
    }

    public Task<SourceSnapshot?> GetAsync(string sourceId, CancellationToken cancellationToken)
    {
        var path = GetPath(sourceId);
        if (!File.Exists(path))
            return Task.FromResult<SourceSnapshot?>(null);

        var info = new FileInfo(path);
        if (_cache.TryGetValue(path, out var cached)
            && cached.LastWriteTicks == info.LastWriteTimeUtc.Ticks
            && cached.Length == info.Length)
        {
            return Task.FromResult<SourceSnapshot?>(cached.Snapshot);
        }

        var json = File.ReadAllText(path);
        var snapshot = JsonSerializer.Deserialize<SourceSnapshot>(json, ArchiveMediaDriveJson.Options);
        if (snapshot is not null)
            _cache[path] = new CachedSnapshot(info.LastWriteTimeUtc.Ticks, info.Length, snapshot);
        return Task.FromResult(snapshot);
    }

    public async Task SaveAsync(SourceSnapshot snapshot, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_storeDirectory);

        var path = GetPath(snapshot.SourceId);
        var temp = path + ".new";
        var previous = path + ".previous";

        await Task.Run(() =>
        {
            var json = JsonSerializer.Serialize(snapshot, ArchiveMediaDriveJson.Options);
            File.WriteAllText(temp, json);
            if (File.Exists(path))
            {
                TryDelete(previous);
                File.Replace(temp, path, previous);
            }
            else
            {
                File.Move(temp, path);
            }
        }, cancellationToken);

        var written = new FileInfo(path);
        _cache[path] = new CachedSnapshot(written.LastWriteTimeUtc.Ticks, written.Length, snapshot);
    }

    private string GetPath(string sourceId)
    {
        var fileName = SanitizeFileName(sourceId) + ".json";
        return Path.Combine(_storeDirectory, fileName);
    }

    private static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.')
                sb.Append(c);
            else
                sb.Append('-');
        }
        var result = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(result) ? "snapshot" : result;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }
}
