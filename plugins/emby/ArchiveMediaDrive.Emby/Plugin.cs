using ArchiveMediaDrive.Core;
using MediaBrowser.Common;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;

namespace ArchiveMediaDrive.Emby;

public sealed class Plugin : BasePluginSimpleUI<PluginOptions>, IHasWebPages
{
    private readonly IApplicationHost _applicationHost;
    private readonly object _initLock = new();
    private readonly SemaphoreSlim _applyLock = new(1, 1);
    private RcloneEnvironment? _rcloneEnvironment;
    private IRcloneGateway? _rcloneGateway;
    private EmbyManagedLibraryService? _managedLibrary;
    private ChannelMappingService? _channelMapping;
    private SourceRefreshService? _sourceRefresh;
    private FileSystemSourceSnapshotStore? _sourceStore;
    private IConfigurationCoordinator? _configurationCoordinator;
    private IDiagnosticsPackageBuilder? _diagnosticsBuilder;
    private bool _servicesReady;
    private static readonly HttpClient SharedHttpClient = new();

    public Plugin(IApplicationHost applicationHost)
        : base(applicationHost)
    {
        _applicationHost = applicationHost;
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override Guid Id => Guid.Parse("22b4b6cb-f3c0-44bd-a0ce-8c10e5263402");
    public override string Name => "ArchiveMediaDrive";
    public override string Description => "Use Internet Archive as an Emby media source.";

    public RcloneEnvironment RcloneEnvironment
    {
        get
        {
            EnsureServices();
            return _rcloneEnvironment!;
        }
    }

    public IRcloneGateway RcloneGateway
    {
        get
        {
            EnsureServices();
            return _rcloneGateway!;
        }
    }

    public ChannelMappingService ChannelMapping
    {
        get
        {
            EnsureServices();
            return _channelMapping!;
        }
    }

    public EmbyManagedLibraryService ManagedLibrary
    {
        get
        {
            EnsureServices();
            return _managedLibrary!;
        }
    }

    public ISourceSnapshotStore SourceStore
    {
        get
        {
            EnsureServices();
            return _sourceStore!;
        }
    }

    public SourceRefreshService SourceRefresh
    {
        get
        {
            EnsureServices();
            return _sourceRefresh!;
        }
    }

    public IConfigurationCoordinator ConfigurationCoordinator
    {
        get
        {
            EnsureServices();
            return _configurationCoordinator!;
        }
    }

    public IDiagnosticsPackageBuilder DiagnosticsPackageBuilder
    {
        get
        {
            EnsureServices();
            return _diagnosticsBuilder!;
        }
    }

    public string HostVersion => _applicationHost?.ApplicationVersion?.ToString() ?? string.Empty;

    public PluginOptions GetCurrentOptions()
        => GetOptions();

    public IReadOnlyList<SourceDefinition> GetSourceDefinitions()
        => EmbySourceMapper.Map(GetOptions());

    protected override bool OnOptionsSaving(PluginOptions options)
        => EmbySourceMapper.TryValidate(options, out _);

    protected override void OnOptionsSaved(PluginOptions options)
    {
        _ = ApplyConfigurationAsync(options);
    }

    private async Task ApplyConfigurationAsync(PluginOptions options)
    {
        try
        {
            await _applyLock.WaitAsync().ConfigureAwait(false);
            try
            {
                EnsureServices();
                var sources = EmbySourceMapper.Map(options);
                await _configurationCoordinator!.ApplyAsync(sources, default).ConfigureAwait(false);
                await ReconcileManagedLibraryAsync(options).ConfigureAwait(false);
            }
            finally
            {
                _applyLock.Release();
            }
        }
        catch (Exception)
        {
        }
    }

    public override void OnUninstalling()
    {
        try
        {
            lock (_initLock)
                _managedLibrary?.Dispose();
        }
        finally
        {
            base.OnUninstalling();
        }
    }

    private async Task ReconcileManagedLibraryAsync(PluginOptions options)
    {
        try
        {
            EnsureServices();
            var libraryManager = _applicationHost.Resolve<MediaBrowser.Controller.Library.ILibraryManager>();
            if (libraryManager is null)
                return;

            await _managedLibrary!.ReconcileAsync(options, libraryManager, default).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private void EnsureServices()
    {
        if (Volatile.Read(ref _servicesReady))
            return;

        lock (_initLock)
        {
            if (Volatile.Read(ref _servicesReady))
                return;

            var dataDir = DataFolderPath;
            Directory.CreateDirectory(dataDir);

            var manifest = RcloneManifestLoader.LoadFromPluginData(dataDir);
            var downloader = new HttpAssetDownloader(SharedHttpClient, manifest.ReleaseBaseUrl);
            var rid = RcloneEnvironment.DetectRid();
            var runtimeManager = new RcloneRuntimeManager(dataDir, manifest, downloader, rid);
            var rcloneEnvironment = new RcloneEnvironment(runtimeManager, Path.Combine(dataDir, "rclone"));
            var rcloneGateway = new RcloneLoopbackGateway(rcloneEnvironment);
            var resolver = new IaSourceResolver(SharedHttpClient);
            var sourceStore = new FileSystemSourceSnapshotStore(Path.Combine(dataDir, "sources"));
            var sourceRefresh = new SourceRefreshService(resolver, sourceStore);
            var channelMapping = new ChannelMappingService(sourceRefresh, sourceStore, rcloneGateway);
            var configurationCoordinator = new ConfigurationCoordinator(
                rcloneEnvironment,
                sourceRefresh,
                sourceStore,
                resolver,
                dataDir,
                mount: null);
            var diagnosticsBuilder = new DiagnosticsPackageBuilder();
            var managedLibrary = new EmbyManagedLibraryService(
                rcloneEnvironment,
                resolver,
                dataDir);

            _rcloneEnvironment = rcloneEnvironment;
            _rcloneGateway = rcloneGateway;
            _sourceStore = sourceStore;
            _sourceRefresh = sourceRefresh;
            _channelMapping = channelMapping;
            _configurationCoordinator = configurationCoordinator;
            _diagnosticsBuilder = diagnosticsBuilder;
            _managedLibrary = managedLibrary;
            Volatile.Write(ref _servicesReady, true);
        }
    }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        var prefix = GetType().Namespace;
        return new[]
        {
            new PluginPageInfo
            {
                Name = "ArchiveMediaDriveStatus",
                EmbeddedResourcePath = $"{prefix}.WebUI.ArchiveMediaDriveStatus.html",
            },
            new PluginPageInfo
            {
                Name = "ArchiveMediaDriveStatusjs",
                EmbeddedResourcePath = $"{prefix}.WebUI.ArchiveMediaDriveStatus.js",
            },
        };
    }
}
