using System.Text.Json.Serialization;

namespace GameUpdater.Shared.Models;

/// <summary>
/// Optional "launcher" section of version.json — a newer launcher release for self-update.
/// The binary is served at &lt;serverUrl&gt;/launcher/&lt;rid&gt;/&lt;exeName&gt;.
/// </summary>
public sealed class LauncherRelease
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    /// <summary>SHA-256 of the launcher binary, lowercase hex (64 chars).</summary>
    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;
}
