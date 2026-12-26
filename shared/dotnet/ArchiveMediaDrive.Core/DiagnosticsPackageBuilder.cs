using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ArchiveMediaDrive.Core;

public sealed class DiagnosticsPackageContext
{
    public IReadOnlyList<SourceDefinition> Sources { get; init; } = Array.Empty<SourceDefinition>();
    public RcloneReceipt? Receipt { get; init; }
    public RcloneProbe? Probe { get; init; }
    public bool MountRunning { get; init; }
    public string? MountPath { get; init; }
    public long CacheUsageBytes { get; init; }
    public DateTimeOffset? LastRefresh { get; init; }
    public int SourceCount { get; init; }
    public int ItemCount { get; init; }
    public string? LastError { get; init; }
    public IReadOnlyList<SourceSnapshot> SourceSummaries { get; init; } = Array.Empty<SourceSnapshot>();
    public string PluginVersion { get; init; } = string.Empty;
    public string HostVersion { get; init; } = string.Empty;
    public IReadOnlyList<string>? RecentLogs { get; init; }
}

public interface IDiagnosticsPackageBuilder
{
    Task BuildAsync(DiagnosticsPackageContext context, Stream output, CancellationToken cancellationToken);
}

public sealed class DiagnosticsPackageBuilder : IDiagnosticsPackageBuilder
{
    private static readonly Regex SecretPropertyPattern = new("(api.?key|token|password|secret|auth|authenticationRef)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SecretLogPattern = new("(token|api.?key|password|secret)=[^&\\s]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task BuildAsync(DiagnosticsPackageContext context, Stream output, CancellationToken cancellationToken)
    {
        if (context is null)
            throw new ArgumentNullException(nameof(context));

        if (output is null)
            throw new ArgumentNullException(nameof(output));

        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);

        await AddJsonEntryAsync(zip, "config.json", context.Sources, cancellationToken);
        await AddJsonEntryAsync(zip, "receipt.json", context.Receipt ?? new object(), cancellationToken);

        var rcloneInfo = new
        {
            version = context.Probe?.Version ?? string.Empty,
            platform = context.Probe?.Platform ?? string.Empty,
            architecture = context.Probe?.Architecture ?? string.Empty,
            executableHash = context.Receipt?.ExecutableSha256 ?? string.Empty,
        };
        await AddJsonEntryAsync(zip, "rclone.json", rcloneInfo, cancellationToken);

        var status = new
        {
            pluginVersion = context.PluginVersion,
            hostVersion = context.HostVersion,
            runtimeStatus = GetRuntimeStatus(context),
            rcloneVersion = context.Probe?.Version ?? string.Empty,
            rcloneHash = context.Receipt?.ExecutableSha256 ?? string.Empty,
            mountStatus = context.MountRunning ? "running" : "stopped",
            mountPath = context.MountPath ?? string.Empty,
            cacheUsageBytes = context.CacheUsageBytes,
            lastRefresh = context.LastRefresh,
            sourceCount = context.SourceCount,
            itemCount = context.ItemCount,
            lastError = context.LastError ?? string.Empty,
        };
        await AddJsonEntryAsync(zip, "status.json", status, cancellationToken);
        await AddJsonEntryAsync(zip, "source-summary.json", context.SourceSummaries, cancellationToken);

        if (context.RecentLogs is not null)
            await AddLogEntryAsync(zip, "logs.txt", context.RecentLogs, cancellationToken);
    }

    private static string GetRuntimeStatus(DiagnosticsPackageContext context)
    {
        if (context.Probe is null || string.IsNullOrWhiteSpace(context.Probe.Version))
            return "not available";

        return "ok";
    }

    private static async Task AddJsonEntryAsync<T>(ZipArchive zip, string name, T value, CancellationToken cancellationToken)
    {
        var utf8 = JsonSerializer.SerializeToUtf8Bytes(value, ArchiveMediaDriveJson.Options);
        using var document = JsonDocument.Parse(utf8);
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new Utf8JsonWriter(stream);
        WriteRedacted(document.RootElement, writer, false);
        await writer.FlushAsync(cancellationToken);
    }

    private static async Task AddLogEntryAsync(ZipArchive zip, string name, IReadOnlyList<string> logs, CancellationToken cancellationToken)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        foreach (var line in logs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteLineAsync(SecretLogPattern.Replace(line, "$1=<redacted>"));
        }
        await writer.FlushAsync();
    }

    private static void WriteRedacted(JsonElement element, Utf8JsonWriter writer, bool isSecretValue)
    {
        if (isSecretValue)
        {
            writer.WriteStringValue("<redacted>");
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteRedacted(property.Value, writer, IsSecretProperty(property.Name));
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteRedacted(item, writer, false);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var longValue))
                    writer.WriteNumberValue(longValue);
                else if (element.TryGetDouble(out var doubleValue))
                    writer.WriteNumberValue(doubleValue);
                else
                    writer.WriteStringValue(element.GetRawText());
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
            default:
                writer.WriteStringValue(element.GetRawText());
                break;
        }
    }

    private static bool IsSecretProperty(string name)
    {
        return SecretPropertyPattern.IsMatch(name);
    }
}
