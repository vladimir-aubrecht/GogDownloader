using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameArchiver.Core;
using GogArchiver.Core;
using GogArchiver.Core.Download;
using GogArchiver.Core.Library;

namespace GogArchiver.Probes;

public static class GogSupportLayoutProbes
{
    public static async Task RunAsync()
    {
        await CheckDirectScriptSemanticsAsync();
        await CheckDosboxWildcardAndRefreshAsync();
        await CheckNestedAppSupportLayoutAndRefreshAsync();
        await CheckUnaffectedWindowsBackupAsync();
        await CheckEmptyFilesRefreshAsync();
        if (!OperatingSystem.IsWindows())
            await CheckInnoExtractorLayoutsAsync();
    }

    private static async Task CheckDirectScriptSemanticsAsync()
    {
        Probe.Group("GOG install script actions (supportData, savePath, setIni, osBitness, wildcards) and safe fallback");
        var root = Probe.ScratchDirectory();
        try
        {
            // 1. Language-specific supportData under {supportDir}/app does not leak sibling language dirs.
            var langStage = Path.Combine(root, "lang-stage");
            var langSupport = Path.Combine(langStage, "gog-support", "42");
            Directory.CreateDirectory(Path.Combine(langSupport, "app", "en"));
            Directory.CreateDirectory(Path.Combine(langSupport, "app", "de"));
            File.WriteAllText(Path.Combine(langSupport, "app", "en", "game.cfg"), "LANG=EN");
            File.WriteAllText(Path.Combine(langSupport, "app", "de", "game.cfg"), "LANG=DE");
            File.WriteAllText(Path.Combine(langStage, "goggame-42.script"), """
                {
                  "productId": "42",
                  "actions": [
                    {
                      "name": "English cfg",
                      "languages": ["en-US"],
                      "install": {
                        "action": "supportData",
                        "arguments": {
                          "source": "{supportDir}/app/en/game.cfg",
                          "target": "{app}/game.cfg",
                          "type": "file",
                          "overwrite": false
                        }
                      }
                    },
                    {
                      "name": "German cfg",
                      "languages": ["de-DE"],
                      "install": {
                        "action": "supportData",
                        "arguments": {
                          "source": "{supportDir}/app/de/game.cfg",
                          "target": "{app}/game.cfg",
                          "type": "file",
                          "overwrite": false
                        }
                      }
                    }
                  ]
                }
                """);

            await GogSupportLayout.ApplyDepotSupportAsync(langStage, "en", "42", default);
            Probe.Check("script selects only the requested language config",
                File.Exists(Path.Combine(langStage, "game.cfg"))
                && File.ReadAllText(Path.Combine(langStage, "game.cfg")) == "LANG=EN");
            Probe.Check("script-governed {supportDir}/app does not leak language subdirectories",
                !Directory.Exists(Path.Combine(langStage, "en"))
                && !Directory.Exists(Path.Combine(langStage, "de")));

            // 2. Wildcard patterns (*.conf, save/*), savePath, and script-governed save targets.
            var wildStage = Path.Combine(root, "wild-stage");
            var wildSupport = Path.Combine(wildStage, "gog-support", "55");
            Directory.CreateDirectory(Path.Combine(wildStage, "DATA"));
            Directory.CreateDirectory(Path.Combine(wildSupport, "app"));
            Directory.CreateDirectory(Path.Combine(wildSupport, "save", "data"));
            File.WriteAllText(Path.Combine(wildSupport, "app", "dosbox.conf"), "CONF");
            File.WriteAllText(Path.Combine(wildSupport, "app", "notes.txt"), "SKIP");
            File.WriteAllText(Path.Combine(wildSupport, "save", "init.gam"), "INIT");
            File.WriteAllText(Path.Combine(wildSupport, "save", "data", "text.dat"), "TEXT");
            File.WriteAllText(Path.Combine(wildStage, "goggame-55.script"), """
                {
                  "productId": "55",
                  "actions": [
                    {
                      "name": "Create cloud_saves",
                      "languages": ["*"],
                      "install": {
                        "action": "savePath",
                        "arguments": {
                          "savePath": "{app}/cloud_saves",
                          "type": "folder"
                        }
                      }
                    },
                    {
                      "name": "Ignore non-app savePath",
                      "languages": ["*"],
                      "install": {
                        "action": "savePath",
                        "arguments": {
                          "savePath": "{userdocs}/MyGame",
                          "type": "folder"
                        }
                      }
                    },
                    {
                      "name": "Ignore traversal savePath",
                      "languages": ["*"],
                      "install": {
                        "action": "savePath",
                        "arguments": {
                          "savePath": "{app}/../escaped_saves",
                          "type": "folder"
                        }
                      }
                    },
                    {
                      "name": "Copy only conf files",
                      "languages": ["*"],
                      "install": {
                        "action": "supportData",
                        "arguments": {
                          "source": "{supportDir}/app/*.conf",
                          "target": "{app}",
                          "type": "file",
                          "overwrite": false
                        }
                      }
                    },
                    {
                      "name": "Copy save into cloud_saves overlay",
                      "languages": ["*"],
                      "install": {
                        "action": "supportData",
                        "arguments": {
                          "source": "{supportDir}/save/*",
                          "target": "{app}/cloud_saves",
                          "type": "folder",
                          "overwrite": false
                        }
                      }
                    }
                  ]
                }
                """);

            await GogSupportLayout.ApplyDepotSupportAsync(wildStage, "en", "55", default);
            Probe.Check("savePath creates {app}/cloud_saves and refuses traversal",
                Directory.Exists(Path.Combine(wildStage, "cloud_saves"))
                && !Directory.Exists(Path.Combine(root, "escaped_saves")));
            Probe.Check("wildcard *.conf copies matching files without non-matching siblings",
                File.Exists(Path.Combine(wildStage, "dosbox.conf"))
                && !File.Exists(Path.Combine(wildStage, "notes.txt")));
            Probe.Check("wildcard {supportDir}/save/* copies files and subdirectories to script target only",
                File.ReadAllText(Path.Combine(wildStage, "cloud_saves", "init.gam")) == "INIT"
                && File.ReadAllText(Path.Combine(wildStage, "cloud_saves", "data", "text.dat")) == "TEXT"
                && !File.Exists(Path.Combine(wildStage, "init.gam")));

            // 3. Script-governed {supportDir}/save targeting {userdocs} must NOT fall back into {app}.
            var userDocsStage = Path.Combine(root, "userdocs-stage");
            var userDocsSupport = Path.Combine(userDocsStage, "gog-support", "66");
            Directory.CreateDirectory(Path.Combine(userDocsSupport, "save"));
            File.WriteAllText(Path.Combine(userDocsSupport, "save", "profile.sav"), "USERDOCS");
            File.WriteAllText(Path.Combine(userDocsStage, "goggame-66.script"), """
                {
                  "productId": "66",
                  "actions": [
                    {
                      "name": "Copy save to Documents",
                      "languages": ["*"],
                      "install": {
                        "action": "supportData",
                        "arguments": {
                          "source": "{supportDir}/save",
                          "target": "{userdocs}/MyGame",
                          "type": "folder",
                          "overwrite": false
                        }
                      }
                    }
                  ]
                }
                """);

            await GogSupportLayout.ApplyDepotSupportAsync(userDocsStage, "en", "66", default);
            Probe.Check("script-governed {supportDir}/save targeting {userdocs} does not invent an {app} copy",
                !File.Exists(Path.Combine(userDocsStage, "profile.sav")));

            // 4. Missing/registry-only script safely promotes only ungoverned {supportDir}/app
            //    into {app} without inventing destinations for save/appdata/userdocs/loose files.
            var fallbackStage = Path.Combine(root, "fallback-stage");
            var fallbackSupport = Path.Combine(fallbackStage, "gog-support", "77");
            Directory.CreateDirectory(Path.Combine(fallbackStage, "DATA"));
            Directory.CreateDirectory(Path.Combine(fallbackSupport, "app", "data"));
            Directory.CreateDirectory(Path.Combine(fallbackSupport, "save"));
            Directory.CreateDirectory(Path.Combine(fallbackSupport, "appdata"));
            Directory.CreateDirectory(Path.Combine(fallbackSupport, "userdocs"));
            File.WriteAllText(Path.Combine(fallbackStage, "existing.cfg"), "KEEP");
            File.WriteAllText(Path.Combine(fallbackSupport, "app", "existing.cfg"), "CLOBBER");
            File.WriteAllText(Path.Combine(fallbackSupport, "app", "dosbox.conf"), "mount d .");
            File.WriteAllText(Path.Combine(fallbackSupport, "app", "data", "text.dat"), "TEXT");
            File.WriteAllText(Path.Combine(fallbackSupport, "save", "slot1.sav"), "UNDIRECTED_SAVE");
            File.WriteAllText(Path.Combine(fallbackSupport, "appdata", "config.ini"), "APPDATA");
            File.WriteAllText(Path.Combine(fallbackSupport, "userdocs", "regions.dat"), "USERDOCS");
            File.WriteAllText(Path.Combine(fallbackSupport, "readme.txt"), "LOOSE");
            File.WriteAllText(Path.Combine(fallbackStage, "goggame-77.script"), """
                {
                  "productId": "77",
                  "actions": [
                    {
                      "name": "Registry only",
                      "languages": ["*"],
                      "install": { "action": "setRegistry", "arguments": { "name": "Path" } }
                    }
                  ]
                }
                """);

            await GogSupportLayout.ApplyDepotSupportAsync(fallbackStage, "en", "77", default);
            Probe.Check("ungoverned fallback promotes {supportDir}/app without clobbering existing files",
                File.ReadAllText(Path.Combine(fallbackStage, "dosbox.conf")) == "mount d ."
                && File.ReadAllText(Path.Combine(fallbackStage, "DATA", "text.dat")) == "TEXT"
                && !Directory.Exists(Path.Combine(fallbackStage, "data"))
                && File.ReadAllText(Path.Combine(fallbackStage, "existing.cfg")) == "KEEP");
            Probe.Check("fallback never invents {app} destinations for save, appdata, userdocs, or loose files",
                !File.Exists(Path.Combine(fallbackStage, "slot1.sav"))
                && !File.Exists(Path.Combine(fallbackStage, "config.ini"))
                && !File.Exists(Path.Combine(fallbackStage, "regions.dat"))
                && !File.Exists(Path.Combine(fallbackStage, "readme.txt")));

            // 5. Numeric productId, osBitness, and {app} setIni after the support copy.
            var numericStage = Path.Combine(root, "numeric-stage");
            var numericSupport = Path.Combine(numericStage, "gog-support", "88");
            Directory.CreateDirectory(Path.Combine(numericSupport, "app"));
            File.WriteAllText(Path.Combine(numericSupport, "app", "game.ini"), "[game]\r\npath=TEMPLATE\r\n");
            File.WriteAllText(Path.Combine(numericSupport, "app", "x64.cfg"), "BITS64");
            File.WriteAllText(Path.Combine(numericSupport, "app", "x86.cfg"), "BITS32");
            File.WriteAllText(Path.Combine(numericStage, "goggame-88.script"), """
                {
                  "productId": 88,
                  "actions": [
                    {
                      "name": "Copy ini",
                      "languages": ["*"],
                      "install": {
                        "action": "supportData",
                        "arguments": {
                          "source": "{supportDir}/app/game.ini",
                          "target": "{app}/game.ini",
                          "type": "file",
                          "overwrite": true
                        }
                      }
                    },
                    {
                      "name": "Copy 64-bit cfg",
                      "languages": ["*"],
                      "osBitness": ["64"],
                      "install": {
                        "action": "supportData",
                        "arguments": {
                          "source": "{supportDir}/app/x64.cfg",
                          "target": "{app}/bits.cfg",
                          "type": "file",
                          "overwrite": false
                        }
                      }
                    },
                    {
                      "name": "Copy 32-bit cfg",
                      "languages": ["*"],
                      "osBitness": ["32"],
                      "install": {
                        "action": "supportData",
                        "arguments": {
                          "source": "{supportDir}/app/x86.cfg",
                          "target": "{app}/bits.cfg",
                          "type": "file",
                          "overwrite": false
                        }
                      }
                    },
                    {
                      "name": "Write install path",
                      "languages": ["*"],
                      "install": {
                        "action": "setIni",
                        "arguments": {
                          "filename": "{app}\\game.ini",
                          "section": "game",
                          "keyName": "path",
                          "keyValue": "{app}",
                          "utf8": false
                        }
                      }
                    },
                    {
                      "name": "Skip Documents ini",
                      "languages": ["*"],
                      "install": {
                        "action": "setIni",
                        "arguments": {
                          "filename": "{userdocs}\\game.ini",
                          "section": "game",
                          "keyName": "path",
                          "keyValue": "{userdocs}",
                          "utf8": false
                        }
                      }
                    }
                  ]
                }
                """);

            await GogSupportLayout.ApplyDepotSupportAsync(numericStage, "en", "88", default);
            var expectedBits = Environment.Is64BitOperatingSystem ? "BITS64" : "BITS32";
            Probe.Check("numeric productId still selects gog-support/{id} and copies the matching osBitness file",
                File.Exists(Path.Combine(numericStage, "game.ini"))
                && File.ReadAllText(Path.Combine(numericStage, "bits.cfg")) == expectedBits);
            Probe.Check("{app} setIni runs after the support copy and writes a portable path",
                File.ReadAllText(Path.Combine(numericStage, "game.ini")).Contains("path=.", StringComparison.Ordinal)
                && !File.ReadAllText(Path.Combine(numericStage, "game.ini")).Contains("TEMPLATE", StringComparison.Ordinal));
            Probe.Check("setIni targeting {userdocs} does not invent an {app} edit",
                File.ReadAllText(Path.Combine(numericStage, "game.ini")).Contains("path=.", StringComparison.Ordinal)
                && !File.ReadAllText(Path.Combine(numericStage, "game.ini")).Contains("userdocs", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckDosboxWildcardAndRefreshAsync()
    {
        Probe.Group("Synthetic Galaxy DOSBox layout (wildcard save/*, savePath) and automatic refresh of stale archives");
        var root = Probe.ScratchDirectory();
        try
        {
            using var fixture = new DosboxSupportDepotFixture();
            using var http = new HttpClient(fixture);
            var downloader = new GameDownloader(new(http), new(http, http, new(0)), http);
            var game = new LibraryEntry
            {
                Id = 9001001,
                Slug = "synthetic_dosbox",
                Title = "Synthetic DOSBox Layout",
                Platforms = new()
                {
                    [GamePlatform.Windows] = new()
                    {
                        Depot = new("build-1", 2, "1.0", "https://fixture.invalid/repository"),
                        Dlcs = [],
                    },
                },
            };
            var options = new DownloadOptions
            {
                OutputRoot = root,
                StagingRoot = Path.Combine(root, "staging"),
                Platform = GamePlatform.Windows,
                Language = "en",
                WriteLauncher = true,
                MaxCompressionThreads = 2,
            };

            var result = await downloader.RunAsync(game, options);
            Probe.Check("depot download with wildcard supportData and savePath completes and verifies",
                result.Outcome == DownloadOutcome.Completed && result.ArchivePath is not null);
            Probe.Check("path traversal target in script never writes outside staging",
                !File.Exists(Path.Combine(options.StagingDirectory, "escape.cfg"))
                && !File.Exists(Path.Combine(root, "escape.cfg")));

            using (var zip = ZipFile.OpenRead(result.ArchivePath!))
            {
                Probe.Check("KEEPER.cfg lands directly at the archive root via wildcard {supportDir}/save/*",
                    ReadEntry(zip, "KEEPER.cfg") == "INSTALL_PATH=d:\\keeper\\");
                Probe.Check("save/data and save/sound merge case-insensitively into existing DATA/ and SOUND/",
                    ReadEntry(zip, "DATA/TEXT.DAT") == "TEXT_DATA"
                    && ReadEntry(zip, "SOUND/DIG.INI") == "SOUND_CFG"
                    && zip.Entries.All(e => !e.FullName.StartsWith("data/", StringComparison.Ordinal))
                    && zip.Entries.All(e => !e.FullName.StartsWith("sound/", StringComparison.Ordinal)));
                Probe.Check("dosboxDK.conf from {supportDir}/app lands directly at the archive root",
                    ReadEntry(zip, "dosboxDK.conf") == "imgmount d game.inst -t iso");
                Probe.Check("savePath action creates {app}/cloud_saves/ directory in the archive",
                    zip.GetEntry("cloud_saves/") is not null);
                Probe.Check("language-scoped supportData picks the English config",
                    ReadEntry(zip, "lang.cfg") == "LANGUAGE=ENG");
                Probe.Check("overwrite=false preserves existing base game file",
                    ReadEntry(zip, "KEEPER.EXE") == "REAL_EXE");
                Probe.Check("overwrite=true replaces existing file without case duplicates",
                    ReadEntry(zip, "override.ini") == "NEW_OVERRIDE"
                    && zip.Entries.Count(e => e.FullName.Equals("override.ini", StringComparison.OrdinalIgnoreCase)) == 1);
                Probe.Check("{userappdata} supportData target is not copied to archive root",
                    zip.GetEntry("config.ini") is null);
                Probe.Check("non-{app} support files remain preserved under gog-support",
                    ReadEntry(zip, "gog-support/9001001/appdata/config.ini") == "[UserAppData]");
                Probe.Check("start.bat is generated alongside materialized configs",
                    zip.GetEntry("start.bat") is not null);
            }

            // Simulate an existing pre-fix backup (ContentRevision = 2, ZIP built without materialized
            // root support files). A normal download (NO --force) must detect it as needing refresh,
            // rebuild it while reusing unchanged entries via ArchiveCache, and commit ContentRevision 3.
            var gameDirectory = Path.Combine(root, game.DirectoryName);
            var preFixArchive = Path.Combine(gameDirectory, "pre-fix.zip");
            BuildPreFixZip(result.ArchivePath!, preFixArchive, excludeRootSupport: true);
            File.Delete(result.ArchivePath!);
            var stale = (await BackupManifest.LoadAsync(gameDirectory))!;
            stale.Platforms[GamePlatform.Windows] = stale.Platforms[GamePlatform.Windows] with
            {
                ContentRevision = 2,
                ArchiveName = "pre-fix.zip",
                ArchiveSize = new FileInfo(preFixArchive).Length,
            };
            await stale.SaveAsync(gameDirectory);

            var commonBefore = (await ArchiveMetadata.LoadAsync(gameDirectory))!;
            Probe.Check("pre-fix revision-2 Windows backup with gog-support/ requires refresh in both GOG and unified metadata",
                stale.Platforms[GamePlatform.Windows].RequiresContentRefresh(GamePlatform.Windows)
                && commonBefore.Platforms[GameOs.Windows].NeedsRefresh);

            var transfersBefore = fixture.ChunkTransfers;
            var refreshed = await downloader.RunAsync(game, options with { Force = false, Reuse = true });
            Probe.Check("normal download (without --force) rebuilds the stale archive and reuses cached depot chunks",
                refreshed.Outcome == DownloadOutcome.Completed
                && fixture.ChunkTransfers == transfersBefore);

            var updated = (await BackupManifest.LoadAsync(gameDirectory))!;
            var commonAfter = (await ArchiveMetadata.LoadAsync(gameDirectory))!;
            Probe.Check("rebuilt archive records ContentRevision 3 and clears NeedsRefresh",
                updated.Platforms[GamePlatform.Windows].ContentRevision == PlatformBackup.CurrentContentRevision
                && !updated.Platforms[GamePlatform.Windows].RequiresContentRefresh(GamePlatform.Windows)
                && !commonAfter.Platforms[GameOs.Windows].NeedsRefresh);

            using (var zip = ZipFile.OpenRead(refreshed.ArchivePath!))
            {
                Probe.Check("rebuilt archive now has KEEPER.cfg, DATA/TEXT.DAT, SOUND/DIG.INI, dosboxDK.conf, and cloud_saves/",
                    ReadEntry(zip, "KEEPER.cfg") == "INSTALL_PATH=d:\\keeper\\"
                    && ReadEntry(zip, "DATA/TEXT.DAT") == "TEXT_DATA"
                    && ReadEntry(zip, "SOUND/DIG.INI") == "SOUND_CFG"
                    && ReadEntry(zip, "dosboxDK.conf") == "imgmount d game.inst -t iso"
                    && zip.GetEntry("cloud_saves/") is not null);
            }

            Probe.Check("subsequent normal download skips the refreshed archive as AlreadyDone",
                (await downloader.RunAsync(game, options)).Outcome == DownloadOutcome.AlreadyDone);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckNestedAppSupportLayoutAndRefreshAsync()
    {
        Probe.Group("Galaxy depot nested support/app layout without script and automatic refresh");
        var root = Probe.ScratchDirectory();
        try
        {
            using var fixture = new NestedAppSupportDepotFixture();
            using var http = new HttpClient(fixture);
            var downloader = new GameDownloader(new(http), new(http, http, new(0)), http);
            var game = new LibraryEntry
            {
                Id = 1207664593,
                Slug = "city_builder",
                Title = "City Builder",
                Platforms = new()
                {
                    [GamePlatform.Windows] = new()
                    {
                        Depot = new("build-sc", 2, "1.1", "https://fixture.invalid/repository"),
                        Dlcs = [],
                    },
                },
            };
            var options = new DownloadOptions
            {
                OutputRoot = root,
                StagingRoot = Path.Combine(root, "staging"),
                Platform = GamePlatform.Windows,
                Language = "en",
                WriteLauncher = false,
                MaxCompressionThreads = 2,
            };

            var first = await downloader.RunAsync(game, options);
            Probe.Check("scriptless depot with nested support/app completes",
                first.Outcome == DownloadOutcome.Completed && first.ArchivePath is not null);
            using (var zip = ZipFile.OpenRead(first.ArchivePath!))
            {
                Probe.Check("nested {supportDir}/app files materialize to matching root and subfolder paths",
                    ReadEntry(zip, "Graphics Rules.sgr") == "RULES"
                    && ReadEntry(zip, "Apps/Game.ini") == "INI_DATA");
                Probe.Check("{supportDir}/userdocs stays only under gog-support without polluting {app}",
                    zip.GetEntry("Regions/map.dat") is null
                    && ReadEntry(zip, "gog-support/1207664593/userdocs/Regions/map.dat") == "MAP");
            }

            // Downgrade ContentRevision to 1 and verify normal download refreshes it via ArchiveCache.
            var gameDirectory = Path.Combine(root, game.DirectoryName);
            var manifest = (await BackupManifest.LoadAsync(gameDirectory))!;
            manifest.Platforms[GamePlatform.Windows] = manifest.Platforms[GamePlatform.Windows] with { ContentRevision = 1 };
            await manifest.SaveAsync(gameDirectory);

            var transfersBefore = fixture.ChunkTransfers;
            var rebuilt = await downloader.RunAsync(game, options with { Force = false, Reuse = true });
            Probe.Check("normal download refreshes revision-1 support backup reusing cached chunks",
                rebuilt.Outcome == DownloadOutcome.Completed
                && fixture.ChunkTransfers == transfersBefore);
            Probe.Check("next normal download returns AlreadyDone",
                (await downloader.RunAsync(game, options)).Outcome == DownloadOutcome.AlreadyDone);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckUnaffectedWindowsBackupAsync()
    {
        Probe.Group("Unaffected Windows backups without support files stay current");
        var root = Probe.ScratchDirectory();
        try
        {
            var gameDir = Path.Combine(root, "plain_game");
            Directory.CreateDirectory(gameDir);
            File.WriteAllText(Path.Combine(gameDir, "plain.zip"), "x");
            await new BackupManifest
            {
                GameId = 9001,
                Slug = "plain_game",
                Title = "Plain Game",
                Platforms = new()
                {
                    [GamePlatform.Windows] = new()
                    {
                        ContentRevision = 2,
                        BuildId = "b9001",
                        Language = "en",
                        ArchiveName = "plain.zip",
                        ArchiveSize = 1,
                        InstalledSize = 1,
                        Files = new() { ["game.exe"] = new("abc", 1) },
                    },
                },
            }.SaveAsync(gameDir);

            var manifest = (await BackupManifest.LoadAsync(gameDir))!;
            var common = (await ArchiveMetadata.LoadAsync(gameDir))!;
            Probe.Check("revision-2 Windows depot without gog-support or script needs no rebuild",
                !manifest.Platforms[GamePlatform.Windows].RequiresContentRefresh(GamePlatform.Windows, gameDir)
                && !common.Platforms[GameOs.Windows].NeedsRefresh);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckEmptyFilesRefreshAsync()
    {
        Probe.Group("Empty Files map still refreshes when the recorded zip has support layout files");
        var root = Probe.ScratchDirectory();
        try
        {
            var supportDir = Path.Combine(root, "stranded");
            Directory.CreateDirectory(supportDir);
            var supportZip = Path.Combine(supportDir, "game.zip");
            using (var zip = ZipFile.Open(supportZip, ZipArchiveMode.Create))
            {
                zip.CreateEntry("game.exe");
                zip.CreateEntry("gog-support/77/app/game.cfg");
            }

            await new BackupManifest
            {
                GameId = 9002,
                Slug = "stranded",
                Title = "Stranded Support",
                Platforms = new()
                {
                    [GamePlatform.Windows] = new()
                    {
                        ContentRevision = 2,
                        BuildId = "b9002",
                        Language = "en",
                        ArchiveName = "game.zip",
                        ArchiveSize = new FileInfo(supportZip).Length,
                        InstalledSize = 1,
                        Files = [],
                    },
                },
            }.SaveAsync(supportDir);

            var stranded = (await BackupManifest.LoadAsync(supportDir))!;
            var strandedCommon = (await ArchiveMetadata.LoadAsync(supportDir))!;
            Probe.Check("empty Files still refreshes when the recorded zip contains gog-support",
                stranded.Platforms[GamePlatform.Windows].RequiresContentRefresh(GamePlatform.Windows, supportDir)
                && strandedCommon.Platforms[GameOs.Windows].NeedsRefresh);

            var plainDir = Path.Combine(root, "plain_empty");
            Directory.CreateDirectory(plainDir);
            var plainZip = Path.Combine(plainDir, "game.zip");
            using (var zip = ZipFile.Open(plainZip, ZipArchiveMode.Create))
                zip.CreateEntry("game.exe");

            await new BackupManifest
            {
                GameId = 9003,
                Slug = "plain_empty",
                Title = "Plain Empty Files",
                Platforms = new()
                {
                    [GamePlatform.Windows] = new()
                    {
                        ContentRevision = 2,
                        BuildId = "b9003",
                        Language = "en",
                        ArchiveName = "game.zip",
                        ArchiveSize = new FileInfo(plainZip).Length,
                        InstalledSize = 1,
                        Files = [],
                    },
                },
            }.SaveAsync(plainDir);

            var plain = (await BackupManifest.LoadAsync(plainDir))!;
            var plainCommon = (await ArchiveMetadata.LoadAsync(plainDir))!;
            Probe.Check("empty Files does not refresh a recorded zip without support files or scripts",
                !plain.Platforms[GamePlatform.Windows].RequiresContentRefresh(GamePlatform.Windows, plainDir)
                && !plainCommon.Platforms[GameOs.Windows].NeedsRefresh);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckInnoExtractorLayoutsAsync()
    {
        Probe.Group("Inno Setup extraction preserves GOG game root and materializes __support files");
        var root = Probe.ScratchDirectory();
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            var bin = Path.Combine(root, "bin");
            Directory.CreateDirectory(bin);
            Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + oldPath);
            var executable = Path.Combine(bin, "innoextract");
            var stage = Path.Combine(root, "stage");
            var scratch = Path.Combine(root, "scratch");

            // 1. Galaxy-format Inno Setup installer: game files at scratch root, icons/empty dirs
            //    in scratch/app, support files in scratch/__support, bookkeeping in __redist/commonappdata/tmp.
            await ScriptAsync(executable, """
                mkdir -p "$6/Data" "$6/app/DATA/SAVEGAME" "$6/__support/app" "$6/__support/save/data" "$6/__support/appdata"
                mkdir -p "$6/__redist/ISI" "$6/commonappdata/GOG" "$6/tmp"
                mkdir -p "$6/userdocs/MyGame" "$6/userappdata/GOG" "$6/localappdata/Temp" "$6/app/userdocs"
                printf 'REAL_GAME' > "$6/KEEPER.EXE"
                printf 'DATA_BYTES' > "$6/Data/levels.dat"
                printf 'ICO' > "$6/app/goggame-9001001.ico"
                printf 'STALE_EXE' > "$6/app/KEEPER.EXE"
                printf 'mount d game.inst' > "$6/__support/app/dosboxDK.conf"
                printf 'INSTALL_PATH=d:\keeper\' > "$6/__support/save/keeper.cfg"
                printf 'TEXT' > "$6/__support/save/data/TEXT.DAT"
                printf '[User]' > "$6/__support/appdata/config.ini"
                printf 'REDIST' > "$6/__redist/ISI/scriptinterpreter.exe"
                printf 'UNINST' > "$6/commonappdata/GOG/uninstall.dll"
                printf 'TMP' > "$6/tmp/temp.bin"
                printf 'DOCS' > "$6/userdocs/MyGame/save.dat"
                printf 'APPDATA' > "$6/userappdata/GOG/config.ini"
                printf 'LOCAL' > "$6/localappdata/Temp/cache.bin"
                printf 'APPDOCS' > "$6/app/userdocs/note.txt"
                cat > "$6/goggame-9001001.script" <<'JSON'
                {
                  "productId": "9001001",
                  "actions": [
                    {
                      "name": "Create cloud_saves",
                      "languages": ["*"],
                      "install": {
                        "action": "savePath",
                        "arguments": {
                          "savePath": "{app}/cloud_saves",
                          "type": "folder"
                        }
                      }
                    },
                    {
                      "name": "Copy app support",
                      "languages": ["*"],
                      "install": {
                        "action": "supportData",
                        "arguments": {
                          "source": "{supportDir}/app",
                          "target": "{app}",
                          "type": "folder",
                          "overwrite": false
                        }
                      }
                    },
                    {
                      "name": "Copy save wildcard",
                      "languages": ["en-US"],
                      "install": {
                        "action": "supportData",
                        "arguments": {
                          "source": "{supportDir}/save/*",
                          "target": "{app}",
                          "type": "folder",
                          "overwrite": false
                        }
                      }
                    },
                    {
                      "name": "UserAppData config",
                      "languages": ["*"],
                      "install": {
                        "action": "supportData",
                        "arguments": {
                          "source": "{supportDir}/appdata/config.ini",
                          "target": "{userappdata}/GOG/Game/config.ini",
                          "type": "file",
                          "overwrite": false
                        }
                      }
                    }
                  ]
                }
                JSON
                """);

            await InnoSetupExtractor.ExtractAsync("setup.exe", stage, scratch, default, "en");
            Probe.Check("Galaxy-format Inno: root game files are preserved even when scratch/app exists",
                File.Exists(Path.Combine(stage, "KEEPER.EXE"))
                && File.ReadAllText(Path.Combine(stage, "KEEPER.EXE")) == "REAL_GAME"
                && File.ReadAllText(Path.Combine(stage, "Data", "levels.dat")) == "DATA_BYTES");
            Probe.Check("Galaxy-format Inno: scratch/app files and empty subdirs merge without case duplicates",
                File.Exists(Path.Combine(stage, "goggame-9001001.ico"))
                && Directory.Exists(Path.Combine(stage, "Data", "SAVEGAME"))
                && !Directory.Exists(Path.Combine(stage, "DATA")));
            Probe.Check("Galaxy-format Inno: supportData wildcard and savePath populate game root",
                File.ReadAllText(Path.Combine(stage, "keeper.cfg")) == "INSTALL_PATH=d:\\keeper\\"
                && File.ReadAllText(Path.Combine(stage, "Data", "TEXT.DAT")) == "TEXT"
                && File.ReadAllText(Path.Combine(stage, "dosboxDK.conf")) == "mount d game.inst"
                && Directory.Exists(Path.Combine(stage, "cloud_saves")));
            Probe.Check("Galaxy-format Inno: non-{app} targets and installer bookkeeping directories stay out of staging",
                !File.Exists(Path.Combine(stage, "config.ini"))
                && !Directory.Exists(Path.Combine(stage, "__support"))
                && !Directory.Exists(Path.Combine(stage, "__redist"))
                && !Directory.Exists(Path.Combine(stage, "commonappdata"))
                && !Directory.Exists(Path.Combine(stage, "tmp")));
            Probe.Check("Galaxy-format Inno: userdocs, userappdata and localappdata stay out of staging",
                !Directory.Exists(Path.Combine(stage, "userdocs"))
                && !Directory.Exists(Path.Combine(stage, "userappdata"))
                && !Directory.Exists(Path.Combine(stage, "localappdata")));

            // 2. Classic Inno Setup installer with scratch/app/__support/app and undirected __support/save (no script).
            await ScriptAsync(executable, """
                mkdir -p "$6/app/__support/app" "$6/app/__support/save" "$6/app/__redist" "$6/commonappdata"
                printf 'GAME' > "$6/app/game.exe"
                printf 'CD=D:' > "$6/app/__support/app/game.cfg"
                printf 'SAVE0' > "$6/app/__support/save/init.gam"
                printf 'VC' > "$6/app/__redist/vcredist.exe"
                printf 'INFO' > "$6/commonappdata/unins.dat"
                """);
            await InnoSetupExtractor.ExtractAsync("setup.exe", stage, scratch, default);
            Probe.Check("Classic Inno (app/__support): __support/app lands at game root while undirected save and bookkeeping are omitted",
                File.ReadAllText(Path.Combine(stage, "game.exe")) == "GAME"
                && File.ReadAllText(Path.Combine(stage, "game.cfg")) == "CD=D:"
                && !File.Exists(Path.Combine(stage, "init.gam"))
                && !Directory.Exists(Path.Combine(stage, "__support"))
                && !Directory.Exists(Path.Combine(stage, "__redist"))
                && !Directory.Exists(Path.Combine(stage, "commonappdata")));

            // 3. Classic Inno Setup installer with scratch/app + sibling scratch/__support/app (no script).
            await ScriptAsync(executable, """
                mkdir -p "$6/app" "$6/__support/app"
                printf 'GAME2' > "$6/app/game.exe"
                printf 'CFG2' > "$6/__support/app/game.cfg"
                """);
            await InnoSetupExtractor.ExtractAsync("setup.exe", stage, scratch, default);
            Probe.Check("Classic Inno (sibling __support): cfg file is promoted to game root",
                File.ReadAllText(Path.Combine(stage, "game.exe")) == "GAME2"
                && File.ReadAllText(Path.Combine(stage, "game.cfg")) == "CFG2"
                && !Directory.Exists(Path.Combine(stage, "__support")));

            // 4. Flat Inno Setup installer (no app/) with scratch/__support/app + __redist.
            await ScriptAsync(executable, """
                mkdir -p "$6/__support/app" "$6/__redist"
                printf 'FLAT' > "$6/game.exe"
                printf 'FLAT_CFG' > "$6/__support/app/game.cfg"
                printf 'DX' > "$6/__redist/dxsetup.exe"
                """);
            await InnoSetupExtractor.ExtractAsync("setup.exe", stage, scratch, default);
            Probe.Check("Flat Inno (no app/): cfg file is promoted to game root instead of staying in __support/",
                File.ReadAllText(Path.Combine(stage, "game.exe")) == "FLAT"
                && File.ReadAllText(Path.Combine(stage, "game.cfg")) == "FLAT_CFG"
                && !Directory.Exists(Path.Combine(stage, "__support"))
                && !Directory.Exists(Path.Combine(stage, "__redist")));

            // 5. Two products and two __support trees must not apply one product's script to the other.
            await ScriptAsync(executable, """
                mkdir -p "$6/__support/app" "$6/app/__support/app"
                printf 'BASE' > "$6/game.exe"
                printf 'BASECFG' > "$6/__support/app/base.cfg"
                printf 'DLCCFG' > "$6/app/__support/app/dlc.cfg"
                cat > "$6/goggame-11.script" <<'JSON'
                {
                  "productId": 11,
                  "actions": [{
                    "languages": ["*"],
                    "install": {
                      "action": "supportData",
                      "arguments": {
                        "source": "{supportDir}/app",
                        "target": "{app}/from11",
                        "type": "folder",
                        "overwrite": true
                      }
                    }
                  }]
                }
                JSON
                cat > "$6/goggame-22.script" <<'JSON'
                {
                  "productId": "22",
                  "actions": [{
                    "languages": ["*"],
                    "install": {
                      "action": "supportData",
                      "arguments": {
                        "source": "{supportDir}/app",
                        "target": "{app}/from22",
                        "type": "folder",
                        "overwrite": true
                      }
                    }
                  }]
                }
                JSON
                """);
            await InnoSetupExtractor.ExtractAsync("setup.exe", stage, scratch, default);
            Probe.Check("Inno support application does not apply one product script to another product tree",
                !Directory.Exists(Path.Combine(stage, "from11"))
                && !Directory.Exists(Path.Combine(stage, "from22")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
            Directory.Delete(root, recursive: true);
        }
    }

    private static void BuildPreFixZip(string sourceZip, string targetZip, bool excludeRootSupport)
    {
        using var input = ZipFile.OpenRead(sourceZip);
        using var output = ZipFile.Open(targetZip, ZipArchiveMode.Create);
        foreach (var entry in input.Entries)
        {
            if (excludeRootSupport && entry.FullName is "KEEPER.cfg" or "dosboxDK.conf" or "lang.cfg"
                or "DATA/TEXT.DAT" or "SOUND/DIG.INI" or "cloud_saves/")
                continue;
            if (excludeRootSupport && entry.FullName.Equals("override.ini", StringComparison.OrdinalIgnoreCase))
            {
                var orig = output.CreateEntry("OVERRIDE.INI");
                using var writer = new StreamWriter(orig.Open());
                writer.Write("OLD_OVERRIDE");
                continue;
            }
            var copy = output.CreateEntry(entry.FullName);
            if (entry.FullName.EndsWith('/')) continue;
            using var s = entry.Open();
            using var d = copy.Open();
            s.CopyTo(d);
        }
    }

    private static string? ReadEntry(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path);
        if (entry is null) return null;
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private static async Task ScriptAsync(string path, string body)
    {
        await File.WriteAllTextAsync(path, "#!/bin/sh\nset -e\n" + body);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private sealed class DosboxSupportDepotFixture : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _chunks = new(StringComparer.OrdinalIgnoreCase);

        public int ChunkTransfers { get; private set; }

        private const string ScriptJson = """
            {
              "productId": "9001001",
              "actions": [
                {
                  "name": "Create cloud saves dir",
                  "languages": ["*"],
                  "install": {
                    "action": "savePath",
                    "arguments": {
                      "savePath": "{app}/cloud_saves",
                      "type": "folder"
                    }
                  }
                },
                {
                  "name": "Copy DOSBox conf",
                  "languages": ["*"],
                  "install": {
                    "action": "supportData",
                    "arguments": {
                      "source": "{supportDir}/app",
                      "target": "{app}",
                      "type": "folder",
                      "overwrite": false
                    }
                  }
                },
                {
                  "name": "Copy save wildcard",
                  "languages": ["*"],
                  "install": {
                    "action": "supportData",
                    "arguments": {
                      "source": "{supportDir}/save/*",
                      "target": "{app}",
                      "type": "folder",
                      "overwrite": false
                    }
                  }
                },
                {
                  "name": "English cfg",
                  "languages": ["en-US"],
                  "install": {
                    "action": "supportData",
                    "arguments": {
                      "source": "{supportDir}/lang/en/lang.cfg",
                      "target": "{app}/lang.cfg",
                      "type": "file",
                      "overwrite": true
                    }
                  }
                },
                {
                  "name": "German cfg",
                  "languages": ["de-DE"],
                  "install": {
                    "action": "supportData",
                    "arguments": {
                      "source": "{supportDir}/lang/de/lang.cfg",
                      "target": "{app}/lang.cfg",
                      "type": "file",
                      "overwrite": true
                    }
                  }
                },
                {
                  "name": "No-clobber exe",
                  "languages": ["*"],
                  "install": {
                    "action": "supportData",
                    "arguments": {
                      "source": "{supportDir}/override/fake.exe",
                      "target": "{app}/KEEPER.EXE",
                      "type": "file",
                      "overwrite": false
                    }
                  }
                },
                {
                  "name": "Overwrite ini",
                  "languages": ["*"],
                  "install": {
                    "action": "supportData",
                    "arguments": {
                      "source": "{supportDir}/override/override.ini",
                      "target": "{app}/override.ini",
                      "type": "file",
                      "overwrite": true
                    }
                  }
                },
                {
                  "name": "UserAppData config",
                  "languages": ["*"],
                  "install": {
                    "action": "supportData",
                    "arguments": {
                      "source": "{supportDir}/appdata/config.ini",
                      "target": "{userappdata}/GOG/Game/config.ini",
                      "type": "file",
                      "overwrite": false
                    }
                  }
                },
                {
                  "name": "Traversal target",
                  "languages": ["*"],
                  "install": {
                    "action": "supportData",
                    "arguments": {
                      "source": "{supportDir}/save/KEEPER.cfg",
                      "target": "{app}/../escape.cfg",
                      "type": "file",
                      "overwrite": true
                    }
                  }
                }
              ]
            }
            """;

        private const string InfoJson = """
            {
              "playTasks": [
                { "path": "KEEPER.EXE", "isPrimary": true, "type": "FileTask" }
              ]
            }
            """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/user/data/games")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { owned = new[] { 9001001 } }), Encoding.UTF8, "application/json"),
                });

            if (path == "/repository")
                return Task.FromResult(ZlibJson(new
                {
                    baseProductId = "9001001",
                    products = new[] { new { productId = "9001001", name = "Synthetic DOSBox Layout" } },
                    depots = new object[]
                    {
                        new { productId = "9001001", languages = new[] { "*" }, manifest = "base-manifest", size = 100L, compressedSize = 100L },
                        new { productId = "9001001", languages = new[] { "*" }, manifest = "support-manifest", size = 100L, compressedSize = 100L },
                    },
                }));

            if (path.EndsWith("base-manifest"))
                return Task.FromResult(ZlibJson(new
                {
                    depot = new
                    {
                        items = new object[]
                        {
                            FileItem("KEEPER.EXE", "REAL_EXE", support: false),
                            FileItem("DATA/LEVELS.DAT", "LEVEL_DATA", support: false),
                            FileItem("SOUND/SFX.DAT", "SFX_DATA", support: false),
                            FileItem("OVERRIDE.INI", "OLD_OVERRIDE", support: false),
                            FileItem("goggame-9001001.info", InfoJson, support: false),
                            FileItem("goggame-9001001.script", ScriptJson, support: false),
                        },
                    },
                }));

            if (path.EndsWith("support-manifest"))
                return Task.FromResult(ZlibJson(new
                {
                    depot = new
                    {
                        items = new object[]
                        {
                            FileItem("app/dosboxDK.conf", "imgmount d game.inst -t iso", support: true),
                            FileItem("save/KEEPER.cfg", "INSTALL_PATH=d:\\keeper\\", support: true),
                            FileItem("save/data/TEXT.DAT", "TEXT_DATA", support: true),
                            FileItem("save/sound/DIG.INI", "SOUND_CFG", support: true),
                            FileItem("override/fake.exe", "CLOBBER_EXE", support: true),
                            FileItem("override/override.ini", "NEW_OVERRIDE", support: true),
                            FileItem("lang/en/lang.cfg", "LANGUAGE=ENG", support: true),
                            FileItem("lang/de/lang.cfg", "LANGUAGE=DEU", support: true),
                            FileItem("appdata/config.ini", "[UserAppData]", support: true),
                        },
                    },
                }));

            if (path.EndsWith("/secure_link"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        urls = new[] { new { url_format = "https://fixture.invalid{path}", parameters = new { path = "/cdn" } } },
                    }), Encoding.UTF8, "application/json"),
                });

            if (path.StartsWith("/cdn/"))
            {
                var hash = path.Split('/')[^1];
                ChunkTransfers++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(_chunks[hash]),
                });
            }

            throw new InvalidOperationException("Unexpected fixture request: " + path);
        }

        private object FileItem(string path, string content, bool support)
        {
            var raw = Encoding.UTF8.GetBytes(content);
            var compressed = Zlib(raw);
            var hash = Convert.ToHexStringLower(MD5.HashData(compressed));
            var rawHash = Convert.ToHexStringLower(MD5.HashData(raw));
            _chunks[hash] = compressed;
            return new
            {
                type = "DepotFile",
                path,
                md5 = rawHash,
                flags = support ? new[] { "support" } : Array.Empty<string>(),
                chunks = new[] { new { compressedMd5 = hash, md5 = rawHash, size = raw.LongLength, compressedSize = compressed.LongLength } },
            };
        }

        private static HttpResponseMessage ZlibJson(object value) => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Zlib(JsonSerializer.SerializeToUtf8Bytes(value))),
        };

        private static byte[] Zlib(byte[] data)
        {
            using var output = new MemoryStream();
            using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(data);
            return output.ToArray();
        }
    }

    private sealed class NestedAppSupportDepotFixture : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _chunks = new(StringComparer.OrdinalIgnoreCase);

        public int ChunkTransfers { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/user/data/games")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { owned = new[] { 1207664593 } }), Encoding.UTF8, "application/json"),
                });

            if (path == "/repository")
                return Task.FromResult(ZlibJson(new
                {
                    baseProductId = "1207664593",
                    products = new[] { new { productId = "1207664593", name = "City Builder" } },
                    depots = new object[]
                    {
                        new { productId = "1207664593", languages = new[] { "*" }, manifest = "sc-base", size = 100L, compressedSize = 100L },
                        new { productId = "1207664593", languages = new[] { "*" }, manifest = "sc-support", size = 100L, compressedSize = 100L },
                    },
                }));

            if (path.EndsWith("sc-base"))
                return Task.FromResult(ZlibJson(new
                {
                    depot = new
                    {
                        items = new object[]
                        {
                            FileItem("Apps/CityBuilder.exe", "EXE", support: false),
                        },
                    },
                }));

            if (path.EndsWith("sc-support"))
                return Task.FromResult(ZlibJson(new
                {
                    depot = new
                    {
                        items = new object[]
                        {
                            FileItem("app/Graphics Rules.sgr", "RULES", support: true),
                            FileItem("app/Apps/Game.ini", "INI_DATA", support: true),
                            FileItem("userdocs/Regions/map.dat", "MAP", support: true),
                        },
                    },
                }));

            if (path.EndsWith("/secure_link"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        urls = new[] { new { url_format = "https://fixture.invalid{path}", parameters = new { path = "/cdn" } } },
                    }), Encoding.UTF8, "application/json"),
                });

            if (path.StartsWith("/cdn/"))
            {
                var hash = path.Split('/')[^1];
                ChunkTransfers++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(_chunks[hash]),
                });
            }

            throw new InvalidOperationException("Unexpected fixture request: " + path);
        }

        private object FileItem(string path, string content, bool support)
        {
            var raw = Encoding.UTF8.GetBytes(content);
            var compressed = Zlib(raw);
            var hash = Convert.ToHexStringLower(MD5.HashData(compressed));
            var rawHash = Convert.ToHexStringLower(MD5.HashData(raw));
            _chunks[hash] = compressed;
            return new
            {
                type = "DepotFile",
                path,
                md5 = rawHash,
                flags = support ? new[] { "support" } : Array.Empty<string>(),
                chunks = new[] { new { compressedMd5 = hash, md5 = rawHash, size = raw.LongLength, compressedSize = compressed.LongLength } },
            };
        }

        private static HttpResponseMessage ZlibJson(object value) => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Zlib(JsonSerializer.SerializeToUtf8Bytes(value))),
        };

        private static byte[] Zlib(byte[] data)
        {
            using var output = new MemoryStream();
            using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(data);
            return output.ToArray();
        }
    }
}
