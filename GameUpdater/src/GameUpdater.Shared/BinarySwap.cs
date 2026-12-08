namespace GameUpdater.Shared;

/// <summary>
/// Replaces an executable file on disk with a new one, safely: the old binary is moved aside
/// first and restored if anything goes wrong, so the target is never left without a working
/// binary. Used by launcher self-update.
/// </summary>
public static class BinarySwap
{
    /// <summary>
    /// Replaces targetPath with newFilePath: target → target.old, new → target, delete backup.
    /// Retries while the OS still holds a lock on the file (e.g. the parent process just exited).
    /// Throws IOException/UnauthorizedAccessException when the swap is impossible; in that case
    /// the original binary is restored and newFilePath is deleted.
    /// </summary>
    public static void Swap(string targetPath, string newFilePath)
    {
        var backup = targetPath + ".old";

        // A freshly downloaded file has no execute bit — restore it before the swap (Unix only).
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(newFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        try
        {
            MoveWithRetry(targetPath, backup); // on Windows the lock may linger briefly after parent exit
            try
            {
                File.Move(newFilePath, targetPath);
            }
            catch
            {
                // Roll back so the old binary is never lost.
                try { File.Move(backup, targetPath, overwrite: true); } catch { /* keep the original error */ }
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeleteQuietly(newFilePath);
            throw new InvalidOperationException($"Cannot replace {targetPath}: {ex.Message}", ex);
        }

        DeleteQuietly(backup);
    }

    /// <summary>
    /// Deletes the leftover "&lt;target&gt;.old" backup from a previous swap, if any. Best effort: on
    /// Windows the file cannot be deleted while another process still runs from it (the updater
    /// child), so the caller may retry; failures are swallowed either way.
    /// </summary>
    public static void DeleteOldBackup(string targetPath) => DeleteQuietly(targetPath + ".old");

    private static void MoveWithRetry(string source, string destination)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(500); // wait for the OS to release the file lock
            }
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // best effort cleanup
        }
    }
}
