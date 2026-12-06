using ArchiveMediaDrive.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ArchiveMediaDrive.Jellyfin;

public sealed class SourceWarmupHostedService : IHostedService, IDisposable
{
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan NightlyLookAhead = TimeSpan.FromHours(24);

    private readonly ChannelMappingService _mapping;
    private readonly Func<IReadOnlyList<SourceDefinition>> _getSources;
    private readonly Func<PluginConfiguration> _getConfiguration;
    private readonly ILogger<SourceWarmupHostedService> _logger;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public SourceWarmupHostedService(
        ChannelMappingService mapping,
        Func<IReadOnlyList<SourceDefinition>> getSources,
        Func<PluginConfiguration> getConfiguration,
        ILogger<SourceWarmupHostedService> logger)
    {
        _mapping = mapping;
        _getSources = getSources;
        _getConfiguration = getConfiguration;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _mapping.RefreshCompleted += OnRefreshCompleted;
        _loop = Task.Run(() => RunAsync(_stop.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _mapping.RefreshCompleted -= OnRefreshCompleted;
        _stop.Cancel();
        if (_loop is not null)
        {
            try
            {
                await Task.WhenAny(_loop, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public void Dispose() => _stop.Dispose();

    private void OnRefreshCompleted(string summary)
        => _logger.LogInformation("ArchiveMediaDrive source refresh: {Summary}", summary);

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(StartupDelay, cancellationToken).ConfigureAwait(false);
            await WarmAsync(TimeSpan.Zero, "startup", cancellationToken).ConfigureAwait(false);

            while (!cancellationToken.IsCancellationRequested)
            {
                var config = _getConfiguration();
                if (!config.NightlyWarmupEnabled)
                {
                    await Task.Delay(TimeSpan.FromHours(1), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var hour = Math.Clamp(config.NightlyWarmupHour, 0, 23);
                var zone = TimeZoneInfo.Local;
                var next = NightlyWarmupSchedule.NextRun(DateTimeOffset.UtcNow, zone, hour);
                _logger.LogInformation("ArchiveMediaDrive next nightly warm-up: {Next}", TimeZoneInfo.ConvertTime(next, zone).ToString("yyyy-MM-dd HH:mm zzz"));
                var reached = await DelayUntilAsync(next, hour, cancellationToken).ConfigureAwait(false);
                if (reached)
                    await WarmAsync(NightlyLookAhead, "nightly", cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ArchiveMediaDrive warm-up loop stopped unexpectedly");
        }
    }

    private async Task<bool> DelayUntilAsync(DateTimeOffset target, int hour, CancellationToken cancellationToken)
    {
        while (true)
        {
            var remaining = target - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return true;
            await Task.Delay(remaining > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : remaining, cancellationToken).ConfigureAwait(false);

            var config = _getConfiguration();
            if (!config.NightlyWarmupEnabled || Math.Clamp(config.NightlyWarmupHour, 0, 23) != hour)
                return false;
        }
    }

    internal async Task WarmAsync(TimeSpan lookAhead, string reason, CancellationToken cancellationToken)
    {
        foreach (var source in _getSources().Where(s => s.Enabled && s.Kind != SourceKind.Item))
        {
            try
            {
                var snapshot = await _mapping.RefreshSourceAsync(source, onlyIfStale: true, cancellationToken, lookAhead).ConfigureAwait(false);
                _logger.LogInformation("ArchiveMediaDrive {Reason} warm-up: {SourceId} has {Count} items (last refreshed {RefreshedAt})",
                    reason, source.Id, snapshot.Identifiers.Count, snapshot.RefreshedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ArchiveMediaDrive {Reason} warm-up failed for {SourceId}", reason, source.Id);
            }
        }
    }
}
