using System.Net;
using System.Reflection;
using System.Text;
using ArchiveMediaDrive.Jellyfin;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ArchiveMediaDrive.Jellyfin.Tests;

public sealed class PluginServiceRegistrationTests : IDisposable
{
    public PluginServiceRegistrationTests()
    {
        Plugin.ResetInstanceForTests();
    }

    public void Dispose()
    {
        Plugin.ResetInstanceForTests();
    }

    [Fact]
    public void RegisterServices_succeeds_before_the_plugin_instance_is_created()
    {
        Assert.Null(Plugin.Instance);

        var services = new ServiceCollection();
        var registrator = new PluginServiceRegistrator();

        var exception = Record.Exception(() =>
            registrator.RegisterServices(services, new StubApplicationHost()));

        Assert.Null(exception);
        Assert.Null(Plugin.Instance);

        using var paths = new StubApplicationPaths();
        var plugin = new Plugin(paths, new StubXmlSerializer());

        Assert.Same(plugin, Plugin.Instance);
    }

    [Fact]
    public void GetDataDirectory_uses_application_paths_from_the_service_provider()
    {
        Assert.Null(Plugin.Instance);

        using var paths = new StubApplicationPaths();
        var services = new ServiceCollection();
        services.AddSingleton<IApplicationPaths>(paths);

        var dataDir = PluginServiceRegistrator.GetDataDirectory(services.BuildServiceProvider());

        Assert.Equal(Path.Combine(paths.PluginConfigurationsPath, "ArchiveMediaDrive"), dataDir);
        Assert.True(Directory.Exists(dataDir));
        Assert.NotEqual(paths.PluginsPath, Path.GetDirectoryName(dataDir));
        Assert.Null(Plugin.Instance);
    }

    [Fact]
    public void Source_configuration_parse_reuses_the_last_result_while_json_is_unchanged()
    {
        var json = "[{\"id\":\"prelinger\",\"name\":\"Prelinger\",\"kind\":\"Collection\",\"value\":\"prelinger\",\"enabled\":true,\"refreshMinutes\":720}]";
        var copy = new string(json.ToCharArray());

        var first = SourceConfigurationParser.Parse(json);
        var second = SourceConfigurationParser.Parse(copy);
        var changed = SourceConfigurationParser.Parse(json.Replace("720", "360", StringComparison.Ordinal));

        Assert.Same(first, second);
        Assert.NotSame(first, changed);
        Assert.Equal(360, changed[0].RefreshMinutes);
    }

    [Fact]
    public void Source_configuration_parse_publishes_the_cached_result_to_concurrent_readers()
    {
        var json = "[{\"id\":\"prelinger\",\"name\":\"Prelinger\",\"kind\":\"Collection\",\"value\":\"prelinger\",\"enabled\":true,\"refreshMinutes\":720}]";
        var expected = SourceConfigurationParser.Parse(json);
        var results = new IReadOnlyList<ArchiveMediaDrive.Core.SourceDefinition>[64];

        Parallel.For(0, results.Length, i => results[i] = SourceConfigurationParser.Parse(json));

        Assert.All(results, result => Assert.Same(expected, result));
    }

    [Fact]
    public void Warm_up_service_is_registered_as_a_hosted_service()
    {
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, new StubApplicationHost());

        Assert.Contains(services, d =>
            d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
            && d.ImplementationFactory is not null);
        Assert.Contains(services, d => d.ServiceType == typeof(SourceWarmupHostedService));
        Assert.Contains(services, d => d.ServiceType == typeof(ArchiveMediaDrive.Core.IArchiveFileCatalog));
        Assert.Contains(services, d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
            && d.ImplementationType == typeof(ChannelStructureReconcileHostedService));
    }

    [Fact]
    public void Channel_is_discoverable_the_way_Jellyfin_12_ChannelManager_receives_it()
    {
        Assert.Null(Plugin.Instance);
        using var paths = new StubApplicationPaths();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IApplicationPaths>(paths);
        new PluginServiceRegistrator().RegisterServices(services, new StubApplicationHost());

        using var provider = services.BuildServiceProvider();
        var channels = provider.GetRequiredService<IEnumerable<IChannel>>().ToArray();

        var channel = Assert.Single(channels);
        Assert.IsType<ArchiveMediaDriveChannel>(channel);
        Assert.Equal("ArchiveMediaDrive", channel.Name);
    }

    [Fact]
    public void Every_public_IChannel_in_the_plugin_assembly_is_registered_as_IChannel()
    {
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, new StubApplicationHost());

        var registered = services
            .Where(d => d.ServiceType == typeof(IChannel))
            .ToArray();
        var channelTypes = typeof(Plugin).Assembly.GetExportedTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(IChannel).IsAssignableFrom(t))
            .ToArray();

        Assert.NotEmpty(channelTypes);
        Assert.Equal(channelTypes.Length, registered.Length);
    }

    private sealed class StubApplicationHost : IServerApplicationHost
    {
        public bool CoreStartupHasCompleted => false;
        public int HttpPort => 8096;
        public int HttpsPort => 8920;
        public bool ListenWithHttps => false;
        public string FriendlyName => "test";
        public string? RestoreBackupPath { get; set; }
        public string Name => "test";
        public string SystemId => "test";
        public bool HasPendingRestart => false;
        public bool ShouldRestart { get; set; }
        public Version ApplicationVersion => new(12, 4, 0, 0);
        public IServiceProvider? ServiceProvider { get; set; }
        public string ApplicationVersionString => "12.4.0";
        public string ApplicationUserAgent => "test";
        public string ApplicationUserAgentAddress => "test";
        public event EventHandler? HasPendingRestartChanged;

        public string GetSmartApiUrl(HttpRequest request) => "http://localhost";
        public string GetSmartApiUrl(IPAddress remoteAddr) => "http://localhost";
        public string GetSmartApiUrl(string hostname) => "http://localhost";
        public string GetApiUrlForLocalAccess(IPAddress ipAddress, bool allowHttps = false) => "http://localhost";
        public string GetLocalApiUrl(string hostname, string scheme = null!, int? port = null) => "http://localhost";
        public string ExpandVirtualPath(string path) => path;
        public string ReverseVirtualPath(string path) => path;
        public IEnumerable<Assembly> GetApiPluginAssemblies() => Array.Empty<Assembly>();
        public void NotifyPendingRestart() => HasPendingRestartChanged?.Invoke(this, EventArgs.Empty);
        public IReadOnlyCollection<T> GetExports<T>(bool manageLifetime = true) => Array.Empty<T>();
        public IReadOnlyCollection<T> GetExports<T>(MediaBrowser.Common.CreationDelegateFactory defaultFunc, bool manageLifetime = true) => Array.Empty<T>();
        public IEnumerable<Type> GetExportTypes<T>() => Array.Empty<Type>();
        public T Resolve<T>() => throw new NotSupportedException();
        public void Init(IServiceCollection serviceCollection) { }
    }

    private sealed class StubApplicationPaths : IApplicationPaths, IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "amd-jellyfin-test-" + Guid.NewGuid().ToString("N"));

        public StubApplicationPaths()
        {
            Directory.CreateDirectory(ProgramDataPath);
            Directory.CreateDirectory(PluginConfigurationsPath);
            Directory.CreateDirectory(PluginsPath);
        }

        public string ProgramDataPath => Path.Combine(_root, "data");
        public string WebPath => Path.Combine(_root, "web");
        public string ProgramSystemPath => Path.Combine(_root, "system");
        public string DataPath => Path.Combine(_root, "data");
        public string ImageCachePath => Path.Combine(_root, "cache", "images");
        public string PluginsPath => Path.Combine(_root, "data", "plugins");
        public string PluginConfigurationsPath => Path.Combine(_root, "data", "config", "plugins");
        public string LogDirectoryPath => Path.Combine(_root, "log");
        public string ConfigurationDirectoryPath => Path.Combine(_root, "data", "config");
        public string SystemConfigurationFilePath => Path.Combine(ConfigurationDirectoryPath, "system.xml");
        public string CachePath => Path.Combine(_root, "cache");
        public string TempDirectory => Path.Combine(_root, "tmp");
        public string VirtualDataPath => "%AppDataPath%";
        public string TrickplayPath => Path.Combine(_root, "trickplay");
        public string BackupPath => Path.Combine(_root, "backup");

        public void MakeSanityCheckOrThrow() { }
        public void CreateAndCheckMarker(string path, string markerName, bool recursive = false) { }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { }
        }
    }

    private sealed class StubXmlSerializer : IXmlSerializer
    {
        public object DeserializeFromStream(Type type, Stream stream)
            => Activator.CreateInstance(type)!;

        public void SerializeToStream(object obj, Stream stream) { }

        public void SerializeToFile(object obj, string file) { }

        public object DeserializeFromFile(Type type, string file)
        {
            if (!File.Exists(file))
                throw new FileNotFoundException(file);
            return Activator.CreateInstance(type)!;
        }

        public object DeserializeFromBytes(Type type, byte[] buffer)
            => Activator.CreateInstance(type)!;
    }
}
