using GameUpdater.Shared;

namespace GameUpdater.Launcher;

/// <summary>
/// Removes the one-time launcher bridge. During migration the manifest ships the real game under
/// a staging directory (real_game/) while client_prototype.exe at the root is the bridge program:
/// the old launcher downloads both and starts the bridge, which updates this launcher and hands
/// over. Before any game start we move the staged files into place (overwriting the bridge) and
/// delete the staging directory — from then on the flow is normal. The presence of real_game/
/// is the marker; a failed removal simply retries on the next run.
/// </summary>
public static class CrutchRemoval
{
    public const string StagingDirName = "real_game";

    /// <summary>
    /// Moves gameFolder/real_game/* into gameFolder (overwriting the bridge executable) and deletes
    /// the staging directory. Returns true when something was removed; false when there is nothing to do.
    /// Throws on failure — the caller must not start the game in that case (it would restart the bridge).
    /// </summary>
    public static bool TryRemove(string gameFolder)
    {
        var staging = Path.Combine(gameFolder, StagingDirName);
        if (!Directory.Exists(staging))
            return false;

        foreach (var entry in Directory.EnumerateFileSystemEntries(staging))
        {
            var name = Path.GetFileName(entry);
            var destination = Path.Combine(gameFolder, name);

            if (Directory.Exists(entry))
            {
                // A directory can only be moved onto a non-existing target.
                if (Directory.Exists(destination))
                    Directory.Delete(destination, recursive: true);
                MoveWithRetry(entry, destination);
            }
            else
            {
                // The bridge executable is still "running" for a few milliseconds after the handover —
                // retry while Windows releases the lock.
                MoveFileWithRetry(entry, destination);
            }
        }

        Directory.Delete(staging);
        AnsiConsole.Ok($"Bridge removed: {StagingDirName}/ moved into place.");
        return true;
    }

    private static void MoveFileWithRetry(string source, string destination)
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

    private static void MoveWithRetry(string source, string destination)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(500);
            }
        }
    }
}
