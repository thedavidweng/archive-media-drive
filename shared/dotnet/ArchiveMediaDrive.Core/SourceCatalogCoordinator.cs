using System.Collections.Concurrent;

namespace ArchiveMediaDrive.Core;

internal sealed class SourceCatalogCoordinator
{
    internal static readonly TimeSpan FailedRefreshRetryDelay = TimeSpan.FromSeconds(60);

    private readonly SourceRefreshService _refresh;
    private readonly ISourceSnapshotStore _store;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sourceLocks = new();
    private readonly object _backgroundLock = new();
    private readonly Dictionary<string, Task> _backgroundRefreshes = new(StringComparer.Ordinal);

    public event Action<string>? RefreshCompleted;

    public SourceCatalogCoordinator(SourceRefreshService refresh, ISourceSnapshotStore store)
    {
        _refresh = refresh;
        _store = store;
    }

    private static TimeSpan MaxAge(SourceDefinition source)
        => TimeSpan.FromMinutes(source.RefreshMinutes > 0 ? source.RefreshMinutes : 360);

    private static bool NeedsRefresh(SourceSnapshot snapshot, SourceDefinition source, DateTimeOffset now, TimeSpan lookAhead = default)
        => snapshot.LastError is not null
            ? now - snapshot.LastAttempt >= FailedRefreshRetryDelay
            : now + lookAhead - snapshot.RefreshedAt >= MaxAge(source);

    public async Task<(IReadOnlyList<ResolvedItem> Items, string? Warning)> GetCatalogAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        if (source.Kind == SourceKind.Item)
        {
            var identifier = SourceNormalizer.NormalizeValue(SourceKind.Item, source.Value);
            return (new[] { new ResolvedItem { Identifier = identifier, Title = source.Name } }, null);
        }

        var snapshot = await _store.GetAsync(source.Id, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var missingCatalog = snapshot is not null && snapshot.Items is null && snapshot.Identifiers.Count > 0;

        if (snapshot is { } good && !missingCatalog && good.Catalog.Count > 0)
        {
            if (NeedsRefresh(good, source, now))
                StartBackgroundRefresh(source);
            return (good.Catalog, good.LastError);
        }

        if (snapshot is { } empty && !missingCatalog && empty.LastError is not null
            && now - empty.LastAttempt < FailedRefreshRetryDelay)
        {
            return (empty.Catalog, empty.LastError);
        }

        if (snapshot is { } fresh && !missingCatalog && fresh.LastError is null && now - fresh.RefreshedAt < MaxAge(source))
            return (fresh.Catalog, null);

        var refreshed = await RefreshSourceAsync(source, onlyIfStale: false, cancellationToken).ConfigureAwait(false);
        return (refreshed.Catalog, refreshed.LastError);
    }

    public async Task<SourceSnapshot> RefreshSourceAsync(SourceDefinition source, bool onlyIfStale, CancellationToken cancellationToken, TimeSpan lookAhead = default)
    {
        var gate = _sourceLocks.GetOrAdd(source.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await _store.GetAsync(source.Id, cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            if (current is not null)
            {
                var missingCatalog = current.Items is null && current.Identifiers.Count > 0;
                var skip = onlyIfStale
                    ? !missingCatalog && !NeedsRefresh(current, source, now, lookAhead)
                    : !missingCatalog && current.LastError is null && current.Catalog.Count > 0 && now - current.RefreshedAt < TimeSpan.FromSeconds(30);
                if (skip)
                    return current;
            }

            var refreshed = await _refresh.RefreshAsync(source, cancellationToken).ConfigureAwait(false);
            RefreshCompleted?.Invoke(refreshed.LastError is null
                ? $"{source.Id}: refreshed, {refreshed.Count} items"
                : $"{source.Id}: refresh failed ({refreshed.LastError}); keeping {refreshed.Catalog.Count} items");
            return refreshed;
        }
        finally
        {
            gate.Release();
        }
    }

    private void StartBackgroundRefresh(SourceDefinition source)
    {
        lock (_backgroundLock)
        {
            if (_backgroundRefreshes.ContainsKey(source.Id))
                return;

            _backgroundRefreshes[source.Id] = Task.Run(async () =>
            {
                try
                {
                    await RefreshSourceAsync(source, onlyIfStale: true, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }
                finally
                {
                    lock (_backgroundLock)
                        _backgroundRefreshes.Remove(source.Id);
                }
            });
        }
    }

    public Task WaitForBackgroundRefreshesAsync()
    {
        Task[] running;
        lock (_backgroundLock)
            running = _backgroundRefreshes.Values.ToArray();
        return Task.WhenAll(running);
    }
}
