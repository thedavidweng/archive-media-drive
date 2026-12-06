using System.Globalization;
using System.Text.RegularExpressions;

namespace ArchiveMediaDrive.Core;

public static class ArchiveItemPresentation
{
    public const string ImageUrlPrefix = "https://archive.org/services/img/";
    public const int MaxDescriptionLength = 800;

    public static string? ThumbnailUrl(string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
            return null;
        return ImageUrlPrefix + Uri.EscapeDataString(identifier!.Trim());
    }

    public static string? DetailsUrl(string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
            return null;
        return "https://archive.org/details/" + Uri.EscapeDataString(identifier!.Trim());
    }

    public static string DownloadUrl(string identifier, string relativePath)
    {
        var path = string.Join("/",
            (relativePath ?? "").Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        var rootUrl = "https://archive.org/download/" + Uri.EscapeDataString(identifier.Trim());
        return string.IsNullOrEmpty(path) ? rootUrl : rootUrl + "/" + path;
    }

    public static string? ContainerFromFileName(string? fileName)
    {
        var ext = Path.GetExtension(fileName ?? "").TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "" => null,
            "m4v" => "mp4",
            "ogv" or "oga" => "ogg",
            "mpeg" => "mpg",
            _ => ext,
        };
    }

    public static string TruncateDescription(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        var text = Regex.Replace(value!.Trim(), @"\s+", " ");
        if (text.Length <= MaxDescriptionLength)
            return text;
        var cut = text.LastIndexOf(' ', MaxDescriptionLength);
        if (cut < MaxDescriptionLength / 2)
            cut = MaxDescriptionLength;
        return text.Substring(0, cut).TrimEnd() + "…";
    }

    public static long? ParseRuntimeTicks(string? runtime)
    {
        if (string.IsNullOrWhiteSpace(runtime))
            return null;
        var text = runtime!.Trim();

        var hm = Regex.Match(text, @"^(?:(\d+):)?(\d{1,2}):(\d{2})$");
        if (hm.Success)
        {
            var hours = hm.Groups[1].Success ? int.Parse(hm.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            var minutes = int.Parse(hm.Groups[2].Value, CultureInfo.InvariantCulture);
            var seconds = int.Parse(hm.Groups[3].Value, CultureInfo.InvariantCulture);
            return new TimeSpan(hours, minutes, seconds).Ticks;
        }

        var minutesOnly = Regex.Match(text, @"^(\d+(?:\.\d+)?)\s*(?:m|min|mins|minutes)?$", RegexOptions.IgnoreCase);
        if (minutesOnly.Success
            && double.TryParse(minutesOnly.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var mins)
            && mins > 0 && mins < 24 * 60)
        {
            return TimeSpan.FromMinutes(mins).Ticks;
        }

        return null;
    }

    public static int? ParseYearValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var match = Regex.Match(value!.Trim(), @"(?<![0-9])((?:18|19|20)\d{2})(?![0-9])");
        if (!match.Success)
            return null;
        var year = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        return year is >= 1800 and <= 2100 ? year : null;
    }

    public static IReadOnlyList<RawNode> SelectPreferredPlayable(IReadOnlyList<RawNode> playable, bool atItemRoot)
    {
        if (!atItemRoot || playable.Count <= 1)
            return playable;

        var videos = playable.Where(n => !IsAudioFile(n.Name)).ToList();
        var pool = videos.Count > 0 ? videos : playable;
        var best = pool
            .OrderByDescending(PlayableScore)
            .ThenByDescending(n => n.Size ?? 0)
            .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .First();
        return new[] { best };
    }

    public static int PlayableScore(RawNode node)
    {
        var ext = Path.GetExtension(node.Name).ToLowerInvariant();
        var score = ext switch
        {
            ".mp4" => 100,
            ".m4v" => 95,
            ".webm" => 80,
            ".mkv" => 70,
            ".mov" => 60,
            ".ogv" => 50,
            ".mpeg" or ".mpg" => 40,
            ".avi" => 30,
            ".m4a" or ".aac" => 20,
            ".flac" => 18,
            ".mp3" => 15,
            ".ogg" or ".oga" or ".opus" or ".weba" => 10,
            ".wav" => 8,
            _ => 1,
        };
        var format = node.Format ?? "";
        if (format.Equals("h.264", StringComparison.OrdinalIgnoreCase)
            || format.Equals("MPEG4", StringComparison.OrdinalIgnoreCase))
        {
            score += 5;
        }

        var lower = node.Name.ToLowerInvariant();
        if (lower.Contains("512kb", StringComparison.Ordinal)
            || lower.Contains("256kb", StringComparison.Ordinal)
            || lower.Contains("128kb", StringComparison.Ordinal)
            || lower.Contains("64kb", StringComparison.Ordinal)
            || lower.Contains("80kb", StringComparison.Ordinal)
            || lower.Contains("_lq", StringComparison.Ordinal))
        {
            score -= 40;
        }

        return score;
    }

    public static bool IsAudioFile(string filename)
    {
        var ext = Path.GetExtension(filename).ToLowerInvariant();
        return ext is ".mp3" or ".flac" or ".ogg" or ".oga" or ".wav" or ".m4a" or ".aac" or ".opus" or ".weba";
    }

    public static IReadOnlyList<ResolvedItem> FromIdentifiers(params string[] identifiers)
        => identifiers.Select(id => new ResolvedItem { Identifier = id }).ToArray();

    public static bool HasMultipleDistinctVideos(IReadOnlyList<RawNode> videos)
    {
        if (videos is null || videos.Count <= 1)
            return false;

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in videos)
            keys.Add(DerivativeBaseName(node.Name));
        return keys.Count > 1;
    }

    internal static string DerivativeBaseName(string filename)
    {
        var name = Path.GetFileNameWithoutExtension(filename ?? "") ?? "";
        while (true)
        {
            var stripped = Regex.Replace(
                name,
                @"(\.ia|_ia|_512kb|_256kb|_128kb|_64kb|_80kb|_3mb|_2mb|_1mb|_lq|_low|_hi|_hq|_orig|_original|_access|_512Kb)$",
                "",
                RegexOptions.IgnoreCase);
            if (stripped.Length == name.Length)
                return stripped.ToLowerInvariant();
            name = stripped;
        }
    }
}
