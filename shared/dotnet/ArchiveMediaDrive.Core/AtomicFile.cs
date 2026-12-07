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
