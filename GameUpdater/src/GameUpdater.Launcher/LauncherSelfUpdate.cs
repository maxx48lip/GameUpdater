using System.Diagnostics;
using System.Runtime.InteropServices;
using GameUpdater.Shared;
using GameUpdater.Shared.Models;

namespace GameUpdater.Launcher;

/// <summary>
/// Launcher self-update. When version.json advertises a newer launcher release, the running
/// launcher downloads it (SHA-256 verified), spawns itself in --self-update mode and exits.
/// The child waits for this process to exit (on Windows the exe is locked while it runs),
/// swaps the binary in place with rollback, and relaunches the new version with the original
/// arguments — from there on the new launcher works its normal flow.
/// </summary>
public static class LauncherSelfUpdate
{
    /// <summary>Internal mode flag: `--self-update &lt;newExePath&gt; &lt;parentPid&gt; -- [userArgs...]`.</summary>
    public const string ApplyFlag = "--self-update";

    private const int BufferSize = 80 * 1024;
    private static readonly TimeSpan ParentExitTimeout = TimeSpan.FromSeconds(60);

    /// <summary>True when the server advertises a launcher release newer than the running one.</summary>
    public static bool IsNewer(string currentVersion, LauncherRelease? release) =>
        release is not null
        && Version.TryParse(currentVersion, out var current)
        && Version.TryParse(release.Version, out var remote)
        && remote > current;

    /// <summary>
    /// Path of the running launcher binary when self-update is possible: a published single-file
    /// executable on a supported RID. Null for `dotnet app.dll` runs or unsupported platforms.
    /// </summary>
    public static string? GetSelfUpdateExePath()
    {
        var exe = Environment.ProcessPath;
        if (exe is null)
            return null;

        // Running through the dotnet host: replacing that binary would break the runtime itself.
        if (string.Equals(Path.GetFileName(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
            return null;

        return CurrentRid() is null ? null : exe;
    }

    /// <summary>Server-side RID folder for this platform: launcher/&lt;rid&gt;/&lt;exeName&gt;.</summary>
    public static string? CurrentRid()
    {
        if (OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64)
            return "win-x64";
        if (OperatingSystem.IsMacOS() && RuntimeInformation.OSArchitecture == Architecture.Arm64)
            return "osx-arm64";
        return null;
    }

    /// <summary>
    /// Downloads the new launcher, verifies its SHA-256 and spawns the child that performs the
    /// swap + relaunch. Returns true when the handoff succeeded (the caller must exit now);
    /// throws on any failure — the old binary is left untouched in all cases.
    /// </summary>
    public static async Task<bool> UpdateAndRelaunchAsync(
        HttpClient http, string serverUrl, string exePath, LauncherRelease release,
        IReadOnlyList<string> userArgs, CancellationToken ct)
    {
        var rid = CurrentRid()!; // the caller checked via GetSelfUpdateExePath
        var url = $"{serverUrl.TrimEnd('/')}/launcher/{rid}/{Uri.EscapeDataString(Path.GetFileName(exePath))}";

        AnsiConsole.Info($"Launcher update available: v{release.Version}. Downloading...");
        var tmpPath = exePath + ".new";
        try
        {
            await DownloadAsync(http, url, tmpPath, release.Version, ct).ConfigureAwait(false);

            var actualHash = await HashCalculator.ComputeSha256Async(tmpPath, ct).ConfigureAwait(false);
            if (!string.Equals(actualHash, release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"SHA-256 mismatch for the launcher update (expected {release.Sha256}, got {actualHash}).");

            var psi = new ProcessStartInfo(exePath) { UseShellExecute = false };
            psi.ArgumentList.Add(ApplyFlag);
            psi.ArgumentList.Add(tmpPath);
            psi.ArgumentList.Add(Process.GetCurrentProcess().Id.ToString());
            psi.ArgumentList.Add("--");
            foreach (var arg in userArgs)
                psi.ArgumentList.Add(arg);

            if (Process.Start(psi) is null)
                throw new InvalidOperationException("Failed to start the updater process.");

            AnsiConsole.Ok($"New launcher downloaded. Restarting with v{release.Version}...");
            return true; // the child takes over from here — this process must exit now
        }
        catch
        {
            DeleteQuietly(tmpPath);
            throw;
        }
    }

    /// <summary>
    /// Child side (--self-update mode): waits for the parent to exit, swaps the binary in place
    /// (with rollback) and launches the new launcher with the original user arguments.
    /// </summary>
    public static async Task<int> ApplyAsync(string[] args, CancellationToken ct)
    {
        // Expected: <newExePath> <parentPid> [-- userArgs...]
        if (args.Length < 2 || !int.TryParse(args[1], out var parentPid))
            throw new UsageException($"{ApplyFlag} expects: &lt;newExePath&gt; &lt;parentPid&gt; [-- userArgs...]");

        var tmpPath = args[0];
        if (!File.Exists(tmpPath))
            throw new FileNotFoundException($"New launcher binary not found: {tmpPath}");

        var separator = Array.IndexOf(args, "--", 2);
        var userArgs = separator >= 0 ? args[(separator + 1)..] : Array.Empty<string>();

        var exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot determine the path of the running executable.");

        await WaitForExitAsync(parentPid, ct).ConfigureAwait(false);
        SwapExecutable(exePath, tmpPath);

        var psi = new ProcessStartInfo(exePath) { UseShellExecute = false };
        foreach (var arg in userArgs)
            psi.ArgumentList.Add(arg);
        if (Process.Start(psi) is null)
            throw new InvalidOperationException("Failed to start the new launcher.");

        return 0; // the new launcher owns the console from here on
    }

    private static async Task DownloadAsync(
        HttpClient http, string url, string tmpPath, string versionLabel, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} while downloading the launcher update.");

        var totalBytes = response.Content.Headers.ContentLength ?? 0;
        long done = 0;
        await using var network = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fileStream = File.Create(tmpPath);
        var buffer = new byte[BufferSize];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = await network.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
                break;

            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            done += read;
            if (totalBytes > 0)
                AnsiConsole.Progress((int)(done * 100 / totalBytes), $"launcher v{versionLabel} | {ByteFormat.Format(done)}");
        }

        if (totalBytes > 0)
            AnsiConsole.EndProgress();
    }

    private static async Task WaitForExitAsync(int pid, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + ParentExitTimeout;
        while (true)
        {
            try
            {
                using var parent = Process.GetProcessById(pid);
                if (parent.HasExited)
                    return;
            }
            catch (ArgumentException)
            {
                return; // the process is gone
            }

            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Parent process {pid} did not exit within {ParentExitTimeout.TotalSeconds:0}s.");
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    private static void SwapExecutable(string exePath, string tmpPath)
    {
        try
        {
            BinarySwap.Swap(exePath, tmpPath);
        }
        catch (InvalidOperationException ex)
        {
            // BinarySwap.Swap already reports "Cannot replace <path>: <reason>".
            throw new InvalidOperationException(
                ex.Message + " Run the launcher from a writable location, or update it manually.", ex);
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
