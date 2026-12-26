using System.IO.Compression;
using System.Text.Json;
using ArchiveMediaDrive.Core;
using Xunit;

namespace ArchiveMediaDrive.Core.Tests;

public sealed class DiagnosticsPackageBuilderTests
{
    [Fact]
    public async Task BuildAsync_writes_expected_zip_entries()
    {
        var context = new DiagnosticsPackageContext
        {
            Sources = new[]
            {
                new SourceDefinition { Id = "source-1", Name = "Source One", Kind = SourceKind.Collection, Value = "-collection" },
            },
            Probe = new RcloneProbe { Version = "1.74.4", Platform = "linux", Architecture = "x64" },
            PluginVersion = "1.2.3",
            HostVersion = "10.11.0",
            RecentLogs = new[] { "started" },
        };

        using var output = await BuildAsync(context);
        using var zip = new ZipArchive(output, ZipArchiveMode.Read);

        Assert.Equal(
            new[] { "config.json", "receipt.json", "rclone.json", "status.json", "source-summary.json", "logs.txt" },
            zip.Entries.Select(entry => entry.FullName));

        using var receipt = JsonDocument.Parse(ReadEntry(zip, "receipt.json"));
        Assert.Equal(JsonValueKind.Object, receipt.RootElement.ValueKind);
        Assert.False(receipt.RootElement.EnumerateObject().MoveNext());

        using var status = JsonDocument.Parse(ReadEntry(zip, "status.json"));
        Assert.Equal("1.2.3", status.RootElement.GetProperty("pluginVersion").GetString());
        Assert.Equal("ok", status.RootElement.GetProperty("runtimeStatus").GetString());
    }

    [Fact]
    public async Task BuildAsync_redacts_secret_json_properties()
    {
        const string secret = "super-secret-authentication-value";
        var context = new DiagnosticsPackageContext
        {
            Sources = new[]
            {
                new SourceDefinition
                {
                    Id = "source-1",
                    Name = "Source One",
                    Kind = SourceKind.Collection,
                    Value = "collection",
                    AuthenticationRef = secret,
                },
            },
        };

        using var output = await BuildAsync(context);
        using var zip = new ZipArchive(output, ZipArchiveMode.Read);
        var config = ReadEntry(zip, "config.json");

        Assert.DoesNotContain(secret, config);
        using var document = JsonDocument.Parse(config);
        Assert.Equal("<redacted>", document.RootElement[0].GetProperty("authenticationRef").GetString());
    }

    [Fact]
    public async Task BuildAsync_redacts_secret_log_values_line_by_line()
    {
        var context = new DiagnosticsPackageContext
        {
            RecentLogs = new[]
            {
                "download token=abc123 complete",
                "query api_key=xyz789&format=json",
                "login password=hunter2",
                "secret=do-not-write",
            },
        };

        using var output = await BuildAsync(context);
        using var zip = new ZipArchive(output, ZipArchiveMode.Read);
        var lines = ReadEntry(zip, "logs.txt").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(
            new[]
            {
                "download token=<redacted> complete",
                "query api_key=<redacted>&format=json",
                "login password=<redacted>",
                "secret=<redacted>",
            },
            lines);
        Assert.DoesNotContain("abc123", string.Join('\n', lines));
        Assert.DoesNotContain("xyz789", string.Join('\n', lines));
        Assert.DoesNotContain("hunter2", string.Join('\n', lines));
        Assert.DoesNotContain("do-not-write", string.Join('\n', lines));
    }

    private static async Task<MemoryStream> BuildAsync(DiagnosticsPackageContext context)
    {
        var output = new MemoryStream();
        await new DiagnosticsPackageBuilder().BuildAsync(context, output, CancellationToken.None);
        output.Position = 0;
        return output;
    }

    private static string ReadEntry(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open());
        return reader.ReadToEnd();
    }
}
