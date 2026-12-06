using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace ArchiveMediaDrive.Core;

public enum ChannelItemKind { Folder, Media, NonPlayable }

public sealed class ChannelItemDto
{
    public string Name { get; init; } = "";
    public string Id { get; init; } = "";
    public ChannelItemKind Kind { get; init; }
    public string? MediaType { get; init; }
    public string? MediaUrl { get; init; }
    public long? Size { get; init; }
    public string? Format { get; init; }
    public string? ImageUrl { get; init; }
    public string? Overview { get; init; }
    public int? ProductionYear { get; init; }
    public long? RunTimeTicks { get; init; }
    public string? Identifier { get; init; }
}

public sealed class ChannelPageResult
{
    public IReadOnlyList<ChannelItemDto> Items { get; init; } = Array.Empty<ChannelItemDto>();
    public string? Warning { get; init; }
}

public sealed class ChannelMappingService
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".ogv", ".avi", ".mpeg", ".mpg", ".mov", ".webm", ".wmv", ".flv", ".3gp", ".ts", ".m2ts", ".mts", ".vob", ".divx",
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".ogg", ".oga", ".wav", ".m4a", ".aac", ".opus", ".weba",
    };

    private static readonly HashSet<string> VideoFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "MPEG4", "512Kb MPEG4", "Matroska", "h.264", "h.264 HD", "h.264 IA", "AVI", "QuickTime", "WebM", "Ogg Video", "MPEG2", "MPEG1", "Windows Media", "Flash Video", "3GP", "Cinepack", "DivX",
    };

    private static readonly HashSet<string> AudioFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "MP3", "VBR MP3", "128Kbps MP3", "64Kbps MP3", "Flac", "24bit Flac", "Ogg Audio", "Ogg Vorbis", "Vorbis", "WAV", "AAC", "Apple Lossless Audio",
    };

    private static readonly HashSet<string> JunkFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "history", "thumbs", "__ia_thumb", "__macosx", "_thumbs", "derivatives",
    };

    private const int MaxFoldersToInspect = 25;

    internal static readonly TimeSpan FailedRefreshRetryDelay = TimeSpan.FromSeconds(60);

    private readonly SourceRefreshService _refresh;
    private readonly ISourceSnapshotStore _store;
    private readonly IRcloneGateway _gateway;
    private readonly IArchiveFileCatalog? _files;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sourceLocks = new();
    private readonly object _backgroundLock = new();
    private readonly Dictionary<string, Task> _backgroundRefreshes = new(StringComparer.Ordinal);

    public event Action<string>? RefreshCompleted;

    public ChannelMappingService(
        SourceRefreshService refresh,
        ISourceSnapshotStore store,
        IRcloneGateway gateway,
        IArchiveFileCatalog? files = null)
    {
        _refresh = refresh;
        _store = store;
        _gateway = gateway;
        _files = files;
    }

    public async Task<ChannelPageResult> GetItemsAsync(string folderId, IReadOnlyList<SourceDefinition> sources, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(folderId))
            return ListSources(sources);

        if (folderId.StartsWith("source/", StringComparison.Ordinal))
            return await ListItemsInSourceAsync(folderId.Substring("source/".Length), sources, cancellationToken);

        if (folderId.StartsWith("group/", StringComparison.Ordinal))
            return await ListGroupAsync(folderId.Substring("group/".Length), sources, cancellationToken);

        if (folderId.StartsWith("item/", StringComparison.Ordinal))
            return await ListFilesInItemAsync(folderId.Substring("item/".Length), cancellationToken);

        return new ChannelPageResult();
    }

    private static ChannelPageResult ListSources(IReadOnlyList<SourceDefinition> sources)
    {
        var items = sources
            .Where(s => s.Enabled)
            .Select(s => new ChannelItemDto
            {
                Name = s.Name,
                Id = $"source/{s.Id}",
                Kind = ChannelItemKind.Folder,
                Identifier = TrySourceIdentifier(s),
                ImageUrl = ArchiveItemPresentation.ThumbnailUrl(TrySourceIdentifier(s)),
            })
            .ToList();

        return new ChannelPageResult { Items = items };
    }

    private async Task<ChannelPageResult> ListItemsInSourceAsync(string sourceId, IReadOnlyList<SourceDefinition> sources, CancellationToken cancellationToken)
    {
        var source = sources.FirstOrDefault(s => s.Id == sourceId);
        if (source is null)
            return new ChannelPageResult();

        var (catalog, warning) = await GetCatalogAsync(source, cancellationToken);

        if (CatalogGrouping.ShouldGroup(catalog.Count))
        {
            var thumbnail = ArchiveItemPresentation.ThumbnailUrl(TrySourceIdentifier(source));
            var folders = CatalogGrouping.BuildGroups(catalog)
                .Select(g => new ChannelItemDto
                {
                    Name = $"{g.Name} ({g.Count})",
                    Id = $"group/{source.Id}/{g.Key}",
                    Kind = ChannelItemKind.Folder,
                    ImageUrl = thumbnail,
                })
                .ToList();
            return new ChannelPageResult { Items = folders, Warning = warning };
        }

        return new ChannelPageResult { Items = await ToPlayableDtosAsync(catalog, cancellationToken), Warning = warning };
    }

    private async Task<ChannelPageResult> ListGroupAsync(string groupPath, IReadOnlyList<SourceDefinition> sources, CancellationToken cancellationToken)
    {
        var parts = groupPath.Split(new[] { '/' }, 2);
        if (parts.Length < 2)
            return new ChannelPageResult();

        var source = sources.FirstOrDefault(s => s.Id == parts[0]);
        if (source is null)
            return new ChannelPageResult();

        var (catalog, warning) = await GetCatalogAsync(source, cancellationToken);
        return new ChannelPageResult { Items = await ToPlayableDtosAsync(CatalogGrouping.SelectGroup(catalog, parts[1]), cancellationToken), Warning = warning };
    }

    private async Task<List<ChannelItemDto>> ToPlayableDtosAsync(IReadOnlyList<ResolvedItem> catalog, CancellationToken cancellationToken)
    {
        var result = new ChannelItemDto[catalog.Count];
        using var gate = new SemaphoreSlim(8);
        var tasks = new Task[catalog.Count];
        for (var i = 0; i < catalog.Count; i++)
        {
            var index = i;
            var entry = catalog[i];
            tasks[i] = Task.Run(async () =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    result[index] = await ToPlayableDtoAsync(entry, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return result.ToList();
    }

    private async Task<ChannelItemDto> ToPlayableDtoAsync(ResolvedItem entry, CancellationToken cancellationToken)
    {
        var folder = new ChannelItemDto
        {
            Name = entry.DisplayName,
            Id = $"item/{entry.Identifier}",
            Kind = ChannelItemKind.Folder,
            Identifier = entry.Identifier,
            ImageUrl = ArchiveItemPresentation.ThumbnailUrl(entry.Identifier),
            Overview = entry.Description,
            ProductionYear = entry.Year,
            RunTimeTicks = ArchiveItemPresentation.ParseRuntimeTicks(entry.Runtime),
        };

        try
        {
            IReadOnlyList<RawNode> nodes;
            if (_files is not null)
                nodes = await _files.ListRootAsync(entry.Identifier, cancellationToken).ConfigureAwait(false);
            else
                nodes = await _gateway.ListAsync(entry.Identifier, "", cancellationToken).ConfigureAwait(false);

            var videos = nodes.Where(n => n.Kind != RawNodeKind.Directory && IsVideo(n)).ToList();
            if (ArchiveItemPresentation.HasMultipleDistinctVideos(videos))
                return folder;

            var playable = videos.Count > 0
                ? videos
                : nodes.Where(n => n.Kind != RawNodeKind.Directory && IsAudio(n)).ToList();
            var best = ArchiveItemPresentation.SelectPreferredPlayable(playable, atItemRoot: true).FirstOrDefault();
            if (best is null)
                return folder;

            return new ChannelItemDto
            {
                Name = entry.DisplayName,
                Id = $"play/{entry.Identifier}",
                Kind = ChannelItemKind.Media,
                MediaType = GetMediaType(best.Name),
                MediaUrl = ArchiveItemPresentation.DownloadUrl(entry.Identifier, best.Path),
                Size = best.Size,
                Format = best.Format,
                Identifier = entry.Identifier,
                ImageUrl = folder.ImageUrl,
                Overview = folder.Overview,
                ProductionYear = folder.ProductionYear,
                RunTimeTicks = folder.RunTimeTicks,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return folder;
        }
    }

    private static string? TrySourceIdentifier(SourceDefinition source)
    {
        if (source.Kind is not (SourceKind.Collection or SourceKind.Item))
            return null;
        try
        {
            return SourceNormalizer.NormalizeValue(source.Kind, source.Value);
        }
        catch (SourceContractException)
        {
            return null;
        }
    }

    private static TimeSpan MaxAge(SourceDefinition source)
        => TimeSpan.FromMinutes(source.RefreshMinutes > 0 ? source.RefreshMinutes : 360);

    private static bool NeedsRefresh(SourceSnapshot snapshot, SourceDefinition source, DateTimeOffset now, TimeSpan lookAhead = default)
        => snapshot.LastError is not null
            ? now - snapshot.LastAttempt >= FailedRefreshRetryDelay
            : now + lookAhead - snapshot.RefreshedAt >= MaxAge(source);

    private async Task<(IReadOnlyList<ResolvedItem> Items, string? Warning)> GetCatalogAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        if (source.Kind == SourceKind.Item)
        {
            var identifier = SourceNormalizer.NormalizeValue(SourceKind.Item, source.Value);
            return (new[] { new ResolvedItem { Identifier = identifier, Title = source.Name } }, null);
        }

        var snapshot = await _store.GetAsync(source.Id, cancellationToken);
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

        var refreshed = await RefreshSourceAsync(source, onlyIfStale: false, cancellationToken);
        return (refreshed.Catalog, refreshed.LastError);
    }

    public async Task<SourceSnapshot> RefreshSourceAsync(SourceDefinition source, bool onlyIfStale, CancellationToken cancellationToken, TimeSpan lookAhead = default)
    {
        var gate = _sourceLocks.GetOrAdd(source.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var current = await _store.GetAsync(source.Id, cancellationToken);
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

            var refreshed = await _refresh.RefreshAsync(source, cancellationToken);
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
                    await RefreshSourceAsync(source, onlyIfStale: true, CancellationToken.None);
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

    private async Task<ChannelPageResult> ListFilesInItemAsync(string itemPath, CancellationToken cancellationToken)
    {
        var parts = itemPath.Split(new[] { '/' }, 2);
        var identifier = parts[0];
        var relativePath = parts.Length > 1 ? parts[1] : "";
        var atRoot = string.IsNullOrEmpty(relativePath);
        var imageUrl = ArchiveItemPresentation.ThumbnailUrl(identifier);

        var nodes = await _gateway.ListAsync(identifier, relativePath, cancellationToken);
        var candidateFolders = nodes.Where(n => n.Kind == RawNodeKind.Directory && !IsJunkFolder(n.Name)).ToList();
        var videos = nodes.Where(n => n.Kind != RawNodeKind.Directory && IsVideo(n)).ToList();

        var folders = new List<RawNode>();
        foreach (var folder in candidateFolders.Take(MaxFoldersToInspect))
        {
            if (await ContainsVideoAsync(identifier, folder.Path, 1, cancellationToken))
                folders.Add(folder);
        }

        var playable = videos;
        if (videos.Count == 0 && folders.Count == 0)
            playable = nodes.Where(n => n.Kind != RawNodeKind.Directory && IsAudio(n)).ToList();

        playable = ArchiveItemPresentation.SelectPreferredPlayable(playable, atRoot).ToList();

        var items = new List<ChannelItemDto>();
        foreach (var node in folders)
        {
            items.Add(new ChannelItemDto
            {
                Name = node.Name,
                Id = $"item/{identifier}/{node.Path}",
                Kind = ChannelItemKind.Folder,
                Identifier = identifier,
                ImageUrl = imageUrl,
            });
        }

        foreach (var node in playable)
        {
            var url = await _gateway.GetPublicLinkAsync(identifier, node.Path, cancellationToken);
            items.Add(new ChannelItemDto
            {
                Name = node.Name,
                Id = ComputeStableId(identifier, node.Path),
                Kind = ChannelItemKind.Media,
                MediaType = GetMediaType(node.Name),
                MediaUrl = url.ToString(),
                Size = node.Size,
                Format = node.Format,
                Identifier = identifier,
                ImageUrl = imageUrl,
            });
        }

        return new ChannelPageResult { Items = items };
    }

    private async Task<bool> ContainsVideoAsync(string identifier, string folderPath, int depth, CancellationToken cancellationToken)
    {
        try
        {
            var inside = await _gateway.ListAsync(identifier, folderPath, cancellationToken);
            if (inside.Any(n => n.Kind != RawNodeKind.Directory && IsVideo(n)))
                return true;

            if (depth <= 0)
                return false;
            foreach (var sub in inside.Where(n => n.Kind == RawNodeKind.Directory && !IsJunkFolder(n.Name)).Take(10))
            {
                if (await ContainsVideoAsync(identifier, sub.Path, depth - 1, cancellationToken))
                    return true;
            }

            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return true;
        }
    }

    public static bool IsJunkFolder(string name)
        => name.StartsWith(".", StringComparison.Ordinal)
            || name.EndsWith(".thumbs", StringComparison.OrdinalIgnoreCase)
            || JunkFolderNames.Contains(name.Trim());

    public static bool IsVideo(RawNode node)
    {
        var ext = Path.GetExtension(node.Name) ?? "";
        if (VideoExtensions.Contains(ext))
            return true;
        if (AudioExtensions.Contains(ext))
            return false;
        return !string.IsNullOrEmpty(node.Format) && VideoFormats.Contains(node.Format!);
    }

    public static bool IsAudio(RawNode node)
    {
        var ext = Path.GetExtension(node.Name) ?? "";
        if (AudioExtensions.Contains(ext))
            return true;
        if (VideoExtensions.Contains(ext))
            return false;
        return !string.IsNullOrEmpty(node.Format) && AudioFormats.Contains(node.Format!);
    }

    private static string GetMediaType(string filename)
    {
        return AudioExtensions.Contains(Path.GetExtension(filename) ?? "") ? "Audio" : "Video";
    }

    private static string ComputeStableId(string identifier, string relativePath)
    {
        var input = $"ia:{identifier}/{relativePath}";
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
        return BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();
    }
}
