using System.Text.RegularExpressions;

namespace ArchiveMediaDrive.Core;

public static class ArchiveItemPresentation
{
    public static int? ParseYearValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var match = Regex.Match(value!.Trim(), @"(?<![0-9])((?:18|19|20)\d{2})(?![0-9])");
        if (!match.Success)
            return null;
        var year = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return year is >= 1800 and <= 2100 ? year : null;
    }

    public static IReadOnlyList<ResolvedItem> FromIdentifiers(params string[] identifiers)
        => identifiers.Select(id => new ResolvedItem { Identifier = id }).ToArray();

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
}
