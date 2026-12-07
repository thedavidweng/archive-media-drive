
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
    private const int MaxFoldersToInspect = 25;

    internal static readonly TimeSpan FailedRefreshRetryDelay = SourceCatalogCoordinator.FailedRefreshRetryDelay;

    private readonly IRcloneGateway _gateway;
    private readonly IArchiveFileCatalog? _files;
    private readonly SourceCatalogCoordinator _catalog;

    public event Action<string>? RefreshCompleted
    {
        add => _catalog.RefreshCompleted += value;
        remove => _catalog.RefreshCompleted -= value;
    }

    public ChannelMappingService(
        SourceRefreshService refresh,
        ISourceSnapshotStore store,
        IRcloneGateway gateway,
        IArchiveFileCatalog? files = null)
    {
        _catalog = new SourceCatalogCoordinator(refresh, store);
        _gateway = gateway;
        _files = files;
    }

    public async Task<ChannelPageResult> GetItemsAsync(string folderId, IReadOnlyList<SourceDefinition> sources, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(folderId))
            return ListSources(sources);

        if (folderId.StartsWith("source/", StringComparison.Ordinal))
            return await ListItemsInSourceAsync(folderId.Substring("source/".Length), sources, cancellationToken).ConfigureAwait(false);

        if (folderId.StartsWith("group/", StringComparison.Ordinal))
            return await ListGroupAsync(folderId.Substring("group/".Length), sources, cancellationToken).ConfigureAwait(false);

        if (folderId.StartsWith("item/", StringComparison.Ordinal))
            return await ListFilesInItemAsync(folderId.Substring("item/".Length), cancellationToken).ConfigureAwait(false);

        return new ChannelPageResult();
    }

    public Task<SourceSnapshot> RefreshSourceAsync(SourceDefinition source, bool onlyIfStale, CancellationToken cancellationToken, TimeSpan lookAhead = default)
        => _catalog.RefreshSourceAsync(source, onlyIfStale, cancellationToken, lookAhead);

    public Task WaitForBackgroundRefreshesAsync()
        => _catalog.WaitForBackgroundRefreshesAsync();

    public static bool IsJunkFolder(string name) => MediaFileClassifier.IsJunkFolder(name);

    public static bool IsVideo(RawNode node) => MediaFileClassifier.IsVideo(node);

    public static bool IsAudio(RawNode node) => MediaFileClassifier.IsAudio(node);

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

        var (catalog, warning) = await _catalog.GetCatalogAsync(source, cancellationToken).ConfigureAwait(false);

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

        return new ChannelPageResult { Items = await ToPlayableDtosAsync(catalog, cancellationToken).ConfigureAwait(false), Warning = warning };
    }

    private async Task<ChannelPageResult> ListGroupAsync(string groupPath, IReadOnlyList<SourceDefinition> sources, CancellationToken cancellationToken)
    {
        var parts = groupPath.Split(new[] { '/' }, 2);
        if (parts.Length < 2)
            return new ChannelPageResult();

        var source = sources.FirstOrDefault(s => s.Id == parts[0]);
        if (source is null)
            return new ChannelPageResult();

        var (catalog, warning) = await _catalog.GetCatalogAsync(source, cancellationToken).ConfigureAwait(false);
        return new ChannelPageResult { Items = await ToPlayableDtosAsync(CatalogGrouping.SelectGroup(catalog, parts[1]), cancellationToken).ConfigureAwait(false), Warning = warning };
    }

    private async Task<List<ChannelItemDto>> ToPlayableDtosAsync(IReadOnlyList<ResolvedItem> catalog, CancellationToken cancellationToken)
    {
        var result = new ChannelItemDto[catalog.Count];
        if (catalog.Count == 0)
            return result.ToList();

        var next = -1;
        var workerCount = Math.Min(8, catalog.Count);
        var workers = new Task[workerCount];
        for (var w = 0; w < workerCount; w++)
        {
            workers[w] = Task.Run(async () =>
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var index = Interlocked.Increment(ref next);
                    if (index >= catalog.Count)
                        return;
                    result[index] = await ToPlayableDtoAsync(catalog[index], cancellationToken).ConfigureAwait(false);
                }
            }, cancellationToken);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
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

            var videos = nodes.Where(n => n.Kind != RawNodeKind.Directory && MediaFileClassifier.IsVideo(n)).ToList();
            if (ArchiveItemPresentation.HasMultipleDistinctVideos(videos))
                return folder;

            var playable = videos.Count > 0
                ? videos
                : nodes.Where(n => n.Kind != RawNodeKind.Directory && MediaFileClassifier.IsAudio(n)).ToList();
            var best = ArchiveItemPresentation.SelectPreferredPlayable(playable, atItemRoot: true).FirstOrDefault();
            if (best is null)
                return folder;

            return new ChannelItemDto
            {
                Name = entry.DisplayName,
                Id = $"play/{entry.Identifier}",
                Kind = ChannelItemKind.Media,
                MediaType = MediaFileClassifier.GetMediaType(best.Name),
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

    private async Task<ChannelPageResult> ListFilesInItemAsync(string itemPath, CancellationToken cancellationToken)
    {
        var parts = itemPath.Split(new[] { '/' }, 2);
        var identifier = parts[0];
        var relativePath = parts.Length > 1 ? parts[1] : "";
        var atRoot = string.IsNullOrEmpty(relativePath);
        var imageUrl = ArchiveItemPresentation.ThumbnailUrl(identifier);

        var nodes = await _gateway.ListAsync(identifier, relativePath, cancellationToken).ConfigureAwait(false);
        var candidateFolders = nodes.Where(n => n.Kind == RawNodeKind.Directory && !MediaFileClassifier.IsJunkFolder(n.Name)).Take(MaxFoldersToInspect).ToList();
        var videos = nodes.Where(n => n.Kind != RawNodeKind.Directory && MediaFileClassifier.IsVideo(n)).ToList();

        var probeResults = new bool[candidateFolders.Count];
        using (var probeGate = new SemaphoreSlim(6))
        {
            var probes = new Task[candidateFolders.Count];
            for (var i = 0; i < candidateFolders.Count; i++)
            {
                var index = i;
                probes[i] = Task.Run(async () =>
                {
                    await probeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        probeResults[index] = await ContainsVideoAsync(identifier, candidateFolders[index].Path, 1, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        probeGate.Release();
                    }
                }, cancellationToken);
            }

            await Task.WhenAll(probes).ConfigureAwait(false);
        }

        var folders = candidateFolders.Where((_, i) => probeResults[i]).ToList();

        var playable = videos;
        if (videos.Count == 0 && folders.Count == 0)
            playable = nodes.Where(n => n.Kind != RawNodeKind.Directory && MediaFileClassifier.IsAudio(n)).ToList();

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

        var mediaItems = new ChannelItemDto[playable.Count];
        using (var linkGate = new SemaphoreSlim(8))
        {
            var linkTasks = new Task[playable.Count];
            for (var i = 0; i < playable.Count; i++)
            {
                var index = i;
                var node = playable[i];
                linkTasks[i] = Task.Run(async () =>
                {
                    await linkGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var url = await _gateway.GetPublicLinkAsync(identifier, node.Path, cancellationToken).ConfigureAwait(false);
                        mediaItems[index] = new ChannelItemDto
                        {
                            Name = node.Name,
                            Id = MediaFileClassifier.ComputeStableId(identifier, node.Path),
                            Kind = ChannelItemKind.Media,
                            MediaType = MediaFileClassifier.GetMediaType(node.Name),
                            MediaUrl = url.ToString(),
                            Size = node.Size,
                            Format = node.Format,
                            Identifier = identifier,
                            ImageUrl = imageUrl,
                        };
                    }
                    finally
                    {
                        linkGate.Release();
                    }
                }, cancellationToken);
            }

            await Task.WhenAll(linkTasks).ConfigureAwait(false);
        }

        items.AddRange(mediaItems);
        return new ChannelPageResult { Items = items };
    }

    private async Task<bool> ContainsVideoAsync(string identifier, string folderPath, int depth, CancellationToken cancellationToken)
    {
        try
        {
            var inside = await _gateway.ListAsync(identifier, folderPath, cancellationToken).ConfigureAwait(false);
            if (inside.Any(n => n.Kind != RawNodeKind.Directory && MediaFileClassifier.IsVideo(n)))
                return true;

            if (depth <= 0)
                return false;
            foreach (var sub in inside.Where(n => n.Kind == RawNodeKind.Directory && !MediaFileClassifier.IsJunkFolder(n.Name)).Take(10))
            {
                if (await ContainsVideoAsync(identifier, sub.Path, depth - 1, cancellationToken).ConfigureAwait(false))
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
}
