using System.Text;

namespace ArchiveMediaDrive.Core;

internal static class AtomicFile
{
    public static void ReplaceWithBackup(string candidatePath, string targetPath, string backupPath)
    {
        if (File.Exists(targetPath))
        {
            TryDelete(backupPath);
            File.Replace(candidatePath, targetPath, backupPath);
        }
        else
        {
            File.Move(candidatePath, targetPath);
        }
    }

    public static void Replace(string candidatePath, string targetPath)
    {
        if (File.Exists(targetPath))
            File.Replace(candidatePath, targetPath, null);
        else
            File.Move(candidatePath, targetPath);
    }

    public static string SanitizeFileName(string name, string fallback)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.')
                sb.Append(c);
            else
                sb.Append('-');
        }

        var result = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(result) ? fallback : result;
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }
}
