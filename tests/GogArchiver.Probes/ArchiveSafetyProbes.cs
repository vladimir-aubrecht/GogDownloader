using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameArchiver.Cli;
using GameArchiver.Core;
using GogArchiver.Cli;
using GogArchiver.Core;
using GogArchiver.Core.Download;
using GogArchiver.Core.Download.Zip;
using GogArchiver.Core.Library;
using SteamArchiver.Core;
using SteamStore = SteamArchiver.Core.SteamClient;

namespace GogArchiver.Probes;

public static class ArchiveSafetyProbes
{
    public static async Task RunAsync()
    {
        Probe.Group("Archive checks and publication preserve backup integrity");
        var root = Probe.ScratchDirectory();
        try
        {
            var stage = Path.Combine(root, "stage");
            Directory.CreateDirectory(stage);
            File.WriteAllText(Path.Combine(stage, "data.bin"), "GOOD");
            File.WriteAllBytes(Path.Combine(stage, "empty.bin"), []);
            var good = Path.Combine(root, "good.zip");
            using (var zip = ZipFile.Open(good, ZipArchiveMode.Create))
            {
                foreach (var path in Directory.EnumerateFiles(stage))
                {
                    using var target = zip.CreateEntry(Path.GetFileName(path), CompressionLevel.NoCompression).Open();
                    using var source = File.OpenRead(path);
                    source.CopyTo(target);
                }
            }
            await ArchiveVerifier.VerifyAsync(good, stage);
            foreach (var name in new[] { "data.bin", "empty.bin" })
            {
                var bad = Path.Combine(root, "bad-crc.zip");
                File.Copy(good, bad, overwrite: true);
                var header = ZipInspector.ReadCentralDirectory(bad).Single(e => e.Name == name);
                using (var file = File.OpenWrite(bad))
                {
                    var crc = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(crc, header.Crc ^ 1);
                    file.Position = header.CentralHeaderOffset + 16;
                    file.Write(crc);
                    file.Position = header.LocalHeaderOffset + 14;
                    file.Write(crc);
                }
                var rejected = false;
                try { await ArchiveVerifier.VerifyAsync(bad, stage); }
                catch (ArchiveCorruptException) { rejected = true; }
                Probe.Check($"publication rejects a wrong header CRC for {name} even when content matches staging", rejected);
            }

            var backupRoot = Path.Combine(root, "backups");
            var directory = Path.Combine(backupRoot, "game__1");
            Directory.CreateDirectory(directory);
            var archive = Path.Combine(directory, "game.zip");
            var manifest = new BackupManifest { GameId = 1, Slug = "game", Title = "Game" };
            manifest.Platforms[GamePlatform.Windows] = new()
            {
                BuildId = "old", Language = "en", ArchiveName = "game.zip",
                ArchiveSize = new FileInfo(good).Length, InstalledSize = 4,
            };
            await manifest.SaveAsync(directory);
            foreach (var slugs in new[] { false, true })
            {
                File.Copy(good, archive, overwrite: true);
                MarkEmptyDeflated(archive);
                var header = ZipInspector.ReadCentralDirectory(archive).Single(e => e.Name == "data.bin");
                using (var file = File.Open(archive, FileMode.Open, FileAccess.ReadWrite))
                {
                    var local = new byte[30];
                    file.Position = header.LocalHeaderOffset;
                    file.ReadExactly(local);
                    file.Position = header.LocalHeaderOffset + 30
                        + BinaryPrimitives.ReadUInt16LittleEndian(local.AsSpan(26))
                        + BinaryPrimitives.ReadUInt16LittleEndian(local.AsSpan(28));
                    file.WriteByte((byte)'X');
                }
                var result = await VerifyAsync(backupRoot, slugs);
                Probe.Check($"--deep --fix{(slugs ? " --slugs" : "")} still reports corrupt payload after repairing headers",
                    result.Code == 1 && (slugs ? result.Output.Trim() == "game" : result.Output.Contains("0 repaired, 1 broken")));
                Probe.Check("the repair completed but did not hide the remaining corruption",
                    ArchiveCheck.Headers(archive).Count == 0 && (await ArchiveCheck.DeepAsync(archive)).Count == 1);
            }
            File.Copy(good, archive, overwrite: true);
            MarkEmptyDeflated(archive);
            var repaired = await VerifyAsync(backupRoot, false);
            Probe.Check("--deep --fix succeeds when every payload is intact",
                repaired.Code == 0 && repaired.Output.Contains("1 repaired, 0 broken"));
            await PublicationFailureAsync(root);
            await SteamPublicationFailureAsync(root);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void MarkEmptyDeflated(string path)
    {
        var header = ZipInspector.ReadCentralDirectory(path).Single(e => e.Name == "empty.bin");
        using var file = File.OpenWrite(path);
        file.Position = header.CentralHeaderOffset + 10;
        file.Write([8, 0]);
        file.Position = header.LocalHeaderOffset + 8;
        file.Write([8, 0]);
    }

    private static async Task<(int Code, string Output)> VerifyAsync(string root, bool slugs)
    {
        var oldOut = Console.Out;
        var oldError = Console.Error;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            Console.SetError(TextWriter.Null);
            var flags = new Dictionary<string, string> { ["out"] = root, ["deep"] = "", ["fix"] = "" };
            if (slugs) flags["slugs"] = "";
            return (await VerifyCommands.RunAsync(["verify"], flags, default), output.ToString());
        }
        finally { Console.SetOut(oldOut); Console.SetError(oldError); }
    }

    private static async Task PublicationFailureAsync(string root)
    {
        using var http = new HttpClient(new DepotFixture());
        var downloader = new GameDownloader(new(http), new(http, http, new(0)), http);
        var game = new LibraryEntry
        {
            Id = 1, Slug = "publication", Title = "Publication",
            Platforms = new() { [GamePlatform.Windows] = new() { Depot = new("new", 2, "2", "https://fixture.invalid/repository") } },
        };
        var options = new DownloadOptions
        {
            OutputRoot = Path.Combine(root, "out"), StagingRoot = Path.Combine(root, "download"),
            Platform = GamePlatform.Windows, Reuse = false, WriteLauncher = false, MaxCompressionThreads = 1,
        };
        var directory = Path.Combine(options.OutputRoot, game.DirectoryName);
        Directory.CreateDirectory(directory);
        var previous = Path.Combine(directory, "old.zip");
        File.WriteAllText(previous, "OLD!");
        var manifest = new BackupManifest { GameId = game.Id, Slug = game.Slug, Title = game.Title };
        manifest.Platforms[GamePlatform.Windows] = new()
        { BuildId = "old", Language = "en", ArchiveName = "old.zip", ArchiveSize = 4, InstalledSize = 4 };
        await manifest.SaveAsync(directory);
        // Block the final destination after its old metadata has been read. Atomic saves
        // use unique temporary names, so obstructing one assumed .tmp name proves nothing.
        var obstruction = BackupManifest.PathFor(directory);
        var savedManifest = Path.Combine(directory, "saved-manifest.json");
        var originalManifest = File.ReadAllText(obstruction);
        var blocked = false;
        var progress = new GameArchiver.Core.InlineProgress<DownloadProgress>(p =>
        {
            if (p.Phase != "check" || blocked) return;
            File.Move(obstruction, savedManifest);
            Directory.CreateDirectory(obstruction);
            blocked = true;
        });
        var failed = false;
        try { await downloader.RunAsync(game, options, progress); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = true; }
        finally
        {
            if (blocked)
            {
                Directory.Delete(obstruction);
                File.Move(savedManifest, obstruction);
            }
        }
        Probe.Check("a failed manifest commit retains the previous archive and manifest",
            blocked && failed && File.Exists(previous) && File.ReadAllText(previous) == "OLD!"
            && Directory.EnumerateFiles(directory, "*.zip").Count() == 1
            && File.ReadAllText(obstruction) == originalManifest
            && !Directory.EnumerateFiles(directory, "*.tmp").Any()
            && (await BackupManifest.LoadAsync(directory))!.Platforms[GamePlatform.Windows].BuildId == "old");
        var result = await downloader.RunAsync(game, options);
        Probe.Check("a successful retry commits the new archive before removing the old one",
            result.Outcome == DownloadOutcome.Completed && File.Exists(result.ArchivePath)
            && !File.Exists(previous) && (await BackupManifest.LoadAsync(directory))!.Platforms[GamePlatform.Windows].BuildId == "new");

        // Post-commit cleanup failure on an unreferenced previous ZIP must not fail the completed backup.
        var lockedPrevious = result.ArchivePath!;
        File.Delete(lockedPrevious);
        Directory.CreateDirectory(lockedPrevious);
        try
        {
            var forced = await downloader.RunAsync(game, options with { Force = true });
            Probe.Check("GOG reports a warning instead of failing when removing an unreferenced previous ZIP fails after commit",
                forced.Outcome == DownloadOutcome.Completed && forced.ArchivePath != lockedPrevious
                && File.Exists(forced.ArchivePath) && !string.IsNullOrWhiteSpace(forced.Detail)
                && (await BackupManifest.LoadAsync(directory))!.Platforms[GamePlatform.Windows].ArchiveName == Path.GetFileName(forced.ArchivePath)
                && !Directory.Exists(Path.Combine(options.StagingDirectory, $"{game.LegacyDirectoryName}__windows")));

            // Standalone GOG CLI must write that post-commit warning to stderr while succeeding.
            var cliPrevious = forced.ArchivePath!;
            File.Delete(cliPrevious);
            Directory.CreateDirectory(cliPrevious);
            try
            {
                var snapshotPath = Path.Combine(root, "gog-cli-snapshot.json");
                await new LibrarySnapshot { SchemaVersion = LibrarySnapshot.CurrentSchema, Games = [game] }.SaveAsync(snapshotPath);
                var cli = await CaptureStdAsync(() => DownloadCommands.RunAsync(
                    ["download", game.Slug],
                    new Dictionary<string, string>
                    {
                        ["snapshot"] = snapshotPath, ["out"] = options.OutputRoot, ["staging"] = options.StagingDirectory,
                        ["platform"] = "windows", ["force"] = "", ["no-reuse"] = "", ["no-launcher"] = "", ["compression-threads"] = "1",
                    },
                    default, downloader));
                Probe.Check("GOG CLI writes post-commit cleanup warnings to stderr on Completed downloads",
                    cli.Code == 0 && cli.StdOut.Contains("Done: ")
                    && cli.StdErr.Contains("Warning: Committed; previous unreferenced ZIP could not be removed:"));
            }
            finally { if (Directory.Exists(cliPrevious)) Directory.Delete(cliPrevious); }
        }
        finally { if (Directory.Exists(lockedPrevious)) Directory.Delete(lockedPrevious); }

        // A previous ZIP still referenced by another platform (including case variants on Linux) must not be deleted.
        var gogManifest = (await BackupManifest.LoadAsync(directory))!;
        var sharedName = "Shared.zip";
        var sharedPath = Path.Combine(directory, sharedName);
        await File.WriteAllTextAsync(sharedPath, "SHARED-GOG");
        gogManifest.Platforms[GamePlatform.Windows] = gogManifest.Platforms[GamePlatform.Windows] with
        { ArchiveName = sharedName, ArchiveSize = new FileInfo(sharedPath).Length };
        gogManifest.Platforms[GamePlatform.Linux] = gogManifest.Platforms[GamePlatform.Windows] with
        { ArchiveName = sharedName.ToLowerInvariant() };
        await gogManifest.SaveAsync(directory);
        var sharedResult = await downloader.RunAsync(game, options with { Force = true });
        Probe.Check("GOG post-commit cleanup preserves a previous ZIP still referenced by another platform (case-insensitively)",
            sharedResult.Outcome == DownloadOutcome.Completed && sharedResult.Detail is null
            && sharedResult.ArchivePath != sharedPath && File.Exists(sharedPath)
            && await File.ReadAllTextAsync(sharedPath) == "SHARED-GOG");

        // A symlink replacing the previous ZIP before post-commit cleanup becomes a warning, not a failed committed backup.
        if (!OperatingSystem.IsWindows())
        {
            var beforeSymlink = sharedResult.ArchivePath!;
            var linkTarget = Path.Combine(root, "gog-link-target.txt");
            await File.WriteAllTextAsync(linkTarget, "KEEP-GOG");
            var swapped = false;
            var symlinkProgress = new GameArchiver.Core.InlineProgress<DownloadProgress>(p =>
            {
                if (p.Phase != "publish" || swapped) return;
                File.Delete(beforeSymlink);
                File.CreateSymbolicLink(beforeSymlink, linkTarget);
                swapped = true;
            });
            var symlinkResult = await downloader.RunAsync(game, options with { Force = true }, symlinkProgress);
            Probe.Check("GOG treats a symlink at the previous ZIP during post-commit cleanup as a warning and still cleans staging",
                swapped && symlinkResult.Outcome == DownloadOutcome.Completed && !string.IsNullOrWhiteSpace(symlinkResult.Detail)
                && File.Exists(symlinkResult.ArchivePath) && await File.ReadAllTextAsync(linkTarget) == "KEEP-GOG"
                && !Directory.Exists(Path.Combine(options.StagingDirectory, $"{game.LegacyDirectoryName}__windows")));
            if (File.Exists(beforeSymlink)) File.Delete(beforeSymlink);
        }
    }

    private static async Task SteamPublicationFailureAsync(string root)
    {
        var fixture = new SteamPublicationFixture();
        await using var steam = new SteamStore(fixture);
        var options = new ArchiveOptions
        {
            OutputRoot = Path.Combine(root, "steam-out"),
            StagingRoot = Path.Combine(root, "steam-stage"),
            Platform = GameOs.Windows,
            MaxConnections = 1,
            CompressionThreads = 1,
            Reuse = false,
            WriteLauncher = false,
        };
        var first = await steam.DownloadAsync("1", options);
        var directory = Path.GetDirectoryName(first.ArchivePath!)!;
        var previousPath = first.ArchivePath!;
        var originalBytes = await File.ReadAllBytesAsync(previousPath);
        var metadataPath = Path.Combine(directory, ArchiveMetadata.FileName);
        var originalMetadata = await File.ReadAllTextAsync(metadataPath);

        // Serve different content under the exact same Steam build and manifest IDs.
        fixture.Payload = "NEW!";

        // 1. Metadata save failure during --force with matching version must neither overwrite
        // the existing ZIP nor leave the uncommitted replacement behind.
        var savedMetadata = Path.Combine(directory, "saved-metadata.json");
        var blocked = false;
        var intactAtPublish = false;
        var separateArchiveAtPublish = false;
        var blockProgress = new InlineProgress<ArchiveProgress>(p =>
        {
            if (p.Phase != "publish" || blocked) return;
            intactAtPublish = File.Exists(previousPath) && File.ReadAllBytes(previousPath).SequenceEqual(originalBytes);
            separateArchiveAtPublish = Directory.EnumerateFiles(directory, "*.zip").Count() == 2;
            File.Move(metadataPath, savedMetadata);
            Directory.CreateDirectory(metadataPath);
            blocked = true;
        });
        var failed = false;
        try { await steam.DownloadAsync("1", options with { Force = true }, blockProgress); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = true; }
        finally
        {
            if (blocked)
            {
                Directory.Delete(metadataPath);
                File.Move(savedMetadata, metadataPath);
            }
        }
        Probe.Check("Steam --force with a matching version keeps the previous ZIP intact and removes the uncommitted replacement on metadata commit failure",
            blocked && failed && intactAtPublish && separateArchiveAtPublish
            && File.Exists(previousPath) && (await File.ReadAllBytesAsync(previousPath)).SequenceEqual(originalBytes)
            && Directory.EnumerateFiles(directory, "*.zip").Count() == 1
            && !Directory.EnumerateFiles(directory, "*.tmp").Any()
            && await File.ReadAllTextAsync(metadataPath) == originalMetadata
            && (await ArchiveMetadata.LoadAsync(directory))!.Platforms[GameOs.Windows].ArchiveName == Path.GetFileName(previousPath));

        // 2. Cancellation after publication and before metadata commit must also keep the old
        // ZIP intact and remove the uncommitted replacement.
        using (var cts = new CancellationTokenSource())
        {
            var cancelled = false;
            var cancelProgress = new InlineProgress<ArchiveProgress>(p =>
            {
                if (p.Phase == "publish") cts.Cancel();
            });
            try { await steam.DownloadAsync("1", options with { Force = true }, cancelProgress, cts.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            Probe.Check("Steam --force with a matching version removes the uncommitted replacement on cancellation before metadata commits",
                cancelled && File.Exists(previousPath) && (await File.ReadAllBytesAsync(previousPath)).SequenceEqual(originalBytes)
                && Directory.EnumerateFiles(directory, "*.zip").Count() == 1
                && await File.ReadAllTextAsync(metadataPath) == originalMetadata);
        }

        // 3. A successful --force retry commits the new archive under a unique name and removes the old one.
        var retried = await steam.DownloadAsync("1", options with { Force = true });
        string ReadEntry(string zipPath, string entry)
        {
            using var zip = ZipFile.OpenRead(zipPath);
            using var reader = new StreamReader(zip.GetEntry(entry)!.Open());
            return reader.ReadToEnd();
        }
        Probe.Check("Steam --force retry publishes to a distinct archive name, commits metadata, and removes the previous ZIP",
            retried.Outcome == ArchiveOutcome.Completed && retried.ArchivePath != previousPath
            && File.Exists(retried.ArchivePath) && !File.Exists(previousPath)
            && Directory.EnumerateFiles(directory, "*.zip").Count() == 1
            && ReadEntry(retried.ArchivePath!, "game.exe") == "NEW!"
            && (await ArchiveMetadata.LoadAsync(directory))!.Platforms[GameOs.Windows].ArchiveName == Path.GetFileName(retried.ArchivePath)
            && !Directory.EnumerateDirectories(options.StagingDirectory).Any()
            && !Directory.EnumerateFiles(options.StagingDirectory, "*.state.json").Any());

        // 4. Updating to a new manifest removes an uncommitted replacement when metadata commit fails.
        var currentPath = retried.ArchivePath!;
        var currentBytes = await File.ReadAllBytesAsync(currentPath);
        var currentMetadata = await File.ReadAllTextAsync(metadataPath);
        fixture.Revision++;
        fixture.Payload = "REV2";
        blocked = false;
        failed = false;
        var updateBlock = new InlineProgress<ArchiveProgress>(p =>
        {
            if (p.Phase != "publish" || blocked) return;
            File.Move(metadataPath, savedMetadata);
            Directory.CreateDirectory(metadataPath);
            blocked = true;
        });
        try { await steam.DownloadAsync("1", options, updateBlock); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = true; }
        finally
        {
            if (blocked)
            {
                Directory.Delete(metadataPath);
                File.Move(savedMetadata, metadataPath);
            }
        }
        Probe.Check("Steam update removes an uncommitted replacement archive when metadata commit fails",
            blocked && failed && File.Exists(currentPath) && (await File.ReadAllBytesAsync(currentPath)).SequenceEqual(currentBytes)
            && Directory.EnumerateFiles(directory, "*.zip").Count() == 1
            && await File.ReadAllTextAsync(metadataPath) == currentMetadata);

        // 5. Post-commit cleanup failure on the previous unreferenced ZIP returns Completed with a warning and cleans staging.
        File.Delete(currentPath);
        Directory.CreateDirectory(currentPath);
        string warningArchive;
        try
        {
            var warningResult = await steam.DownloadAsync("1", options with { Force = true });
            warningArchive = warningResult.ArchivePath!;
            Probe.Check("Steam reports a warning instead of failing when removing an unreferenced previous ZIP fails after commit",
                warningResult.Outcome == ArchiveOutcome.Completed && warningResult.ArchivePath != currentPath
                && File.Exists(warningResult.ArchivePath) && !string.IsNullOrWhiteSpace(warningResult.Detail)
                && ReadEntry(warningResult.ArchivePath!, "game.exe") == "REV2"
                && (await ArchiveMetadata.LoadAsync(directory))!.Platforms[GameOs.Windows].ArchiveName == Path.GetFileName(warningResult.ArchivePath)
                && !Directory.EnumerateDirectories(options.StagingDirectory).Any()
                && !Directory.EnumerateFiles(options.StagingDirectory, "*.state.json").Any());
        }
        finally { if (Directory.Exists(currentPath)) Directory.Delete(currentPath); }

        // 6. Steam --force with Reuse = true reuses cached files from the old ZIP and closes the cache before removing it.
        var chunksBeforeReuse = fixture.ChunkCalls;
        var reused = await steam.DownloadAsync("1", options with { Force = true, Reuse = true });
        Probe.Check("Steam --force with Reuse = true restores cached payloads, publishes under a distinct name, and removes the old ZIP",
            reused.Outcome == ArchiveOutcome.Completed && reused.Detail is null
            && fixture.ChunkCalls == chunksBeforeReuse
            && reused.ArchivePath != warningArchive && File.Exists(reused.ArchivePath) && !File.Exists(warningArchive)
            && ReadEntry(reused.ArchivePath!, "game.exe") == "REV2"
            && (await ArchiveMetadata.LoadAsync(directory))!.Platforms[GameOs.Windows].ArchiveName == Path.GetFileName(reused.ArchivePath));

        // 7. Unified CLI must write post-commit cleanup warnings to stderr while exiting 0.
        var cliPrevious = reused.ArchivePath!;
        File.Delete(cliPrevious);
        Directory.CreateDirectory(cliPrevious);
        string afterCliArchive;
        try
        {
            var cli = await CaptureStdAsync(() => ArchiveCommandLine.RunAsync(
                ["download", "steam:1", "--out", options.OutputRoot, "--staging", options.StagingDirectory,
                    "--platform", "windows", "--force", "--no-reuse", "--compression-threads", "1",
                    "--snapshot", Path.Combine(root, "absent-snapshot.json")],
                storeFactory: _ => [new SteamStore(fixture)]));
            afterCliArchive = Path.Combine(directory, (await ArchiveMetadata.LoadAsync(directory))!.Platforms[GameOs.Windows].ArchiveName);
            Probe.Check("unified CLI writes post-commit cleanup warnings to stderr on Completed downloads",
                cli.Code == 0 && cli.StdOut.Contains("Completed: steam:1")
                && cli.StdErr.Contains("Warning: steam:1: Committed; previous unreferenced ZIP could not be removed:"));
        }
        finally { if (Directory.Exists(cliPrevious)) Directory.Delete(cliPrevious); }

        // 8. A previous ZIP still referenced by another platform (including case variants on Linux) must not be deleted.
        var steamMeta = (await ArchiveMetadata.LoadAsync(directory))!;
        var sharedName = "Shared.zip";
        var sharedPath = Path.Combine(directory, sharedName);
        await File.WriteAllTextAsync(sharedPath, "SHARED-STEAM");
        steamMeta.Platforms[GameOs.Windows] = steamMeta.Platforms[GameOs.Windows] with
        { ArchiveName = sharedName, ArchiveSize = new FileInfo(sharedPath).Length };
        steamMeta.Platforms[GameOs.Linux] = steamMeta.Platforms[GameOs.Windows] with
        { ArchiveName = sharedName.ToLowerInvariant() };
        await steamMeta.SaveAsync(directory);
        if (File.Exists(afterCliArchive)) File.Delete(afterCliArchive);
        var sharedResult = await steam.DownloadAsync("1", options with { Force = true });
        Probe.Check("Steam post-commit cleanup preserves a previous ZIP still referenced by another platform (case-insensitively)",
            sharedResult.Outcome == ArchiveOutcome.Completed && sharedResult.Detail is null
            && sharedResult.ArchivePath != sharedPath && File.Exists(sharedPath)
            && await File.ReadAllTextAsync(sharedPath) == "SHARED-STEAM");

        // 9. A symlink replacing the previous ZIP before post-commit cleanup becomes a warning, not a failed committed backup.
        if (!OperatingSystem.IsWindows())
        {
            var beforeSymlink = sharedResult.ArchivePath!;
            var linkTarget = Path.Combine(root, "steam-link-target.txt");
            await File.WriteAllTextAsync(linkTarget, "KEEP-STEAM");
            var swapped = false;
            var symlinkProgress = new InlineProgress<ArchiveProgress>(p =>
            {
                if (p.Phase != "publish" || swapped) return;
                File.Delete(beforeSymlink);
                File.CreateSymbolicLink(beforeSymlink, linkTarget);
                swapped = true;
            });
            var symlinkResult = await steam.DownloadAsync("1", options with { Force = true }, symlinkProgress);
            Probe.Check("Steam treats a symlink at the previous ZIP during post-commit cleanup as a warning and still cleans staging",
                swapped && symlinkResult.Outcome == ArchiveOutcome.Completed && !string.IsNullOrWhiteSpace(symlinkResult.Detail)
                && File.Exists(symlinkResult.ArchivePath) && await File.ReadAllTextAsync(linkTarget) == "KEEP-STEAM"
                && !Directory.EnumerateDirectories(options.StagingDirectory).Any()
                && !Directory.EnumerateFiles(options.StagingDirectory, "*.state.json").Any());
            if (File.Exists(beforeSymlink)) File.Delete(beforeSymlink);
        }
    }

    private static async Task<(int Code, string StdOut, string StdErr)> CaptureStdAsync(Func<Task<int>> action)
    {
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            return (await action(), stdout.ToString(), stderr.ToString());
        }
        finally { Console.SetOut(oldOut); Console.SetError(oldErr); }
    }

    private sealed class SteamPublicationFixture : ISteamSession, ISteamContentSession
    {
        public string Payload = "OLD!";
        public ulong Revision = 1;
        public int ChunkCalls;
        public Task<IReadOnlyDictionary<uint, string>> GetOwnedGamesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<uint, string>>(new Dictionary<uint, string> { [1] = "Publication" });
        public Task<IReadOnlySet<uint>> GetOwnedAppIdsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<uint>>(new HashSet<uint> { 1 });
        public Task<SteamApp> GetAppAsync(uint appId, CancellationToken ct) =>
            Task.FromResult(new SteamApp(1, "Publication")
            {
                Platforms = [GameOs.Windows],
                Builds = new() { ["public"] = "1" },
                Depots = [new(10) { OsList = "windows", Manifests = new() { ["public"] = 100 + Revision } }],
            });
        public Task<ISteamContentSession> OpenContentAsync(long maxBytesPerSecond, CancellationToken ct) =>
            Task.FromResult<ISteamContentSession>(this);
        public Task<SteamManifest> GetManifestAsync(SteamDepotRequest depot, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(Payload);
            var hash = Convert.ToHexStringLower(SHA1.HashData(bytes));
            return Task.FromResult(new SteamManifest(depot, [new("game.exe", bytes.Length, hash, [new(hash, 0, 0, bytes.Length, bytes.Length)])]));
        }
        public Task<byte[]> GetChunkAsync(SteamDepotRequest depot, SteamChunk chunk, CancellationToken ct)
        {
            Interlocked.Increment(ref ChunkCalls);
            return Task.FromResult(Encoding.UTF8.GetBytes(Payload));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DepotFixture : HttpMessageHandler
    {
        private static readonly byte[] Data = Encoding.UTF8.GetBytes("NEW!");
        private static readonly byte[] Packed = Compress();
        private static string Hash(byte[] data) => Convert.ToHexStringLower(MD5.HashData(data));
        private static byte[] Compress()
        {
            using var output = new MemoryStream();
            using (var stream = new ZLibStream(output, CompressionLevel.Fastest, true)) stream.Write(Data);
            return output.ToArray();
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            HttpContent body = path switch
            {
                "/user/data/games" => Json(new { owned = new[] { 1 } }),
                "/repository" => Json(new { baseProductId = "1", depots = new[] { new { productId = "1", manifest = "aaaa", languages = new[] { "*" } } } }),
                _ when path.Contains("/meta/") => Json(new { depot = new { items = new[] { new { type = "DepotFile", path = "game.exe",
                    chunks = new[] { new { md5 = Hash(Data), compressedMd5 = Hash(Packed), size = Data.Length, compressedSize = Packed.Length } } } } } }),
                _ when path.EndsWith("/secure_link") => Json(new { urls = new[] { new { url_format = "https://fixture.invalid{path}", parameters = new { path = "/data" } } } }),
                _ when path.StartsWith("/data/") => new ByteArrayContent(Packed),
                _ => throw new InvalidOperationException("Unexpected fixture request: " + path),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
        }
        private static HttpContent Json(object value) => new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");
    }
}
