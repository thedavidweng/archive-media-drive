using System.Text.Json;
using ArchiveMediaDrive.Core;

namespace ArchiveMediaDrive.Jellyfin;

internal static class SourceConfigurationParser
{
    private static CachedParse? _cachedParse;

    public static IReadOnlyList<SourceDefinition> Parse(string sourcesJson)
    {
        var cached = Volatile.Read(ref _cachedParse);
        if (cached is not null && string.Equals(cached.Json, sourcesJson, StringComparison.Ordinal))
            return cached.Sources;

        var sources = ParseSources(sourcesJson);
        Volatile.Write(ref _cachedParse, new CachedParse(sourcesJson, sources));
        return sources;
    }

    private static IReadOnlyList<SourceDefinition> ParseSources(string sourcesJson)
    {
        if (string.IsNullOrWhiteSpace(sourcesJson))
            return Array.Empty<SourceDefinition>();

        try
        {
            using var doc = JsonDocument.Parse(sourcesJson);
            var sources = new List<SourceDefinition>();
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                sources.Add(new SourceDefinition
                {
                    Id = element.GetProperty("id").GetString()!,
                    Name = element.GetProperty("name").GetString()!,
                    Kind = (SourceKind)Enum.Parse(typeof(SourceKind), element.GetProperty("kind").GetString()!, true),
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

    private sealed class CachedParse
    {
        public CachedParse(string json, IReadOnlyList<SourceDefinition> sources)
        {
            Json = json;
            Sources = sources;
        }

        public string Json { get; }
        public IReadOnlyList<SourceDefinition> Sources { get; }
    }
}
