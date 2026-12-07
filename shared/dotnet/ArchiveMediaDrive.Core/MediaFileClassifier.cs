using System.Security.Cryptography;
using System.Text;

namespace ArchiveMediaDrive.Core;

internal static class MediaFileClassifier
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".ogv", ".avi", ".mpeg", ".mpg", ".mov", ".webm", ".wmv", ".flv", ".3gp", ".ts", ".m2ts", ".mts", ".vob", ".divx",
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".ogg", ".oga", ".wav", ".m4a", ".aac", ".opus", ".weba",
    };

    private static readonly HashSet<string> VideoFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "MPEG4", "512Kb MPEG4", "Matroska", "h.264", "h.264 HD", "h.264 IA", "AVI", "QuickTime", "WebM", "Ogg Video", "MPEG2", "MPEG1", "Windows Media", "Flash Video", "3GP", "Cinepack", "DivX",
    };

    private static readonly HashSet<string> AudioFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "MP3", "VBR MP3", "128Kbps MP3", "64Kbps MP3", "Flac", "24bit Flac", "Ogg Audio", "Ogg Vorbis", "Vorbis", "WAV", "AAC", "Apple Lossless Audio",
    };

    private static readonly HashSet<string> JunkFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "history", "thumbs", "__ia_thumb", "__macosx", "_thumbs", "derivatives",
    };

    public static bool IsJunkFolder(string name)
        => name.StartsWith(".", StringComparison.Ordinal)
            || name.EndsWith(".thumbs", StringComparison.OrdinalIgnoreCase)
            || JunkFolderNames.Contains(name.Trim());

    public static bool IsVideo(RawNode node)
    {
        var ext = Path.GetExtension(node.Name) ?? "";
        if (VideoExtensions.Contains(ext))
            return true;
        if (AudioExtensions.Contains(ext))
            return false;
        return !string.IsNullOrEmpty(node.Format) && VideoFormats.Contains(node.Format!);
    }

    public static bool IsAudio(RawNode node)
    {
        var ext = Path.GetExtension(node.Name) ?? "";
        if (AudioExtensions.Contains(ext))
            return true;
        if (VideoExtensions.Contains(ext))
            return false;
        return !string.IsNullOrEmpty(node.Format) && AudioFormats.Contains(node.Format!);
    }

    public static string GetMediaType(string filename)
        => AudioExtensions.Contains(Path.GetExtension(filename) ?? "") ? "Audio" : "Video";

    public static string ComputeStableId(string identifier, string relativePath)
    {
        var input = $"ia:{identifier}/{relativePath}";
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
        var chars = new char[64];
        const string digits = "0123456789abcdef";
        for (var i = 0; i < hash.Length; i++)
        {
            chars[i * 2] = digits[hash[i] >> 4];
            chars[i * 2 + 1] = digits[hash[i] & 0xF];
        }

        return new string(chars);
    }
}
