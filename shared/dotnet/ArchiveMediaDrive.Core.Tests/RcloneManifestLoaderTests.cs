using ArchiveMediaDrive.Core;
using Xunit;

namespace ArchiveMediaDrive.Core.Tests;

public sealed class RcloneManifestLoaderTests
{
    [Fact]
    public void Load_throws_for_invalid_json()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "not json");
            Assert.Throws<RcloneRuntimeException>(() => RcloneManifestLoader.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Load_throws_for_corrupt_manifest()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{\"schema\":1}");
            Assert.Throws<RcloneRuntimeException>(() => RcloneManifestLoader.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LoadFromPluginData_extracts_embedded_manifest_and_license()
    {
        var directory = Path.Combine(Path.GetTempPath(), "amd-manifest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var manifest = RcloneManifestLoader.LoadFromPluginData(directory);

            Assert.False(string.IsNullOrWhiteSpace(manifest.Version));
            Assert.True(File.Exists(Path.Combine(directory, "runtime", "rclone", "manifest.json")));
            Assert.True(File.Exists(Path.Combine(directory, "LICENSE")));
            Assert.Empty(Directory.GetFiles(Path.Combine(directory, "runtime", "rclone"), "*.new-*"));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void Manifest_rejects_unsupported_schema_version()
    {
        var manifest = new RcloneManifest
        {
            Schema = 2,
            Version = "1.74.4",
            ReleaseBaseUrl = "https://downloads.rclone.org/v1.74.4",
            Assets = new Dictionary<string, RcloneAsset>
            {
                ["linux-x64"] = new() { Filename = "rclone.zip", Sha256 = new string('0', 64) },
            },
        };

        Assert.Throws<RcloneRuntimeException>(() => manifest.Validate());
    }
}
