namespace NodePilot.Cli.Commands.Backup;

/// <summary>
/// Writes a file through a sibling temp file and swaps it in only after the write completed,
/// so a failed or cancelled write leaves an existing file at the target untouched.
/// </summary>
internal static class AtomicFile
{
    public static async Task WriteAsync(string path, Func<Stream, CancellationToken, Task> write, CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)!;
        var temp = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await write(stream, ct);
                await stream.FlushAsync(ct);
            }

            if (File.Exists(fullPath))
                File.Replace(temp, fullPath, null);
            else
                File.Move(temp, fullPath);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
