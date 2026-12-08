using System.ComponentModel;
using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using GameUpdater.Shared;
using GameUpdater.Shared.Models;

namespace GameUpdater.Launcher;

internal static class Program
{
    private const string AppVersion = "1.0.6";

    /// <summary>Mutable state shared between Main and RunAsync (async methods cannot use ref parameters).</summary>
    private sealed class RunContext
    {
        public string? GameFolder;
    }

    private static async Task<int> Main(string[] args)
    {
        // Consistent output regardless of host locale (decimal point, etc.).
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

        // Window title: "<exe name> <version>", e.g. "launcher.exe 1.0.5".
        var exeName = Environment.ProcessPath is null ? "launcher" : Path.GetFileName(Environment.ProcessPath);
        if (string.Equals(exeName, "dotnet", StringComparison.OrdinalIgnoreCase))
            exeName = "launcher";
        Console.Title = $"{exeName} {AppVersion}";

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true; // let in-flight work observe the token and clean up .tmp files
            cts.Cancel();
        };

        var context = new RunContext();
        try
        {
            // Internal self-update mode: swap the binary and relaunch (see LauncherSelfUpdate).
            if (args.Length > 0 && args[0] == LauncherSelfUpdate.ApplyFlag)
                return await LauncherSelfUpdate.ApplyAsync(args[1..], cts.Token).ConfigureAwait(false);

            return await RunAsync(args, cts.Token, context).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            AnsiConsole.EndProgress();
            CleanupTmpFiles(context.GameFolder);
            AnsiConsole.Warn("Cancelled.");
            return 130;
        }
        catch (UsageException ex)
        {
            AnsiConsole.Error(ex.Message);
            Console.WriteLine();
            CliOptions.PrintUsage();
            return 2;
        }
        catch (Exception ex)
        {
            AnsiConsole.EndProgress();
            AnsiConsole.Error(ex.Message);
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args, CancellationToken ct, RunContext context)
    {
        var options = CliOptions.Parse(args);
        if (options.NoColor)
            AnsiConsole.DisableColor();

        if (options.ShowHelp)
        {
            CliOptions.PrintUsage();
            return 0;
        }

        AnsiConsole.Info($"Launcher v{AppVersion}");

        // Remove a leftover backup from a previous self-update. The updater child cannot delete it
        // on Windows while it still runs from the old image, so we do it here; retry briefly in
        // case that child has not exited yet.
        var selfExe = LauncherSelfUpdate.GetSelfUpdateExePath();
        if (selfExe is not null)
        {
            for (var attempt = 0; attempt < 5 && File.Exists(selfExe + ".old"); attempt++)
            {
                BinarySwap.DeleteOldBackup(selfExe);
                if (attempt < 4)
                    await Task.Delay(200, ct);
            }
        }

        // ------------------------------------------------- config
        var configPath = options.ConfigPath ?? Path.Combine(AppContext.BaseDirectory, "launcher.json");
        if (!File.Exists(configPath))
        {
            throw new FileNotFoundException(
                $"Config file not found: {configPath} (pass --config <file> or create launcher.json next to the executable).");
        }

        var config = LauncherConfig.Load(configPath);
        var gameFolder = config.ResolvedGameFolder;
        context.GameFolder = gameFolder;
        Directory.CreateDirectory(gameFolder); // fresh install: the folder may not exist yet

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        // Refresh launcher.json from the server when the local copy lacks fields this version knows about.
        // Runs on every start (cheap: a local parse; network only when incomplete). A user-supplied
        // --config file is never touched.
        if (options.ConfigPath is null && !LauncherConfig.HasAllKnownFields(configPath))
        {
            var url = config.ServerUrl + "/launcher.json";
            try
            {
                var freshJson = await http.GetStringAsync(url, ct).ConfigureAwait(false);
                var tmpPath = configPath + ".new";
                File.WriteAllText(tmpPath, freshJson);
                try
                {
                    // Full validation before touching the working local file.
                    config = LauncherConfig.Load(tmpPath);
                    File.Move(tmpPath, configPath, overwrite: true);
                    gameFolder = config.ResolvedGameFolder;
                    context.GameFolder = gameFolder;
                    Directory.CreateDirectory(gameFolder);
                    AnsiConsole.Ok("launcher.json updated from the server.");
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    try { File.Delete(tmpPath); } catch { /* best effort */ }
                    AnsiConsole.Warn($"Remote launcher.json is invalid — keeping the local copy ({ex.Message}).");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // Ctrl+C — propagate
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                AnsiConsole.Warn($"Cannot download launcher.json from {url} — continuing with the local copy.");
            }
        }

        // ------------------------------------------------- local version
        var localVersion = UpdateChecker.ReadLocalVersion(gameFolder);
        AnsiConsole.Info(localVersion is null ? "Local version: none" : $"Local version: {localVersion}");

        // ------------------------------------------------- remote version
        var versionInfo = await FetchJsonAsync<VersionInfo>(http, config.ServerUrl + "/version.json", ct)
            .ConfigureAwait(false);
        AnsiConsole.Info($"Remote version: {versionInfo.Version}");

        // Self-update the launcher itself when a newer release is published on the server.
        if (LauncherSelfUpdate.IsNewer(AppVersion, versionInfo.Launcher))
        {
            var exePath = LauncherSelfUpdate.GetSelfUpdateExePath();
            if (exePath is null)
                throw new InvalidOperationException(
                    $"A newer launcher v{versionInfo.Launcher!.Version} is available, but self-update is " +
                    "unavailable in this run mode. Download the new launcher manually.");

            var relaunched = await LauncherSelfUpdate.UpdateAndRelaunchAsync(
                    http, config.ServerUrl, exePath, versionInfo.Launcher!, args, ct)
                .ConfigureAwait(false);
            if (relaunched)
                return 0; // the child swaps the binary and relaunches — this process exits now
        }

        if (IsLauncherTooOld(AppVersion, versionInfo.MinLauncherVersion))
        {
            throw new InvalidOperationException(
                $"Launcher v{AppVersion} is older than the required v{versionInfo.MinLauncherVersion}. Update the launcher.");
        }

        // ------------------------------------------------- versions match → launch
        if (UpdateChecker.IsUpToDate(localVersion, versionInfo.Version))
        {
            AnsiConsole.Info("Versions match — no update needed.");
            return LaunchGame(config, gameFolder, options.NoLaunch, ct);
        }

        AnsiConsole.Info("Update required.");

        // ------------------------------------------------- manifest + diff
        AnsiConsole.Info("Fetching manifest...");
        var manifest = await FetchJsonAsync<Manifest>(http, config.ServerUrl + "/manifest.json", ct)
            .ConfigureAwait(false);

        if (!string.Equals(manifest.Version, versionInfo.Version, StringComparison.Ordinal))
        {
            AnsiConsole.Warn(
                $"Manifest version {manifest.Version} != version.json {versionInfo.Version}; using the manifest as-is.");
        }

        var plan = await UpdateChecker.ComputeDiffAsync(manifest, gameFolder, config.ExcludeFromDelete, ct)
            .ConfigureAwait(false);
        AnsiConsole.Info(
            $"{plan.ToDownload.Count} files to download ({ByteFormat.Format(plan.TotalBytesToDownload)}), " +
            $"{plan.ToDelete.Count} files to delete");

        // ------------------------------------------------- download
        if (plan.ToDownload.Count > 0)
        {
            var downloader = new FileDownloader(http, config.ServerUrl);
            var stats = await downloader.DownloadAllAsync(plan.ToDownload, gameFolder, ct).ConfigureAwait(false);
            AnsiConsole.EndProgress();
            AnsiConsole.Ok($"Download complete in {stats.Elapsed.TotalSeconds:F1}s");
        }

        // ------------------------------------------------- delete obsolete files
        if (plan.ToDelete.Count > 0)
        {
            var deleted = 0;
            foreach (var rel in plan.ToDelete)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    File.Delete(Path.Combine(gameFolder, rel.Replace('/', Path.DirectorySeparatorChar)));
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AnsiConsole.Warn($"Cannot delete {rel}: {ex.Message}");
                }
            }

            AnsiConsole.Ok($"Deleted {deleted} obsolete files.");
        }

        // ------------------------------------------------- local version + launch
        UpdateChecker.WriteLocalVersion(gameFolder, versionInfo.Version);
        AnsiConsole.Ok($"Local version updated to {versionInfo.Version}");

        return LaunchGame(config, gameFolder, options.NoLaunch, ct);
    }

    private static int LaunchGame(LauncherConfig config, string gameFolder, bool noLaunch, CancellationToken ct)
    {
        if (noLaunch)
        {
            AnsiConsole.Info("--no-launch: skipping game start.");
            return 0;
        }

        // Server availability is checked by the client itself (it reads servers.json).
        var processName = Path.GetFileNameWithoutExtension(Path.GetFileName(config.Executable));
        if (config.CheckGameLaunch && GameLauncher.IsRunning(processName))
        {
            AnsiConsole.Info("The game is already running — not starting another instance.");
            return 0;
        }

        AnsiConsole.Info("Launching game...");
        try
        {
            var process = GameLauncher.Start(gameFolder, config.Executable);
            if (!config.CloseLauncherWindowAfterGameLaunch)
            {
                // Keep the window open while the game runs; Ctrl+C still exits.
                while (!process.WaitForExit(500))
                    ct.ThrowIfCancellationRequested();
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or InvalidOperationException or Win32Exception)
        {
            throw new InvalidOperationException($"Cannot launch the game: {ex.Message}", ex);
        }

        return 0;
    }

    /// <summary>GETs a JSON document with a "Retry? [Y/n]" prompt when the server is unreachable.</summary>
    private static async Task<T> FetchJsonAsync<T>(HttpClient http, string url, CancellationToken ct) where T : class
    {
        while (true)
        {
            try
            {
                var json = await http.GetStringAsync(url, ct).ConfigureAwait(false);
                try
                {
                    // T is always a type registered in LauncherJsonContext (VersionInfo / Manifest).
                    var typeInfo = LauncherJsonContext.Default.GetTypeInfo(typeof(T))
                        ?? throw new InvalidOperationException($"Type {typeof(T).Name} is not registered in LauncherJsonContext.");
                    return (T)(JsonSerializer.Deserialize(json, typeInfo)
                        ?? throw new InvalidOperationException($"Empty response from {url}."));
                }
                catch (JsonException ex)
                {
                    throw new InvalidOperationException(
                        $"Invalid JSON in {Path.GetFileName(url)}: {ex.Message}", ex);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // Ctrl+C — do not prompt
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or SocketException)
            {
                AnsiConsole.Error("Cannot reach server. Retry? [Y/n]");
                var answer = Console.ReadLine();
                if (answer is null || answer.Trim().StartsWith("n", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Cannot reach server: {url}", ex);
                // otherwise — retry
            }
        }
    }

    private static bool IsLauncherTooOld(string appVersion, string minVersion) =>
        Version.TryParse(appVersion, out var app) && Version.TryParse(minVersion, out var min) && app < min;

    /// <summary>Removes leftover .tmp files after Ctrl+C (best effort).</summary>
    private static void CleanupTmpFiles(string? gameFolder)
    {
        if (gameFolder is null || !Directory.Exists(gameFolder))
            return;

        try
        {
            foreach (var tmp in Directory.EnumerateFiles(gameFolder, "*.tmp", SearchOption.AllDirectories))
                File.Delete(tmp);
        }
        catch
        {
            // best effort cleanup
        }
    }
}
