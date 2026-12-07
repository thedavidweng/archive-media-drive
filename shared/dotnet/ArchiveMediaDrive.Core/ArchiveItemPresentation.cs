using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ArchiveMediaDrive.Core;

public static class ArchiveItemPresentation
{
    public const string ImageUrlPrefix = "https://archive.org/services/img/";
    public const int MaxDescriptionLength = 800;

    private static readonly Regex RuntimeHmsRegex = new(@"^(?:(\d+):)?(\d{1,2}):(\d{2})$", RegexOptions.Compiled);
    private static readonly Regex RuntimeMinutesRegex = new(@"^(\d+(?:\.\d+)?)\s*(?:m|min|mins|minutes)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex YearRegex = new(@"(?<![0-9])((?:18|19|20)\d{2})(?![0-9])", RegexOptions.Compiled);

    private static readonly string[] DerivativeSuffixes =
    {
        ".ia", "_ia", "_512kb", "_256kb", "_128kb", "_64kb", "_80kb", "_3mb", "_2mb", "_1mb",
        "_lq", "_low", "_hi", "_hq", "_orig", "_original", "_access", "_512Kb",
    };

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

        var sb = new StringBuilder(MaxDescriptionLength + 1);
        var inSpace = false;
        var trimmed = value!.Trim();
        foreach (var c in trimmed)
        {
            if (char.IsWhiteSpace(c))
            {
                if (inSpace)
                    continue;
                inSpace = true;
                sb.Append(' ');
            }
            else
            {
                inSpace = false;
                sb.Append(c);
            }

            if (sb.Length > MaxDescriptionLength)
                break;
        }

        var text = sb.ToString();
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

        var hm = RuntimeHmsRegex.Match(text);
        if (hm.Success)
        {
            var hours = hm.Groups[1].Success ? int.Parse(hm.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            var minutes = int.Parse(hm.Groups[2].Value, CultureInfo.InvariantCulture);
            var seconds = int.Parse(hm.Groups[3].Value, CultureInfo.InvariantCulture);
            return new TimeSpan(hours, minutes, seconds).Ticks;
        }

        var minutesOnly = RuntimeMinutesRegex.Match(text);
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
        var match = YearRegex.Match(value!.Trim());
        if (!match.Success)
            return null;
        var year = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        return year is >= 1800 and <= 2100 ? year : null;
    }

    public static IReadOnlyList<RawNode> SelectPreferredPlayable(IReadOnlyList<RawNode> playable, bool atItemRoot)
    {
        if (!atItemRoot || playable.Count <= 1)
            return playable;

        RawNode? bestVideo = null;
        RawNode? bestAudio = null;
        var bestVideoScore = int.MinValue;
        var bestAudioScore = int.MinValue;

        foreach (var node in playable)
        {
            var score = PlayableScore(node);
            if (!IsAudioFile(node.Name))
            {
                if (IsBetter(node, score, bestVideo, bestVideoScore))
                {
                    bestVideo = node;
                    bestVideoScore = score;
                }
            }
            else if (IsBetter(node, score, bestAudio, bestAudioScore))
            {
                bestAudio = node;
                bestAudioScore = score;
            }
        }

        var best = bestVideo ?? bestAudio!;
        return new[] { best };
    }

    private static bool IsBetter(RawNode node, int score, RawNode? best, int bestScore)
    {
        if (best is null)
            return true;
        if (score != bestScore)
            return score > bestScore;
        var size = node.Size ?? 0;
        var bestSize = best.Size ?? 0;
        if (size != bestSize)
            return size > bestSize;
        return string.Compare(node.Name, best.Name, StringComparison.OrdinalIgnoreCase) < 0;
    }

    public static int PlayableScore(RawNode node)
    {
        var ext = Path.GetExtension(node.Name);
        var score = ExtScore(ext);
        var format = node.Format ?? "";
        if (format.Equals("h.264", StringComparison.OrdinalIgnoreCase)
            || format.Equals("MPEG4", StringComparison.OrdinalIgnoreCase))
        {
            score += 5;
        }

        var name = node.Name;
        if (ContainsOrdinalIgnoreCase(name, "512kb")
            || ContainsOrdinalIgnoreCase(name, "256kb")
            || ContainsOrdinalIgnoreCase(name, "128kb")
            || ContainsOrdinalIgnoreCase(name, "64kb")
            || ContainsOrdinalIgnoreCase(name, "80kb")
            || ContainsOrdinalIgnoreCase(name, "_lq"))
        {
            score -= 40;
        }

        return score;
    }

    private static int ExtScore(string ext)
    {
        if (ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase)) return 100;
        if (ext.Equals(".m4v", StringComparison.OrdinalIgnoreCase)) return 95;
        if (ext.Equals(".webm", StringComparison.OrdinalIgnoreCase)) return 80;
        if (ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase)) return 70;
        if (ext.Equals(".mov", StringComparison.OrdinalIgnoreCase)) return 60;
        if (ext.Equals(".ogv", StringComparison.OrdinalIgnoreCase)) return 50;
        if (ext.Equals(".mpeg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mpg", StringComparison.OrdinalIgnoreCase)) return 40;
        if (ext.Equals(".avi", StringComparison.OrdinalIgnoreCase)) return 30;
        if (ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase) || ext.Equals(".aac", StringComparison.OrdinalIgnoreCase)) return 20;
        if (ext.Equals(".flac", StringComparison.OrdinalIgnoreCase)) return 18;
        if (ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)) return 15;
        if (ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".oga", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".opus", StringComparison.OrdinalIgnoreCase) || ext.Equals(".weba", StringComparison.OrdinalIgnoreCase)) return 10;
        if (ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)) return 8;
        return 1;
    }

    private static bool ContainsOrdinalIgnoreCase(string text, string pattern)
        => text.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0;

    public static bool IsAudioFile(string filename)
    {
        var ext = Path.GetExtension(filename);
        return ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".flac", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".oga", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".aac", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".opus", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".weba", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<ResolvedItem> FromIdentifiers(params string[] identifiers)
        => identifiers.Select(id => new ResolvedItem { Identifier = id }).ToArray();

    public static bool HasMultipleDistinctVideos(IReadOnlyList<RawNode> videos)
    {
        if (videos is null || videos.Count <= 1)
            return false;

        string? first = null;
        foreach (var node in videos)
        {
            var key = DerivativeBaseName(node.Name);
            if (first is null)
            {
                first = key;
            }
            else if (!string.Equals(key, first, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static string DerivativeBaseName(string filename)
    {
        var name = Path.GetFileNameWithoutExtension(filename ?? "") ?? "";
        while (true)
        {
            var stripped = StripSuffix(name);
            if (stripped.Length == name.Length)
                return stripped.ToLowerInvariant();
            name = stripped;
        }
    }

    private static string StripSuffix(string name)
    {
        foreach (var suffix in DerivativeSuffixes)
        {
            if (name.Length >= suffix.Length && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return name.Substring(0, name.Length - suffix.Length);
        }

        return name;
    }
}
