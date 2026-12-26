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

    [Fact]
    public async Task SaveAsync_round_trips_unicode_items_without_leaving_a_candidate_file()
    {
        var store = new FileSystemSourceSnapshotStore(_dir);
        var snapshot = Snap("source/with unicode", 1) with
        {
            Items = new[] { new ResolvedItem { Identifier = " café/ ", Title = "café" } },
        };

        await store.SaveAsync(snapshot, CancellationToken.None);
        var loaded = await store.GetAsync(snapshot.SourceId, CancellationToken.None);

        Assert.Equal("café", loaded!.Items![0].Title);
        Assert.Empty(Directory.GetFiles(_dir, "source-with-unicode.json.new*"));
        Assert.True(File.Exists(Path.Combine(_dir, "source-with-unicode.json")));
    }

    [Fact]
    public async Task Concurrent_saves_to_the_same_source_do_not_delete_each_others_candidates()
    {
        var store = new FileSystemSourceSnapshotStore(_dir);
        var first = store.SaveAsync(Snap("shared", 2000), CancellationToken.None);
        var second = store.SaveAsync(Snap("shared", 3000), CancellationToken.None);

        var errors = await Task.WhenAll(CaptureException(first), CaptureException(second));

        Assert.Contains(errors, error => error is null);
        var loaded = await store.GetAsync("shared", CancellationToken.None);
        Assert.Contains(loaded!.Count, new[] { 2000, 3000 });
        Assert.Empty(Directory.GetFiles(_dir, "shared.json.new*"));
    }

    private static async Task<Exception?> CaptureException(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    [Fact]
    public void AtomicFile_sanitizes_file_names_with_a_fallback()
    {
        Assert.Equal("abc-def-1_9", AtomicFile.SanitizeFileName("abc def/1_9", "fallback"));
        Assert.Equal("fallback", AtomicFile.SanitizeFileName("///", "fallback"));
    }

    [Fact]
    public void AtomicFile_replaces_new_and_existing_targets()
    {
        var target = Path.Combine(_dir, "target.json");
        var first = Path.Combine(_dir, "first.json");
        var second = Path.Combine(_dir, "second.json");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");

        AtomicFile.Replace(first, target);
        Assert.Equal("first", File.ReadAllText(target));
        Assert.False(File.Exists(first));

        AtomicFile.Replace(second, target);
        Assert.Equal("second", File.ReadAllText(target));
        Assert.False(File.Exists(second));
    }
}
