using ArchiveMediaDrive.Core;
using Xunit;

namespace ArchiveMediaDrive.Core.Tests;

public sealed class FileSystemSourceSnapshotStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "amd-store-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static SourceSnapshot Snap(string id, int count) => new(
        id, "collection:x", Enumerable.Range(0, count).Select(i => "i" + i).ToList(),
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, count, null);

    [Fact]
    public async Task Repeated_reads_return_the_same_parsed_snapshot()
    {
        var store = new FileSystemSourceSnapshotStore(_dir);
        await store.SaveAsync(Snap("s", 3), CancellationToken.None);

        var first = await store.GetAsync("s", CancellationToken.None);
        var second = await store.GetAsync("s", CancellationToken.None);

        Assert.Same(first, second);
        Assert.Equal(3, first!.Count);
    }

    [Fact]
    public async Task A_snapshot_written_by_another_store_is_noticed()
    {
        var reader = new FileSystemSourceSnapshotStore(_dir);
        var writer = new FileSystemSourceSnapshotStore(_dir);
        await writer.SaveAsync(Snap("s", 2), CancellationToken.None);
        Assert.Equal(2, (await reader.GetAsync("s", CancellationToken.None))!.Count);

        await Task.Delay(30);
        await writer.SaveAsync(Snap("s", 5), CancellationToken.None);

        Assert.Equal(5, (await reader.GetAsync("s", CancellationToken.None))!.Count);
    }
}
