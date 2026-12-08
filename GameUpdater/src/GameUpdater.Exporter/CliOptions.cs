using System.Text.RegularExpressions;

namespace GameUpdater.Exporter;

/// <summary>Thrown for invalid CLI usage (unknown/missing arguments).</summary>
public sealed class UsageException : Exception
{
    public UsageException(string message) : base(message)
    {
    }
}

/// <summary>Parsed command-line options. Parsed manually from args[] — no parsing libraries.</summary>
public sealed class CliOptions
{
    public string Version { get; private set; } = string.Empty;
    public string Path { get; private set; } = string.Empty;
    public string LauncherVersion { get; private set; } = string.Empty;
    public string LauncherSha256 { get; private set; } = string.Empty;
    public string? ConfigPath { get; private set; }
    public bool UpdateWiki { get; private set; }
    public bool DryRun { get; private set; }
    public bool SkipUpload { get; private set; }
    public bool Verbose { get; private set; }
    public bool NoColor { get; private set; }
    public bool ShowHelp { get; private set; }

    public static CliOptions Parse(string[] args)
    {
        var options = new CliOptions();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--version":
                    options.Version = NextValue(args, ref i, "--version");
                    break;
                case "--path":
                    options.Path = NextValue(args, ref i, "--path");
                    break;
                case "--launcher-version":
                    options.LauncherVersion = NextValue(args, ref i, "--launcher-version");
                    break;
                case "--launcher-sha256":
                    options.LauncherSha256 = NextValue(args, ref i, "--launcher-sha256");
                    break;
                case "--config":
                    options.ConfigPath = NextValue(args, ref i, "--config");
                    break;
                case "--update-wiki":
                    options.UpdateWiki = true;
                    break;
                case "--dry-run":
                    options.DryRun = true;
                    break;
                case "--skip-upload":
                    options.SkipUpload = true;
                    break;
                case "--verbose":
                    options.Verbose = true;
                    break;
                case "--no-color":
                    options.NoColor = true;
                    break;
                case "-h" or "--help":
                    options.ShowHelp = true;
                    break;
                default:
                    throw new UsageException($"Unknown argument: {args[i]}");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.Version) && !IsValidVersion(options.Version))
            throw new UsageException(
                $"Invalid version '{options.Version}' — expected a dotted number, e.g. 1.0.5.");

        // Launcher self-update release: both flags together (written to the "launcher" section of version.json).
        var hasLauncherVersion = !string.IsNullOrWhiteSpace(options.LauncherVersion);
        var hasLauncherHash = !string.IsNullOrWhiteSpace(options.LauncherSha256);
        if (hasLauncherVersion != hasLauncherHash)
            throw new UsageException("--launcher-version and --launcher-sha256 must be passed together.");
        if (hasLauncherVersion && !IsValidVersion(options.LauncherVersion))
            throw new UsageException(
                $"Invalid launcher version '{options.LauncherVersion}' — expected a dotted number, e.g. 1.0.5.");
        if (hasLauncherHash && !Regex.IsMatch(options.LauncherSha256, "^[0-9a-fA-F]{64}$"))
            throw new UsageException("Invalid --launcher-sha256: expected 64 hex characters.");

        // --version and --path are optional: the version may be entered interactively (the current
        // server version.json is shown first) and the build folder may come from "buildFolder" in
        // the config file.
        return options;
    }

    private static string NextValue(string[] args, ref int i, string name)
    {
        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            throw new UsageException($"{name} requires a value.");
        return args[++i];
    }

    public static bool IsValidVersion(string version) =>
        Regex.IsMatch(version, @"^\d+\.\d+\.\d+([.-][0-9A-Za-z.-]+)?$");

    /// <summary>
    /// Increments the patch component of a dotted version (1.0.34 → 1.0.35), preserving any
    /// optional suffix ("-beta", ".rc1"). Returns null when the version cannot be parsed.
    /// </summary>
    public static string? BumpPatch(string version)
    {
        var match = Regex.Match(version, @"^(\d+)\.(\d+)\.(\d+)(.*)$");
        if (!match.Success || !long.TryParse(match.Groups[3].Value, out var patch))
            return null;
        return $"{match.Groups[1].Value}.{match.Groups[2].Value}.{patch + 1}{match.Groups[4].Value}";
    }

    public static void PrintUsage()
    {
        Console.WriteLine(
            """
            GameUpdater.Exporter — build → manifest.json/version.json → SFTP upload

            Usage:
              exporter [--version <ver>] [--path <buildDir>] [--config <file>] [options]

            Options:
              --version <ver>     Version string, e.g. 1.0.5. If omitted: the current server
                                  version.json is shown and you are prompted for a version
                                  (Enter uses patch+1 of the current one; Esc cancels)
               --path <dir>        Path to the build folder (or "buildFolder" in config; CLI wins)
               --launcher-version <ver>  Launcher release for self-update, written to version.json
                                         as "launcher": { version, sha256 }. Must be passed with
                                         --launcher-sha256. Omit both to keep the old launcher.
               --launcher-sha256 <hash>  SHA-256 (64 hex chars) of the uploaded launcher binary
               --config <file>     Config file (default: ./exporter.json)
              --update-wiki       Update the wiki from "wikiFolder" in config (delta upload via
                                  wiki_manifest.json); without this flag the wiki is not touched
              --dry-run           Generate manifest locally, do not upload
              --skip-upload       Recompute manifest locally, do not upload
              --verbose           Verbose logging
              --no-color          Disable ANSI colors
              -h, --help          Show this help

            Authentication (see exporter.json):
              key:     "sftpKeyPath" in config (recommended)
              password: SFTP_PASSWORD environment variable (requires sshpass)
            """);
    }
}
