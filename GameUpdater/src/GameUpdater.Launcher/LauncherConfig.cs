using System.Text.Json;
using System.Text.Json.Serialization;
using GameUpdater.Shared;

namespace GameUpdater.Launcher;

/// <summary>
/// Contents of launcher.json — where to fetch updates from and how to start the game.
/// </summary>
public sealed class LauncherConfig
{
    [JsonPropertyName("serverUrl")]
    public string ServerUrl { get; set; } = string.Empty;

    [JsonPropertyName("gameFolder")]
    public string GameFolder { get; set; } = "./game";

    [JsonPropertyName("executable")]
    public string Executable { get; set; } = string.Empty;

    [JsonPropertyName("excludeFromDelete")]
    public List<string> ExcludeFromDelete { get; set; } = new();

    /// <summary>true (default): close the window right after launching the game. false: keep it open until the game exits.</summary>
    [JsonPropertyName("closeLauncherWindowAfterGameLaunch")]
    public bool CloseLauncherWindowAfterGameLaunch { get; set; } = true;

    /// <summary>true (default): do not launch when a process with the game executable's name is already running. false: allow multiple instances.</summary>
    [JsonPropertyName("checkGameLaunch")]
    public bool CheckGameLaunch { get; set; } = true;

    /// <summary>Loads and validates launcher.json.</summary>
    public static LauncherConfig Load(string path)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Cannot read config file: {path}", ex);
        }

        LauncherConfig? config;
        try
        {
            config = JsonSerializer.Deserialize(json, LauncherJsonContext.Default.LauncherConfig);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid JSON in config file: {path}", ex);
        }

        if (config is null)
            throw new InvalidOperationException($"Empty config file: {path}");

        config.ServerUrl = PathNormalizer.ToUnix(config.ServerUrl.Trim()).TrimEnd('/');
        config.GameFolder = PathNormalizer.ExpandHome(config.GameFolder.Trim());

        if (!Uri.TryCreate(config.ServerUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                $"Invalid serverUrl '{config.ServerUrl}' — expected an absolute http(s) URL.");
        }

        if (string.IsNullOrWhiteSpace(config.Executable))
            throw new InvalidOperationException("Config field 'executable' is required.");

        return config;
    }

    /// <summary>gameFolder resolved to a full path (relative paths are relative to the current directory).</summary>
    public string ResolvedGameFolder => Path.GetFullPath(GameFolder);

    /// <summary>
    /// True when the file contains every known field. When false, the launcher re-fetches
    /// launcher.json from the server on update so new parameters reach existing installs.
    /// </summary>
    public static bool HasAllKnownFields(string path)
    {
        try
        {
            var json = File.ReadAllText(path);
            var presence = JsonSerializer.Deserialize(json, LauncherJsonContext.Default.ConfigPresence);
            return presence is not null && presence.IsComplete;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false; // unreadable/invalid → treat as incomplete so the launcher re-fetches it
        }
    }

    public sealed class ConfigPresence
    {
        [JsonPropertyName("serverUrl")] public string? ServerUrl { get; set; }
        [JsonPropertyName("gameFolder")] public string? GameFolder { get; set; }
        [JsonPropertyName("executable")] public string? Executable { get; set; }
        [JsonPropertyName("excludeFromDelete")] public List<string>? ExcludeFromDelete { get; set; }
        [JsonPropertyName("closeLauncherWindowAfterGameLaunch")] public bool? CloseLauncherWindowAfterGameLaunch { get; set; }
        [JsonPropertyName("checkGameLaunch")] public bool? CheckGameLaunch { get; set; }

        public bool IsComplete => ServerUrl is not null && GameFolder is not null && Executable is not null
            && ExcludeFromDelete is not null && CloseLauncherWindowAfterGameLaunch is not null && CheckGameLaunch is not null;
    }
}
