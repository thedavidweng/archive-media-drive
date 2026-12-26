using System.Reflection;
using System.Text.Json;

namespace ArchiveMediaDrive.Core;

public static class RcloneManifestLoader
{
    private const string ManifestResourceName = "ArchiveMediaDrive.Core.runtime.rclone.manifest.json";
    private const string LicenseResourceName = "ArchiveMediaDrive.Core.LICENSE";
    private const string ManifestRelativePath = "runtime/rclone/manifest.json";
    private const string LicenseRelativePath = "LICENSE";

    public static RcloneManifest Load(string path)
    {
        using var stream = File.OpenRead(path);
        return LoadFromStream(stream, $"invalid rclone manifest: {path}");
    }

    public static RcloneManifest LoadFromPluginData(string pluginDataDirectory)
    {
        var manifestPath = Path.Combine(pluginDataDirectory, ManifestRelativePath);
        if (File.Exists(manifestPath))
        {
            try
            {
                return Load(manifestPath);
            }
            catch (RcloneRuntimeException)
            {
            }
        }

        ExtractToPluginData(pluginDataDirectory);
        return Load(manifestPath);
    }

    private static RcloneManifest LoadFromStream(Stream stream, string invalidMessage)
    {
        RcloneManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<RcloneManifest>(stream, ArchiveMediaDriveJson.Options);
        }
        catch (JsonException ex)
        {
            throw new RcloneRuntimeException(invalidMessage, ex);
        }

        if (manifest is null)
            throw new RcloneRuntimeException(invalidMessage);

        manifest.Validate();
        return manifest;
    }

    private static void ExtractToPluginData(string pluginDataDirectory)
    {
        var manifestPath = Path.Combine(pluginDataDirectory, ManifestRelativePath);
        var licensePath = Path.Combine(pluginDataDirectory, LicenseRelativePath);
        var manifestDirectory = Path.GetDirectoryName(manifestPath)!;
        Directory.CreateDirectory(manifestDirectory);

        var assembly = typeof(RcloneManifestLoader).GetTypeInfo().Assembly;
        var tempManifest = Path.Combine(manifestDirectory, $"manifest.json.new-{Guid.NewGuid():N}");
        var tempLicense = Path.Combine(manifestDirectory, $"LICENSE.new-{Guid.NewGuid():N}");

        try
        {
            CopyResourceToFile(assembly, ManifestResourceName, tempManifest, "embedded rclone manifest is missing");
            using (var manifestStream = File.OpenRead(tempManifest))
                LoadFromStream(manifestStream, "embedded rclone manifest is invalid");

            CopyResourceToFile(assembly, LicenseResourceName, tempLicense, "embedded license is missing");

            ReplaceOrMove(tempManifest, manifestPath);
            ReplaceOrMove(tempLicense, licensePath);
        }
        finally
        {
            TryDelete(tempManifest);
            TryDelete(tempLicense);
        }
    }

    private static void CopyResourceToFile(Assembly assembly, string resourceName, string destination, string missingMessage)
    {
        using var source = assembly.GetManifestResourceStream(resourceName)
            ?? throw new RcloneRuntimeException(missingMessage);
        using var output = File.Create(destination);
        source.CopyTo(output);
    }

    private static void ReplaceOrMove(string source, string destination)
    {
        if (File.Exists(destination))
        {
            var backup = destination + ".previous";
            TryDelete(backup);
            File.Replace(source, destination, backup);
        }
        else
        {
            File.Move(source, destination);
        }
    }

    private static void TryDelete(string path)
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
