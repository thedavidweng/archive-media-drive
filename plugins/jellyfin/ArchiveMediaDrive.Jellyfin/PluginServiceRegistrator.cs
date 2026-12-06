using System.Text.Json;
using ArchiveMediaDrive.Core;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ArchiveMediaDrive.Jellyfin;

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        ArgumentNullException.ThrowIfNull(serviceCollection);
        ArgumentNullException.ThrowIfNull(applicationHost);

        serviceCollection.AddSingleton<HttpClient>();

        serviceCollection.AddSingleton<IRcloneRuntimeManager>(sp =>
        {
            var dataDir = GetDataDirectory(sp);
            var http = sp.GetRequiredService<HttpClient>();
            var manifest = RcloneManifestLoader.LoadFromPluginData(dataDir);
            var downloader = new HttpAssetDownloader(http, manifest.ReleaseBaseUrl);
            var rid = RcloneEnvironment.DetectRid();
            return new RcloneRuntimeManager(dataDir, manifest, downloader, rid);
        });

        serviceCollection.AddSingleton<RcloneEnvironment>(sp =>
        {
            var runtime = sp.GetRequiredService<IRcloneRuntimeManager>();
            var configDir = Path.Combine(GetDataDirectory(sp), "rclone");
            return new RcloneEnvironment(runtime, configDir);
        });

        serviceCollection.AddSingleton<IIaSourceResolver, IaSourceResolver>();
        serviceCollection.AddSingleton<ISourceSnapshotStore>(sp =>
            new FileSystemSourceSnapshotStore(Path.Combine(GetDataDirectory(sp), "sources")));
        serviceCollection.AddSingleton<SourceRefreshService>();

        serviceCollection.AddSingleton<IRcloneGateway>(sp =>
        {
            var env = sp.GetRequiredService<RcloneEnvironment>();
            return new RcloneLoopbackGateway(env);
        });

        serviceCollection.AddSingleton<IDiagnosticsPackageBuilder, DiagnosticsPackageBuilder>();

        serviceCollection.AddSingleton<IArchiveFileCatalog>(sp =>
            new ArchiveFileCatalog(sp.GetRequiredService<HttpClient>(), Path.Combine(GetDataDirectory(sp), "files")));
        serviceCollection.AddSingleton<ChannelMappingService>();

        serviceCollection.AddSingleton<IReadOnlyList<SourceDefinition>>(_ =>
        {
            var plugin = Plugin.Instance;
            var config = plugin?.Configuration ?? new PluginConfiguration();
            return LoadSources(config.SourcesJson);
        });

        serviceCollection.AddSingleton<ChannelService>(sp =>
        {
            var mapping = sp.GetRequiredService<ChannelMappingService>();
            var logger = sp.GetRequiredService<ILogger<ChannelService>>();
            return new ChannelService(mapping, () => LoadSources(Plugin.Instance?.Configuration.SourcesJson ?? "[]"), logger);
        });

        serviceCollection.AddSingleton<ArchiveMediaDriveChannel>();
        serviceCollection.AddSingleton<IChannel>(sp => sp.GetRequiredService<ArchiveMediaDriveChannel>());

        serviceCollection.AddSingleton<ManagedLibraryService>(sp =>
        {
            var env = sp.GetRequiredService<RcloneEnvironment>();
            var resolver = sp.GetRequiredService<IIaSourceResolver>();
            var sources = sp.GetRequiredService<IReadOnlyList<SourceDefinition>>();
            var plugin = Plugin.Instance;
            var config = plugin?.Configuration ?? new PluginConfiguration();
            var mountPoint = Path.Combine(GetDataDirectory(sp), "mount");
            return new ManagedLibraryService(
                new ProcessMountProcessFactory(),
                env,
                sources,
                resolver,
                mountPoint,
                config.ManagedLibraryName);
        });

        serviceCollection.AddSingleton<IConfigurationCoordinator>(sp =>
        {
            var env = sp.GetRequiredService<RcloneEnvironment>();
            var refresh = sp.GetRequiredService<SourceRefreshService>();
            var store = sp.GetRequiredService<ISourceSnapshotStore>();
            var resolver = sp.GetRequiredService<IIaSourceResolver>();
            var mount = sp.GetRequiredService<ManagedLibraryService>();
            return new ConfigurationCoordinator(env, refresh, store, resolver, GetDataDirectory(sp), mount);
        });

        serviceCollection.AddTransient<ArchiveMediaDriveController>();

        serviceCollection.AddHostedService<ChannelStructureReconcileHostedService>();

        serviceCollection.AddHostedService<ManagedLibraryHostedService>();

        serviceCollection.AddSingleton<SourceWarmupHostedService>(sp => new SourceWarmupHostedService(
            sp.GetRequiredService<ChannelMappingService>(),
            () => LoadSources(Plugin.Instance?.Configuration.SourcesJson ?? "[]"),
            () => Plugin.Instance?.Configuration ?? new PluginConfiguration(),
            sp.GetRequiredService<ILogger<SourceWarmupHostedService>>()));
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<SourceWarmupHostedService>());
    }

    internal const string DataFolderName = "ArchiveMediaDrive";

    internal static string GetDataDirectory(IServiceProvider serviceProvider)
    {
        var paths = serviceProvider.GetService<IServerApplicationPaths>()
            ?? serviceProvider.GetService<IApplicationPaths>()
            ?? Plugin.Instance?.ApplicationPaths;
        if (paths is null || string.IsNullOrWhiteSpace(paths.PluginConfigurationsPath))
            throw new InvalidOperationException("Jellyfin application paths are not available");

        var dataDir = Path.Combine(paths.PluginConfigurationsPath, DataFolderName);
        if (string.Equals(Path.GetDirectoryName(dataDir), paths.PluginsPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("ArchiveMediaDrive data directory must not be a top-level plugins folder");

        Directory.CreateDirectory(dataDir);
        return dataDir;
    }

    private static IReadOnlyList<SourceDefinition> LoadSources(string sourcesJson)
    {
        if (string.IsNullOrEmpty(sourcesJson))
            return Array.Empty<SourceDefinition>();

        try
        {
            var doc = JsonDocument.Parse(sourcesJson);
            var sources = new List<SourceDefinition>();
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                var kind = element.GetProperty("kind").GetString()!;
                sources.Add(new SourceDefinition
                {
                    Id = element.GetProperty("id").GetString()!,
                    Name = element.GetProperty("name").GetString()!,
                    Kind = (SourceKind)Enum.Parse(typeof(SourceKind), kind, true),
                    Value = element.GetProperty("value").GetString()!,
                    Enabled = element.GetProperty("enabled").GetBoolean(),
                    RefreshMinutes = element.GetProperty("refreshMinutes").GetInt32(),
                });
            }
            return sources;
        }
        catch
        {
            return Array.Empty<SourceDefinition>();
        }
    }
}
