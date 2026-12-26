using ArchiveMediaDrive.Core;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace ArchiveMediaDrive.Jellyfin;

public sealed class ChannelService
{
    private readonly ChannelMappingService _mapping;
    private readonly Func<IReadOnlyList<SourceDefinition>> _getSources;
    private readonly ILogger<ChannelService> _logger;

    public ChannelService(
        ChannelMappingService mapping,
        Func<IReadOnlyList<SourceDefinition>> getSources,
        ILogger<ChannelService> logger)
    {
        _mapping = mapping;
        _getSources = getSources;
        _logger = logger;
    }

    public async Task<ChannelItemResult> GetChannelItemsAsync(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        try
        {
            var sources = _getSources();
            var page = await _mapping.GetItemsAsync(query.FolderId ?? "", sources, cancellationToken);

            if (page.Warning is not null)
            {
                _logger.LogWarning("ArchiveMediaDrive source refresh problem for folder {FolderId}: {Warning}", query.FolderId, page.Warning);
                if (page.Items.Count == 0)
                    throw new InvalidOperationException($"Internet Archive source could not be loaded: {page.Warning}");
            }

            var start = Math.Max(0, query.StartIndex ?? 0);
            var limit = query.Limit is > 0 ? query.Limit.Value : int.MaxValue;
            var items = new List<ChannelItemInfo>(Math.Min(limit, Math.Max(0, page.Items.Count - start)));
            var total = 0;

            foreach (var dto in page.Items)
            {
                if (dto.Kind == ChannelItemKind.NonPlayable)
                    continue;

                var playableIndex = total++;
                if (playableIndex < start || items.Count >= limit)
                    continue;

                items.Add(MapToChannelItemInfo(dto));
            }

            return new ChannelItemResult { Items = items, TotalRecordCount = total };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to get channel items for folder {FolderId}", query.FolderId);
            throw;
        }
    }

    private static ChannelItemInfo MapToChannelItemInfo(ChannelItemDto dto)
    {
        var imageUrl = dto.ImageUrl ?? ArchiveItemPresentation.ThumbnailUrl(dto.Identifier);
        if (dto.Kind == ChannelItemKind.Media)
        {
            return new ChannelItemInfo
            {
                Name = dto.Name,
                Id = dto.Id,
                Type = ChannelItemType.Media,
                ContentType = dto.MediaType == "Audio" ? ChannelMediaContentType.Song : ChannelMediaContentType.Movie,
                MediaType = dto.MediaType == "Audio" ? ChannelMediaType.Audio : ChannelMediaType.Video,
                ImageUrl = imageUrl,
                Overview = dto.Overview,
                ProductionYear = dto.ProductionYear,
                RunTimeTicks = dto.RunTimeTicks,
                HomePageUrl = ArchiveItemPresentation.DetailsUrl(dto.Identifier),
                MediaSources = { CreateMediaSource(dto) },
            };
        }

        return new ChannelItemInfo
        {
            Name = dto.Name,
            Type = ChannelItemType.Folder,
            FolderType = ChannelFolderType.Container,
            Id = dto.Id,
            ImageUrl = imageUrl,
            Overview = dto.Overview,
            ProductionYear = dto.ProductionYear,
            RunTimeTicks = dto.RunTimeTicks,
            HomePageUrl = ArchiveItemPresentation.DetailsUrl(dto.Identifier),
        };
    }

    internal static MediaSourceInfo CreateMediaSource(ChannelItemDto dto)
    {
        return new MediaSourceInfo
        {
            Path = dto.MediaUrl ?? "",
            Protocol = MediaProtocol.Http,
            IsRemote = true,
            RunTimeTicks = dto.RunTimeTicks,
            SupportsProbing = true,
        };
    }
}
