using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using GameUpdater.Shared;

namespace GameUpdater.Proxy;

/// <summary>
/// One-time launcher bridge (temporary crutch, removed from the manifest after migration).
///
/// Already-shipped launchers have no self-update code and cannot be changed remotely. This
/// program is shipped in place of the game executable (client_prototype.exe): the old launcher
/// downloads it like any other file and launches it instead of the game. The bridge then:
///   1) locates the installed launcher (parent process, or ../launcher next to the game folder),
///   2) reads its launcher.json for the server URL,
///   3) downloads the current launcher release from /launcher/&lt;rid&gt;/ and verifies SHA-256,
///   4) swaps it into place (BinarySwap: old binary is never lost) and starts it.
/// The new launcher removes the bridge on its first run (CrutchRemoval) and works normally.
/// </summary>
internal static class Program
{
    private const string AppVersion = "1.0.0";
    private const int BufferSize = 80 * 1024;

    private static async Task<int> Main()
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            return await RunAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            AnsiConsole.EndProgress();
            AnsiConsole.Warn("Cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            AnsiConsole.EndProgress();
            AnsiConsole.Error(ex.Message);
            return 1;
        }
    }

    private static async Task<int> RunAsync(CancellationToken ct)
    {
        AnsiConsole.Info($"Launcher bridge v{AppVersion}");

        var launcherPath = FindOldLauncher()
            ?? throw new FileNotFoundException(
                "Cannot locate the installed launcher (no parent process and no ../launcher next to the game folder). " +
                "Update the launcher manually.");

        var (serverUrl, gameFolderCfg) = ReadLauncherConfig(Path.Combine(Path.GetDirectoryName(launcherPath)!, "launcher.json"));
        if (string.IsNullOrEmpty(serverUrl))
            throw new FileNotFoundException($"No usable serverUrl in the launcher config next to {launcherPath}.");

        AnsiConsole.Info($"Installed launcher: {launcherPath}");

        // Current release from version.json (same source as launcher self-update).
        var json = await FetchTextAsync(serverUrl + "/version.json", ct).ConfigureAwait(false);
        using (var doc = JsonDocument.Parse(json))
        {
            if (!doc.RootElement.TryGetProperty("launcher", out var release) ||
                !release.TryGetProperty("sha256", out var shaProp))
                throw new InvalidOperationException(
                    "version.json has no launcher release — cannot update the installed launcher.");

            var expectedSha = shaProp.GetString() ?? string.Empty;
            var releaseVersion = release.TryGetProperty("version", out var v) ? (v.GetString() ?? "?") : "?";

            // Skip the download when the installed binary is already current.
            var actualSha = await HashCalculator.ComputeSha256Async(launcherPath, ct).ConfigureAwait(false);
            if (string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                AnsiConsole.Info("Launcher is already up to date.");
            }
            else
            {
                var rid = CurrentRid()
                    ?? throw new InvalidOperationException(
                        $"No launcher release for this platform ({RuntimeInformation.OSDescription}).");

                var url = $"{serverUrl.TrimEnd('/')}/launcher/{rid}/{Uri.EscapeDataString(Path.GetFileName(launcherPath))}";
                AnsiConsole.Info($"Updating launcher to v{releaseVersion}...");
                var tmpPath = launcherPath + ".new";
                try
                {
                    await DownloadAsync(url, tmpPath, releaseVersion, ct).ConfigureAwait(false);

                    var downloadedSha = await HashCalculator.ComputeSha256Async(tmpPath, ct).ConfigureAwait(false);
                    if (!string.Equals(downloadedSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(
                            $"SHA-256 mismatch for the launcher update (expected {expectedSha}, got {downloadedSha}).");

                    BinarySwap.Swap(launcherPath, tmpPath);
                }
                catch
                {
                    DeleteQuietly(tmpPath);
                    throw;
                }

                AnsiConsole.Ok($"Launcher updated to v{releaseVersion}.");
            }
        }

        // Hand over: the new launcher removes this bridge (CrutchRemoval) and continues normally.
        var psi = new ProcessStartInfo(launcherPath)
        {
            WorkingDirectory = ResolveOriginalWorkingDir(gameFolderCfg, Path.GetDirectoryName(launcherPath)!),
            UseShellExecute = false,
        };
        if (Process.Start(psi) is null)
            throw new InvalidOperationException("Failed to start the updated launcher.");

        AnsiConsole.Ok("Starting the updated launcher...");
        return 0;
    }

    /// <summary>
    /// The installed launcher: this process's parent (the old launcher started us), or — when the
    /// parent cannot be resolved — ../launcher(.exe) relative to CWD (standard zip layout).
    /// </summary>
    private static string? FindOldLauncher()
    {
        var parent = GetParentProcessPath();
        if (parent is not null && File.Exists(parent))
            return parent;

        var name = OperatingSystem.IsWindows() ? "launcher.exe" : "launcher";
        var candidate = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", name));
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>Full path of the process that started us (Windows); null when unavailable.</summary>
    private static string? GetParentProcessPath()
    {
        if (!OperatingSystem.IsWindows())
            return null; // fallback layout check is enough off-Windows

        try
        {
            using var current = Process.GetCurrentProcess();
            var info = new ProcessBasicInformation();
            const int ProcessBasicInformationClass = 0;
            if (NtQueryInformationProcess(
                    current.Handle, ProcessBasicInformationClass, ref info,
                    (uint)Marshal.SizeOf<ProcessBasicInformation>(), out _) != 0)
                return null;

            var parentId = (int)info.InheritedFromUniqueProcessId;
            if (parentId <= 0)
                return null;

            const uint ProcessQueryLimitedInformation = 0x1000;
            var handle = OpenProcess(ProcessQueryLimitedInformation, false, parentId);
            if (handle == IntPtr.Zero)
                return null;

            try
            {
                var buffer = new StringBuilder(4096);
                var size = (uint)buffer.Capacity;
                return QueryFullProcessImageNameW(handle, 0, buffer, ref size) > 0 ? buffer.ToString() : null;
            }
            finally
            {
                CloseHandle(handle);
            }
        }
        catch
        {
            return null; // any failure → caller falls back to the standard layout
        }
    }

    /// <summary>serverUrl + gameFolder from launcher.json (JsonDocument — trim-safe, no reflection).</summary>
    private static (string? ServerUrl, string? GameFolder) ReadLauncherConfig(string configPath)
    {
        try
        {
            if (!File.Exists(configPath))
                return (null, null);
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
            var root = doc.RootElement;
            var serverUrl = root.TryGetProperty("serverUrl", out var url) ? url.GetString() : null;
            var gameFolder = root.TryGetProperty("gameFolder", out var gf) ? gf.GetString() : null;
            return (serverUrl, gameFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// The working directory the old launcher ran with. A relative gameFolder was resolved against it,
    /// and our CWD is exactly that resolved folder — so we strip the config's path segments from it.
    /// Rooted/~ paths do not depend on CWD; then the launcher's own directory is fine.
    /// </summary>
    private static string ResolveOriginalWorkingDir(string? gameFolderCfg, string fallback)
    {
        if (string.IsNullOrEmpty(gameFolderCfg) || Path.IsPathRooted(gameFolderCfg) ||
            gameFolderCfg.StartsWith("~", StringComparison.Ordinal))
            return fallback;

        var cwd = Directory.GetCurrentDirectory();
        foreach (var segment in gameFolderCfg.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
                continue;
            cwd = Path.GetDirectoryName(cwd) ?? cwd;
        }

        return cwd;
    }

    private static string? CurrentRid()
    {
        if (OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64)
            return "win-x64";
        if (OperatingSystem.IsMacOS() && RuntimeInformation.OSArchitecture == Architecture.Arm64)
            return "osx-arm64";
        return null;
    }

    private static async Task<string> FetchTextAsync(string url, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            return await http.GetStringAsync(url, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            throw new InvalidOperationException($"Cannot reach the update server ({url}): {FirstLine(ex.Message)}", ex);
        }
    }

    private static async Task DownloadAsync(string url, string tmpPath, string versionLabel, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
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

    private static string FirstLine(string text)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
                return trimmed;
        }

        return "unknown error";
    }

    // ------------------------------------------------------ Windows P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle, int processInformationClass, ref ProcessBasicInformation processInformation,
        uint processInformationLength, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint processAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryFullProcessImageNameW(
        IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
