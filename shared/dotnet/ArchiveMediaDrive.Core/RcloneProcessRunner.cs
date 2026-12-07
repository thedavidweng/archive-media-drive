using System.Diagnostics;

namespace ArchiveMediaDrive.Core;

internal static class RcloneProcessRunner
{
    public static async Task<(string Stdout, string Stderr, int ExitCode)> RunAsync(
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken)
    {
        using var proc = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true,
        };

        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        proc.Exited += (s, e) => exited.TrySetResult(true);

        if (!proc.Start())
            throw new RcloneProcessException($"failed to start process: {startInfo.FileName}");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        using (cancellationToken.Register(() =>
        {
            try { proc.Kill(); } catch { }
            exited.TrySetCanceled(cancellationToken);
        }))
        {
            await exited.Task;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return (stdout, stderr, proc.ExitCode);
    }
}
