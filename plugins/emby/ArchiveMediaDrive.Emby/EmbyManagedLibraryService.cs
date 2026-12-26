using System.Globalization;
using ArchiveMediaDrive.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;

namespace ArchiveMediaDrive.Emby;

public sealed class EmbyManagedLibraryService : IDisposable
{
    private readonly RcloneEnvironment _rcloneEnvironment;
    private readonly IIaSourceResolver _resolver;
    private readonly string _dataDir;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private ManagedLibraryService? _managedLibrary;
    private bool _disposed;

    public string MountPoint => Path.Combine(_dataDir, "mount");

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
                return _managedLibrary?.IsRunning ?? false;
        }
    }

    public EmbyManagedLibraryService(RcloneEnvironment rcloneEnvironment, IIaSourceResolver resolver, string dataDir)
    {
        _rcloneEnvironment = rcloneEnvironment;
        _resolver = resolver;
        _dataDir = dataDir;
    }

    public async Task ReconcileAsync(PluginOptions options, ILibraryManager libraryManager, CancellationToken cancellationToken)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            var sources = EmbySourceMapper.Map(options);
            var mountPoint = Path.Combine(_dataDir, "mount");
            var libraryName = options.ManagedLibraryName;

            if (!options.ManagedLibraryEnabled || sources.Count == 0)
            {
                await RemoveLibraryAsync(libraryManager, libraryName, mountPoint, cancellationToken).ConfigureAwait(false);
                await StopMountAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            await StopMountAsync(cancellationToken).ConfigureAwait(false);

            var managedLibrary = new ManagedLibraryService(
                new ProcessMountProcessFactory(),
                _rcloneEnvironment,
                sources,
                _resolver,
                mountPoint,
                libraryName);
            lock (_stateLock)
                _managedLibrary = managedLibrary;

            try
            {
                await managedLibrary.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await StopMountAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }

            if (!managedLibrary.IsRunning)
                return;

            await ReconcileLibraryAsync(libraryManager, libraryName, managedLibrary.MountPoint, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopMountAsync(CancellationToken cancellationToken)
    {
        ManagedLibraryService? managedLibrary;
        lock (_stateLock)
        {
            managedLibrary = _managedLibrary;
            _managedLibrary = null;
        }

        if (managedLibrary is null)
            return;

        try
        {
            await managedLibrary.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            managedLibrary.Dispose();
        }
    }

    private async Task RemoveLibraryAsync(ILibraryManager libraryManager, string name, string mountPoint, CancellationToken cancellationToken)
    {
        var folders = libraryManager.GetVirtualFolders();
        foreach (var folder in folders)
        {
            var pluginOwned = string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase)
                || folder.Locations?.Any(location => string.Equals(location, mountPoint, StringComparison.OrdinalIgnoreCase)) == true;
            if (!pluginOwned)
                continue;

            if (TryParseId(folder.Id, out var id))
            {
                try
                {
                    libraryManager.RemoveVirtualFolder(id, false);
                }
                catch
                {
                }
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task ReconcileLibraryAsync(ILibraryManager libraryManager, string name, string mountPoint, CancellationToken cancellationToken)
    {
        var folders = libraryManager.GetVirtualFolders();
        var existing = folders.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

        if (existing is null)
        {
            var options = new LibraryOptions
            {
                PathInfos = new[] { new MediaPathInfo { Path = mountPoint } },
            };
            libraryManager.AddVirtualFolder(name, options, true);
            return;
        }

        if (!TryParseId(existing.Id, out var id))
            return;

        var currentPath = existing.Locations?.FirstOrDefault();
        if (!string.Equals(currentPath, mountPoint, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(currentPath))
                libraryManager.RemoveMediaPath(id, currentPath);

            var folder = FindCollectionFolder(libraryManager, name);
            if (folder is not null)
                libraryManager.AddMediaPaths(folder, new[] { new MediaPathInfo { Path = mountPoint } }, true);
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static CollectionFolder? FindCollectionFolder(ILibraryManager libraryManager, string name)
    {
        var root = libraryManager.GetUserRootFolder();
        return root
            .GetChildren(new InternalItemsQuery())
            .OfType<CollectionFolder>()
            .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryParseId(string? value, out long id)
    {
        id = 0;
        if (string.IsNullOrEmpty(value))
            return false;

        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out id)
            || long.TryParse(value, out id);
    }

    public void Dispose()
    {
        _lifecycleLock.Wait();
        try
        {
            if (_disposed)
                return;

            _disposed = true;
            ManagedLibraryService? managedLibrary;
            lock (_stateLock)
            {
                managedLibrary = _managedLibrary;
                _managedLibrary = null;
            }
            managedLibrary?.Dispose();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(EmbyManagedLibraryService));
    }
}
