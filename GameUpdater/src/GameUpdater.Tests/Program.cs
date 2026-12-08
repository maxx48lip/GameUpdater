using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using GameUpdater.Exporter;
using GameUpdater.Shared;
using GameUpdater.Shared.Models;

// Simple test runner without any NuGet packages: own Assert helpers, exit code 0/1.

internal static class Program
{
    // --------------------------------------------------------------- main

    private static async Task<int> Main()
    {
        Console.WriteLine("GameUpdater.Tests — ManifestBuilder / Shared / UpdateChecker (no NuGet)\n");

        await TestScanAndIgnorePatternsAsync();
        await TestSortingAndUnixPathsAsync();
        await TestExtraFilesAsync();
        await TestMd5KnownVectorsAsync();
        await TestSha256KnownVectorsAsync();
        TestLauncherSelfUpdateVersionCheck();
        TestBinarySwap();
        TestLauncherConfig();
        TestGameLauncherIsRunning();
        await TestManifestJsonShapeAsync();
        TestPathNormalizer();
        TestManifestDelta();
        TestCliOptions();
        await UpdateCheckerTests.RunAsync();

        Console.WriteLine($"\nResult: {TestAsserts.Passed} passed, {TestAsserts.Failures.Count} failed.");
        foreach (var failure in TestAsserts.Failures)
            Console.WriteLine($"  FAILED: {failure}");

        return TestAsserts.Failures.Count == 0 ? 0 : 1;
    }

    // --------------------------------------------------------------- tests

    private static async Task TestScanAndIgnorePatternsAsync()
    {
        Console.WriteLine("TestScanAndIgnorePatterns:");
        var root = MakeTempDir();
        try
        {
            WriteFile(root, "client.exe", "exe");
            WriteFile(root, "build.log", "log");                       // ignored by *.log
            WriteFile(root, ".DS_Store", "junk");                        // built-in ignore
            WriteFile(root, "local_version.json", "{}");                 // config pattern
            WriteFile(root, ManifestBuilder.ManifestFileName, "{}");     // auto-ignored at root
            WriteFile(root, ManifestBuilder.VersionFileName, "{}");      // auto-ignored at root
            WriteFile(root, "data/level1.pak", "pak1");
            WriteFile(root, "data/level2.pak", "pak2");
            WriteFile(root, "assets/old/discard.bin", "old");            // dir ignored by pattern
            WriteFile(root, "sub/nested/deep.txt", "deep");

            var patterns = new[] { "*.log", "local_version.json", "assets/old" };
            var manifest = await ManifestBuilder.BuildAsync(
                root, "9.9.9", patterns, progress: null, verbose: false, CancellationToken.None);

            TestAsserts.SequenceEqual(
                new[] { "client.exe", "data/level1.pak", "data/level2.pak", "sub/nested/deep.txt" },
                manifest.Files.Select(f => f.Path),
                "scan applies ignore patterns (files and directories)");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static async Task TestSortingAndUnixPathsAsync()
    {
        Console.WriteLine("TestSortingAndUnixPaths:");
        var root = MakeTempDir();
        try
        {
            // Create in deliberately unsorted order.
            WriteFile(root, "zeta.bin", "z");
            WriteFile(root, "mid/gamma.bin", "g");
            WriteFile(root, "alpha.bin", "a");
            WriteFile(root, "mid/beta.bin", "b");

            var manifest = await ManifestBuilder.BuildAsync(
                root, "1.2.3", Array.Empty<string>(), progress: null, verbose: false, CancellationToken.None);

            TestAsserts.SequenceEqual(
                new[] { "alpha.bin", "mid/beta.bin", "mid/gamma.bin", "zeta.bin" },
                manifest.Files.Select(f => f.Path),
                "manifest entries sorted by path (ordinal)");

            TestAsserts.True(manifest.Files.All(f => !f.Path.Contains('\\')),
                "all manifest paths use forward slashes");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static async Task TestExtraFilesAsync()
    {
        Console.WriteLine("TestExtraFiles:");
        var root = MakeTempDir();
        var outside = MakeTempDir();
        try
        {
            WriteFile(root, "client.exe", "exe");
            WriteFile(outside, "servers.json", "{ \"server\": \"https://game.example.com\" }");

            var extra = new List<ExtraFileEntry>
            {
                new() { Source = Path.Combine(outside, "servers.json"), Target = "servers.json" },
            };
            ManifestBuilder.ApplyExtraFiles(root, extra, verbose: false);

            TestAsserts.True(File.Exists(Path.Combine(root, "servers.json")),
                "extra file copied into build folder");

            var manifest = await ManifestBuilder.BuildAsync(
                root, "1.0.5", Array.Empty<string>(), progress: null, verbose: false, CancellationToken.None);
            TestAsserts.SequenceEqual(new[] { "client.exe", "servers.json" }, manifest.Files.Select(f => f.Path),
                "extra file is part of the manifest");

            var entry = manifest.Files.Single(f => f.Path == "servers.json");
            TestAsserts.Equal(
                await HashCalculator.ComputeMd5Async(Path.Combine(outside, "servers.json")),
                entry.Hash, "extra file hash matches source");

            // Missing source → fail fast.
            bool missingThrew = false;
            try
            {
                ManifestBuilder.ApplyExtraFiles(root, new List<ExtraFileEntry>
                {
                    new() { Source = Path.Combine(outside, "nope.json"), Target = "nope.json" },
                }, verbose: false);
            }
            catch (FileNotFoundException) { missingThrew = true; }
            TestAsserts.True(missingThrew, "missing source fails fast");

            // Invalid targets are rejected.
            foreach (var bad in new[] { "../evil", "/abs", "a/../../b" })
            {
                bool threw = false;
                try
                {
                    ManifestBuilder.ApplyExtraFiles(root, new List<ExtraFileEntry>
                    {
                        new() { Source = Path.Combine(outside, "servers.json"), Target = bad },
                    }, verbose: false);
                }
                catch (InvalidDataException) { threw = true; }
                TestAsserts.True(threw, $"invalid target rejected: {bad}");
            }

            // Null → no-op.
            TestAsserts.Equal(0, ManifestBuilder.ApplyExtraFiles(root, null, verbose: false).Count,
                "null extra files is a no-op");
        }
        finally
        {
            Cleanup(root);
            Cleanup(outside);
        }
    }

    private static async Task TestMd5KnownVectorsAsync()
    {
        Console.WriteLine("TestMd5KnownVectors:");
        var root = MakeTempDir();
        try
        {
            var emptyPath = Path.Combine(root, "empty.bin");
            File.WriteAllBytes(emptyPath, Array.Empty<byte>());
            TestAsserts.Equal(
                "d41d8cd98f00b204e9800998ecf8427e",
                await HashCalculator.ComputeMd5Async(emptyPath),
                "MD5 of empty file");

            var abcPath = Path.Combine(root, "abc.txt");
            File.WriteAllBytes(abcPath, System.Text.Encoding.ASCII.GetBytes("abc"));
            TestAsserts.Equal(
                "900150983cd24fb0d6963f7d28e17f72",
                await HashCalculator.ComputeMd5Async(abcPath),
                "MD5 of 'abc'");

            // A larger file to exercise the streaming path.
            var bigPath = Path.Combine(root, "big.bin");
            await using (var stream = File.Create(bigPath))
            {
                var chunk = new byte[64 * 1024];
                for (var i = 0; i < 8; i++)
                    await stream.WriteAsync(chunk);
            }
            var bigHash = await HashCalculator.ComputeMd5Async(bigPath);
            TestAsserts.Equal(32, bigHash.Length, "MD5 hex length is 32");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static async Task TestSha256KnownVectorsAsync()
    {
        Console.WriteLine("TestSha256KnownVectors:");
        var root = MakeTempDir();
        try
        {
            var emptyPath = Path.Combine(root, "empty.bin");
            File.WriteAllBytes(emptyPath, Array.Empty<byte>());
            TestAsserts.Equal(
                "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
                await HashCalculator.ComputeSha256Async(emptyPath),
                "SHA-256 of empty file");

            var abcPath = Path.Combine(root, "abc.txt");
            File.WriteAllBytes(abcPath, System.Text.Encoding.ASCII.GetBytes("abc"));
            TestAsserts.Equal(
                "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
                await HashCalculator.ComputeSha256Async(abcPath),
                "SHA-256 of 'abc'");

            var hash = await HashCalculator.ComputeSha256Async(abcPath);
            TestAsserts.Equal(64, hash.Length, "SHA-256 hex length is 64");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static void TestLauncherSelfUpdateVersionCheck()
    {
        Console.WriteLine("TestLauncherSelfUpdateVersionCheck:");
        // Fully qualified: GameUpdater.Launcher and GameUpdater.Exporter both define UsageException.
        var newer = new LauncherRelease { Version = "1.0.2", Sha256 = "x" };
        var same = new LauncherRelease { Version = "1.0.1", Sha256 = "x" };
        var older = new LauncherRelease { Version = "1.0.0", Sha256 = "x" };
        var garbage = new LauncherRelease { Version = "abc", Sha256 = "x" };

        TestAsserts.True(GameUpdater.Launcher.LauncherSelfUpdate.IsNewer("1.0.1", newer),
            "remote 1.0.2 > local 1.0.1 → update");
        TestAsserts.True(!GameUpdater.Launcher.LauncherSelfUpdate.IsNewer("1.0.1", same),
            "equal versions → no update");
        TestAsserts.True(!GameUpdater.Launcher.LauncherSelfUpdate.IsNewer("1.0.1", older),
            "remote older than local → no downgrade");
        TestAsserts.True(!GameUpdater.Launcher.LauncherSelfUpdate.IsNewer("1.0.1", null),
            "no launcher section → no update");
        TestAsserts.True(!GameUpdater.Launcher.LauncherSelfUpdate.IsNewer("1.0.1", garbage),
            "unparseable remote version → no update");
    }

    private static void TestBinarySwap()
    {
        Console.WriteLine("TestBinarySwap:");
        var root = MakeTempDir();
        try
        {
            var target = Path.Combine(root, "app.exe");
            var incoming = Path.Combine(root, "app.new");
            File.WriteAllText(target, "old binary");
            File.WriteAllText(incoming, "new binary");

            BinarySwap.Swap(target, incoming);

            TestAsserts.Equal("new binary", File.ReadAllText(target), "swap replaces the target content");
            TestAsserts.True(!File.Exists(target + ".old"), "backup removed after a successful swap");
            TestAsserts.True(!File.Exists(incoming), "incoming file consumed by the swap");

            // A second swap over an existing target works too (idempotent handover).
            File.WriteAllText(incoming, "newer binary");
            BinarySwap.Swap(target, incoming);
            TestAsserts.Equal("newer binary", File.ReadAllText(target), "second swap succeeds");

            // Leftover backup cleanup: the updater child cannot delete its own image on Windows,
            // so the next launcher start removes "<target>.old" instead.
            File.WriteAllText(target + ".old", "stale backup");
            BinarySwap.DeleteOldBackup(target);
            TestAsserts.True(!File.Exists(target + ".old"), "DeleteOldBackup removes the stale backup");
            TestAsserts.Equal("newer binary", File.ReadAllText(target), "target untouched by backup cleanup");

            BinarySwap.DeleteOldBackup(target); // no backup present → no-op, must not throw
        }
        finally
        {
            Cleanup(root);
        }
    }


    private static void TestLauncherConfig()
    {
        Console.WriteLine("TestLauncherConfig:");
        var root = MakeTempDir();
        try
        {
            // All fields present → explicit values win, presence check passes.
            WriteFile(root, "full.json", """
                {
                  "serverUrl": "https://files.example.com/",
                  "gameFolder": "./game",
                  "executable": "client_prototype.exe",
                  "excludeFromDelete": ["local_version.json"],
                  "closeLauncherWindowAfterGameLaunch": false,
                  "checkGameLaunch": false
                }
                """);
            var full = GameUpdater.Launcher.LauncherConfig.Load(Path.Combine(root, "full.json"));
            TestAsserts.Equal("https://files.example.com", full.ServerUrl, "serverUrl trimmed of trailing slash");
            TestAsserts.True(!full.CloseLauncherWindowAfterGameLaunch, "explicit closeLauncherWindowAfterGameLaunch=false is honored");
            TestAsserts.True(!full.CheckGameLaunch, "explicit checkGameLaunch=false is honored");
            TestAsserts.True(GameUpdater.Launcher.LauncherConfig.HasAllKnownFields(Path.Combine(root, "full.json")),
                "all fields present → complete (no re-fetch)");

            // Legacy file without the new fields → defaults are true, presence check fails.
            WriteFile(root, "legacy.json", """
                {
                  "serverUrl": "https://files.example.com",
                  "gameFolder": "./game",
                  "executable": "client_prototype.exe",
                  "excludeFromDelete": []
                }
                """);
            var legacy = GameUpdater.Launcher.LauncherConfig.Load(Path.Combine(root, "legacy.json"));
            TestAsserts.True(legacy.CloseLauncherWindowAfterGameLaunch, "missing closeLauncherWindowAfterGameLaunch defaults to true");
            TestAsserts.True(legacy.CheckGameLaunch, "missing checkGameLaunch defaults to true");
            TestAsserts.True(!GameUpdater.Launcher.LauncherConfig.HasAllKnownFields(Path.Combine(root, "legacy.json")),
                "legacy file without new fields → incomplete (re-fetch on update)");

            // Unreadable/invalid file → treated as incomplete.
            WriteFile(root, "broken.json", "{ not json");
            TestAsserts.True(!GameUpdater.Launcher.LauncherConfig.HasAllKnownFields(Path.Combine(root, "broken.json")),
                "invalid JSON → incomplete");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static void TestGameLauncherIsRunning()
    {
        Console.WriteLine("TestGameLauncherIsRunning:");
        // Spawn a helper with a short name (macOS truncates process names to 15 chars).
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd", "/c timeout /t 30") { UseShellExecute = false }
            : new ProcessStartInfo("/bin/sleep", "30") { UseShellExecute = false };
        using var sleeper = Process.Start(startInfo)!;
        try
        {
            var name = OperatingSystem.IsWindows() ? "cmd" : "sleep";
            for (var i = 0; i < 50 && !GameUpdater.Launcher.GameLauncher.IsRunning(name); i++)
                Thread.Sleep(100); // wait until the process shows up in enumeration

            TestAsserts.True(GameUpdater.Launcher.GameLauncher.IsRunning(name), "launched helper is detected as running");
            TestAsserts.True(!GameUpdater.Launcher.GameLauncher.IsRunning("no_such_process_xyz_123"), "unknown process → not running");
        }
        finally
        {
            try { sleeper.Kill(); } catch { /* best effort */ }
        }
    }

    private static async Task TestManifestJsonShapeAsync()
    {
        Console.WriteLine("TestManifestJsonShape:");
        var root = MakeTempDir();
        try
        {
            WriteFile(root, "client.exe", "exe");
            WriteFile(root, "data/level1.pak", "pak");

            var manifest = await ManifestBuilder.BuildAsync(
                root, "1.0.5", Array.Empty<string>(), progress: null, verbose: false, CancellationToken.None);

            var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
            using var doc = JsonDocument.Parse(json);
            var rootEl = doc.RootElement;

            TestAsserts.Equal("1.0.5", rootEl.GetProperty("version").GetString(), "json: version");
            TestAsserts.Equal("MD5", rootEl.GetProperty("algorithm").GetString(), "json: algorithm == MD5");

            var files = rootEl.GetProperty("files").EnumerateArray().ToList();
            TestAsserts.Equal(2, files.Count, "json: files count");
            foreach (var file in files)
            {
                TestAsserts.True(file.TryGetProperty("path", out _) && file.TryGetProperty("hash", out _) &&
                           file.TryGetProperty("size", out _),
                    $"json: entry has path/hash/size ({file.GetProperty("path").GetString()})");
            }

            var versionInfo = new VersionInfo { Version = "1.0.5", BuildDate = "2026-10-13T12:00:00Z" };
            using var vdoc = JsonDocument.Parse(JsonSerializer.Serialize(versionInfo));
            TestAsserts.Equal("1.0.5", vdoc.RootElement.GetProperty("version").GetString(), "json: versionInfo.version");
            TestAsserts.Equal("1.0.0", vdoc.RootElement.GetProperty("minLauncherVersion").GetString(),
                "json: versionInfo.minLauncherVersion default");

            // The optional launcher self-update section round-trips when set.
            var withLauncher = new VersionInfo
            {
                Version = "1.0.5",
                BuildDate = "2026-10-13T12:00:00Z",
                Launcher = new LauncherRelease { Version = "2.0.0", Sha256 = "AB".PadRight(64, '0') },
            };
            using var ldoc = JsonDocument.Parse(JsonSerializer.Serialize(withLauncher));
            TestAsserts.Equal("2.0.0", ldoc.RootElement.GetProperty("launcher").GetProperty("version").GetString(),
                "json: versionInfo.launcher.version");
            TestAsserts.True(ldoc.RootElement.GetProperty("launcher").GetProperty("sha256").GetString()!.Length == 64,
                "json: versionInfo.launcher.sha256 present");

            // Absent by default (old servers / old exporter).
            using var nodoc = JsonDocument.Parse(JsonSerializer.Serialize(versionInfo));
            TestAsserts.True(!nodoc.RootElement.TryGetProperty("launcher", out _),
                "json: launcher section omitted when not set");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static void TestPathNormalizer()
    {
        Console.WriteLine("TestPathNormalizer:");
        TestAsserts.Equal("a/b/c", PathNormalizer.ToUnix(@"a\b\c"), "ToUnix converts backslashes");
        TestAsserts.Equal("a/b/c", PathNormalizer.ToUnix("a/b/c"), "ToUnix keeps forward slashes");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        TestAsserts.True(PathNormalizer.ExpandHome("~/key").StartsWith(home), "ExpandHome expands ~ to profile dir");
    }

    private static void TestManifestDelta()
    {
        Console.WriteLine("TestManifestDelta:");

        Manifest M(params (string Path, string Hash)[] files) => new()
        {
            Version = "1.0.0",
            Algorithm = "MD5",
            Files = files.Select(f => new FileEntry { Path = f.Path, Hash = f.Hash, Size = 1 }).ToList(),
        };

        // First run: no previous manifest → everything is uploaded, nothing is stale.
        var local = M(("a.html", "h1"), ("pages/b.html", "h2"));
        var first = ManifestDelta.Compute(local, null);
        TestAsserts.Equal(2, first.ToUpload.Count, "first run: all files to upload");
        TestAsserts.True(first.StalePaths.Count == 0, "first run: no stale files");

        // Identical manifests → nothing to do.
        var same = ManifestDelta.Compute(local, M(("a.html", "h1"), ("pages/b.html", "h2")));
        TestAsserts.True(same.ToUpload.Count == 0, "unchanged: nothing to upload");
        TestAsserts.True(same.StalePaths.Count == 0, "unchanged: no stale files");

        // Hash changed → only that file is uploaded.
        var changed = ManifestDelta.Compute(
            M(("a.html", "h1-new"), ("pages/b.html", "h2")),
            M(("a.html", "h1"), ("pages/b.html", "h2")));
        TestAsserts.SequenceEqual(new[] { "a.html" }, changed.ToUpload.Select(f => f.Path),
            "changed hash: only that file to upload");

        // Hash comparison is case-insensitive.
        var caseDiff = ManifestDelta.Compute(M(("a.html", "H1")), M(("a.html", "h1")));
        TestAsserts.True(caseDiff.ToUpload.Count == 0, "hash compare ignores case");

        // Added file → upload; removed file → stale.
        var mixed = ManifestDelta.Compute(
            M(("a.html", "h1"), ("new/c.html", "h3")),
            M(("a.html", "h1"), ("old/d.html", "h4")));
        TestAsserts.SequenceEqual(new[] { "new/c.html" }, mixed.ToUpload.Select(f => f.Path), "added file to upload");
        TestAsserts.SequenceEqual(new[] { "old/d.html" }, mixed.StalePaths, "removed file is stale");
    }

    private static void TestCliOptions()
    {
        Console.WriteLine("TestCliOptions:");

        var o = CliOptions.Parse(new[] { "--path", "build" });
        TestAsserts.True(string.IsNullOrEmpty(o.Version), "version is optional at parse time");
        TestAsserts.Equal("build", o.Path, "path parsed");

        var none = CliOptions.Parse(Array.Empty<string>());
        TestAsserts.True(string.IsNullOrEmpty(none.Version) && string.IsNullOrEmpty(none.Path),
            "no args parses (resolved later from config / interactive prompt)");

        bool threw = false;
        try { CliOptions.Parse(new[] { "--version", "1.0" }); }
        catch (UsageException) { threw = true; }
        TestAsserts.True(threw, "invalid version format still rejected at parse time");

        var flags = CliOptions.Parse(new[] { "--update-wiki", "--dry-run" });
        TestAsserts.True(flags.UpdateWiki && flags.DryRun, "flags parsed without required args");

        // BumpPatch: the patch+1 suggestion offered by the interactive version prompt.
        TestAsserts.Equal("1.0.35", CliOptions.BumpPatch("1.0.34"), "BumpPatch: 1.0.34 → 1.0.35");
        TestAsserts.Equal("1.2.10", CliOptions.BumpPatch("1.2.9"), "BumpPatch: 1.2.9 → 1.2.10 (no zero padding)");
        TestAsserts.Equal("1.0.35-beta", CliOptions.BumpPatch("1.0.34-beta"), "BumpPatch: suffix preserved");
        TestAsserts.True(CliOptions.BumpPatch("abc") is null, "BumpPatch: unparseable → null");
        TestAsserts.True(CliOptions.BumpPatch("") is null, "BumpPatch: empty → null");
    }

    // ------------------------------------------------------------- helpers

    private static string MakeTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "gameup-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WriteFile(string root, string relativeUnixPath, string content)
    {
        var full = Path.Combine(root, relativeUnixPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static void Cleanup(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best effort.
        }
    }
}
