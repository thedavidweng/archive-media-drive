using ArchiveMediaDrive.Core;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Jellyfin.Data.Enums;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ArchiveMediaDrive.Jellyfin;

public sealed class ChannelStructureReconcileHostedService : IHostedService
{
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(20);

    private readonly ILibraryManager _library;
    private readonly IChannelManager _channels;
    private readonly ILogger<ChannelStructureReconcileHostedService> _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lifecycleLock = new();
    private Task? _run;

    public ChannelStructureReconcileHostedService(
        ILibraryManager library,
        IChannelManager channels,
        ILogger<ChannelStructureReconcileHostedService> logger)
    {
        _library = library;
        _channels = channels;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_lifecycleLock)
        {
            if (_run is null)
                _run = Task.Run(() => RunAsync(_stop.Token));
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        Task? run;
        lock (_lifecycleLock)
            run = _run;
        if (run is not null)
        {
            try { await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken)).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(StartupDelay, cancellationToken).ConfigureAwait(false);
            await ReconcileAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ArchiveMediaDrive could not clean leftover channel folders");
        }
    }

    internal async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var channels = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Channel },
            Recursive = true
        });

        var channel = channels.FirstOrDefault(c =>
            string.Equals(c.Name, "ArchiveMediaDrive", StringComparison.OrdinalIgnoreCase));
        if (channel is null)
        {
            _logger.LogInformation("ArchiveMediaDrive channel entity is not in the library yet; skip leftover cleanup");
            return;
        }

        await RefreshFolderAsync(channel, channel.Id, cancellationToken).ConfigureAwait(false);

        var sources = _library.GetItemList(new InternalItemsQuery
        {
            Parent = channel,
            Recursive = false
        });

        foreach (var source in sources.OfType<Folder>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var before = CountChildren(source);
            await RefreshFolderAsync(source, channel.Id, cancellationToken).ConfigureAwait(false);
            var after = CountChildren(source);
            _logger.LogInformation(
                "ArchiveMediaDrive cleaned leftover items under {Name}: {Before} → {After} children",
                source.Name, before, after);
        }
    }

    private int CountChildren(BaseItem folder)
        => _library.GetItemList(new InternalItemsQuery { Parent = folder, Recursive = false, EnableTotalRecordCount = false }).Count;

    private Task RefreshFolderAsync(BaseItem folder, Guid channelId, CancellationToken cancellationToken)
        => _channels.GetChannelItemsInternal(
            new InternalItemsQuery
            {
                Parent = folder,
                EnableTotalRecordCount = false,
                ChannelIds = new[] { channelId }
            },
            new Progress<double>(),
            cancellationToken);
}
