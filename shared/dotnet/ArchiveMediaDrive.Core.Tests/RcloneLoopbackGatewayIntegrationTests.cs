using System.Diagnostics;
using ArchiveMediaDrive.Core;
using Xunit;

namespace ArchiveMediaDrive.Core.Tests;

[Trait("Category", "Integration")]
public sealed class RcloneLoopbackGatewayIntegrationTests
{
    private static readonly string RcloneBinary = FindRclone();
    private static readonly string ConfigPath = WriteTempConfig();

    private static string FindRclone()
    {
        var path = Environment.GetEnvironmentVariable("AMD_TEST_RCLONE_BINARY") ?? "rclone";
        try
        {
            var psi = new ProcessStartInfo(path, "version")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
            return p is { ExitCode: 0 } ? path : "";
        }
        catch
        {
            return "";
        }
    }

    private static string WriteTempConfig()
    {
        var path = Path.Combine(Path.GetTempPath(), $"amd-test-rclone-{Guid.NewGuid():N}.conf");
        File.WriteAllText(path, "[archive-media-drive-ia]\ntype = internetarchive\n");
        return path;
    }

    [Fact]
    public async Task Probe_returns_rclone_version_when_binary_available()
    {
        if (string.IsNullOrEmpty(RcloneBinary))
        {
            return;
        }

        var process = new RcloneProcess(RcloneBinary, ConfigPath, "archive-media-drive-ia");
        var gateway = new RcloneLoopbackGateway(process);

        var probe = await gateway.ProbeAsync(CancellationToken.None);

        Assert.False(string.IsNullOrEmpty(probe.Version));
        Assert.False(string.IsNullOrEmpty(probe.Platform));
    }
}
