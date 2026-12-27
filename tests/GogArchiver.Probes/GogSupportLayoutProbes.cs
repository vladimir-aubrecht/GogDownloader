using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GogArchiver.Core;
using GogArchiver.Core.Download;
using GogArchiver.Core.Library;

namespace GogArchiver.Probes;

public static class GogSupportLayoutProbes
{
    public static async Task RunAsync()
    {
        await CheckDirectScriptSemanticsAsync();
        await CheckDepotEndToEndAsync();
        if (!OperatingSystem.IsWindows())
            await CheckInnoExtractorLayoutsAsync();
    }

    private static async Task CheckDirectScriptSemanticsAsync()
    {
        Probe.Group("GOG supportData script semantics and fallback");
        var root = Probe.ScratchDirectory();
        try
        {
            // Case 1: Language-specific supportData under {supportDir}/app must NOT trigger
            // a blind fallback merge of sibling language folders.
            var staging = Path.Combine(root, "lang-stage");
            var support = Path.Combine(staging, "gog-support", "42");
            Directory.CreateDirectory(Path.Combine(support, "app", "en"));
            Directory.CreateDirectory(Path.Combine(support, "app", "de"));
            File.WriteAllText(Path.Combine(support, "app", "en", "game.cfg"), "LANG=EN");
            File.WriteAllText(Path.Combine(support, "app", "de", "game.cfg"), "LANG=DE");
            File.WriteAllText(Path.Combine(staging, "goggame-42.script"), """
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

            await GogSupportLayout.ApplyDepotSupportAsync(staging, "en", "42", default);
            Probe.Check("script selects only the requested language config",
                File.Exists(Path.Combine(staging, "game.cfg"))
                && File.ReadAllText(Path.Combine(staging, "game.cfg")) == "LANG=EN");
            Probe.Check("script-governed {supportDir}/app does not leak language subdirectories",
                !Directory.Exists(Path.Combine(staging, "en"))
                && !Directory.Exists(Path.Combine(staging, "de")));

            // Case 2: Registry-only script does not block fallback promotion of {supportDir}/app.
            var fallbackStage = Path.Combine(root, "fallback-stage");
            var fallbackSupport = Path.Combine(fallbackStage, "gog-support", "77");
            Directory.CreateDirectory(Path.Combine(fallbackSupport, "app"));
            File.WriteAllText(Path.Combine(fallbackStage, "existing.cfg"), "KEEP");
            File.WriteAllText(Path.Combine(fallbackSupport, "app", "existing.cfg"), "CLOBBER");
            File.WriteAllText(Path.Combine(fallbackSupport, "app", "dosbox.conf"), "mount d .");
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
            Probe.Check("ungoverned {supportDir}/app promotes missing config files to game root",
                File.Exists(Path.Combine(fallbackStage, "dosbox.conf"))
                && File.ReadAllText(Path.Combine(fallbackStage, "dosbox.conf")) == "mount d .");
            Probe.Check("ungoverned {supportDir}/app fallback does not overwrite existing game files",
                File.ReadAllText(Path.Combine(fallbackStage, "existing.cfg")) == "KEEP");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckDepotEndToEndAsync()
    {
        Probe.Group("Galaxy depot supportData materializes cfg files into portable archive root");
        var root = Probe.ScratchDirectory();
        try
        {
            using var fixture = new SupportDepotFixture();
            using var http = new HttpClient(fixture);
            var downloader = new GameDownloader(new(http), new(http, http, new(0)), http);
            var game = new LibraryEntry
            {
                Id = 1207658934,
                Slug = "dungeon_keeper_gold",
                Title = "Dungeon Keeper Gold",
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
            Probe.Check("depot download with supportData script completes and verifies",
                result.Outcome == DownloadOutcome.Completed && result.ArchivePath is not null);
            Probe.Check("path traversal target in script never writes outside staging",
                !File.Exists(Path.Combine(options.StagingDirectory, "escape.cfg"))
                && !File.Exists(Path.Combine(root, "escape.cfg")));

            using (var zip = ZipFile.OpenRead(result.ArchivePath!))
            {
                Probe.Check("KEEPER.CFG lands directly at the archive root (matching case-insensitively on Linux)",
                    ReadEntry(zip, "KEEPER.CFG") == "INSTALL_PATH=d:\\keeper\\");
                Probe.Check("dosboxDK.conf from {supportDir}/app lands directly at the archive root",
                    ReadEntry(zip, "dosboxDK.conf") == "imgmount d game.inst -t iso");
                Probe.Check("language-scoped supportData picks the English config",
                    ReadEntry(zip, "lang.cfg") == "LANGUAGE=ENG");
                Probe.Check("folder supportData without source creates empty target directory",
                    zip.GetEntry("cloud_saves/") is not null);
                Probe.Check("overwrite=false preserves existing base game file",
                    ReadEntry(zip, "KEEPER.EXE") == "REAL_EXE");
                Probe.Check("overwrite=true replaces existing file without case duplicates",
                    ReadEntry(zip, "override.ini") == "NEW_OVERRIDE"
                    && zip.Entries.Count(e => e.FullName.Equals("override.ini", StringComparison.OrdinalIgnoreCase)) == 1);
                Probe.Check("{userappdata} supportData target is not copied to archive root",
                    zip.GetEntry("config.ini") is null);
                Probe.Check("non-{app} support files remain preserved under gog-support",
                    ReadEntry(zip, "gog-support/1207658934/appdata/config.ini") == "[UserAppData]");
                Probe.Check("start.bat is still generated alongside materialized configs",
                    zip.GetEntry("start.bat") is not null);
            }

            Probe.Check("completed archive is recognized on a subsequent run",
                (await downloader.RunAsync(game, options)).Outcome == DownloadOutcome.AlreadyDone);

            var transfersBefore = fixture.ChunkTransfers;
            var rebuilt = await downloader.RunAsync(game, options with { Force = true, Reuse = true });
            Probe.Check("rebuilding with ArchiveCache reuse keeps materialized root configs intact",
                rebuilt.Outcome == DownloadOutcome.Completed
                && fixture.ChunkTransfers < transfersBefore + fixture.TotalChunks);
            using (var zip = ZipFile.OpenRead(rebuilt.ArchivePath!))
            {
                Probe.Check("reused archive still has KEEPER.CFG and dosboxDK.conf at root",
                    ReadEntry(zip, "KEEPER.CFG") == "INSTALL_PATH=d:\\keeper\\"
                    && ReadEntry(zip, "dosboxDK.conf") == "imgmount d game.inst -t iso");
            }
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
                mkdir -p "$6/Data" "$6/app/DATA/SAVEGAME" "$6/__support/app" "$6/__support/save" "$6/__support/appdata"
                mkdir -p "$6/__redist/ISI" "$6/commonappdata/GOG" "$6/tmp"
                printf 'REAL_GAME' > "$6/KEEPER.EXE"
                printf 'DATA_BYTES' > "$6/Data/levels.dat"
                printf 'ICO' > "$6/app/goggame-1207658934.ico"
                printf 'STALE_EXE' > "$6/app/KEEPER.EXE"
                printf 'mount d game.inst' > "$6/__support/app/dosboxDK.conf"
                printf 'INSTALL_PATH=d:\keeper\' > "$6/__support/save/keeper.cfg"
                printf '[User]' > "$6/__support/appdata/config.ini"
                printf 'REDIST' > "$6/__redist/ISI/scriptinterpreter.exe"
                printf 'UNINST' > "$6/commonappdata/GOG/uninstall.dll"
                printf 'TMP' > "$6/tmp/temp.bin"
                cat > "$6/goggame-1207658934.script" <<'JSON'
                {
                  "productId": "1207658934",
                  "actions": [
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
                      "name": "Copy KEEPER.CFG",
                      "languages": ["en-US"],
                      "install": {
                        "action": "supportData",
                        "arguments": {
                          "source": "{supportDir}/save/KEEPER.CFG",
                          "target": "{app}/KEEPER.CFG",
                          "type": "file",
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
                File.Exists(Path.Combine(stage, "goggame-1207658934.ico"))
                && Directory.Exists(Path.Combine(stage, "Data", "SAVEGAME"))
                && !Directory.Exists(Path.Combine(stage, "DATA")));
            Probe.Check("Galaxy-format Inno: supportData copies KEEPER.CFG and dosboxDK.conf directly to game root",
                File.Exists(Path.Combine(stage, "KEEPER.CFG"))
                && File.ReadAllText(Path.Combine(stage, "KEEPER.CFG")) == "INSTALL_PATH=d:\\keeper\\"
                && File.ReadAllText(Path.Combine(stage, "dosboxDK.conf")) == "mount d game.inst");
            Probe.Check("Galaxy-format Inno: non-{app} targets and installer bookkeeping directories stay out of staging",
                !File.Exists(Path.Combine(stage, "config.ini"))
                && !Directory.Exists(Path.Combine(stage, "__support"))
                && !Directory.Exists(Path.Combine(stage, "__redist"))
                && !Directory.Exists(Path.Combine(stage, "commonappdata"))
                && !Directory.Exists(Path.Combine(stage, "tmp")));

            // 2. Classic Inno Setup installer with scratch/app/__support/app/*.cfg (no script).
            await ScriptAsync(executable, """
                mkdir -p "$6/app/__support/app" "$6/app/__redist" "$6/commonappdata"
                printf 'GAME' > "$6/app/game.exe"
                printf 'CD=D:' > "$6/app/__support/app/game.cfg"
                printf 'VC' > "$6/app/__redist/vcredist.exe"
                printf 'INFO' > "$6/commonappdata/unins.dat"
                """);
            await InnoSetupExtractor.ExtractAsync("setup.exe", stage, scratch, default);
            Probe.Check("Classic Inno (app/__support): cfg file is promoted to game root and __support/__redist are omitted",
                File.ReadAllText(Path.Combine(stage, "game.exe")) == "GAME"
                && File.ReadAllText(Path.Combine(stage, "game.cfg")) == "CD=D:"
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
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
            Directory.Delete(root, recursive: true);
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

    private sealed class SupportDepotFixture : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _chunks = new(StringComparer.OrdinalIgnoreCase);

        public int ChunkTransfers { get; private set; }
        public int TotalChunks => _chunks.Count;

        private const string ScriptJson = """
            {
              "productId": "1207658934",
              "actions": [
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
                  "name": "Copy KEEPER.CFG",
                  "languages": ["*"],
                  "install": {
                    "action": "supportData",
                    "arguments": {
                      "source": "{supportDir}/save/KEEPER.CFG",
                      "target": "{app}/KEEPER.CFG",
                      "type": "file",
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
                  "name": "Create saves dir",
                  "languages": ["*"],
                  "install": {
                    "action": "supportData",
                    "arguments": {
                      "target": "{app}/cloud_saves",
                      "type": "folder"
                    }
                  }
                },
                {
                  "name": "No-clobber exe",
                  "languages": ["*"],
                  "install": {
                    "action": "supportData",
                    "arguments": {
                      "source": "{supportDir}/save/fake.exe",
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
                      "source": "{supportDir}/save/override.ini",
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
                      "source": "{supportDir}/save/keeper.cfg",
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
                    Content = new StringContent(JsonSerializer.Serialize(new { owned = new[] { 1207658934 } }), Encoding.UTF8, "application/json"),
                });

            if (path == "/repository")
                return Task.FromResult(ZlibJson(new
                {
                    baseProductId = "1207658934",
                    products = new[] { new { productId = "1207658934", name = "Dungeon Keeper Gold" } },
                    depots = new object[]
                    {
                        new { productId = "1207658934", languages = new[] { "*" }, manifest = "base-manifest", size = 100L, compressedSize = 100L },
                        new { productId = "1207658934", languages = new[] { "*" }, manifest = "support-manifest", size = 100L, compressedSize = 100L },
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
                            FileItem("OVERRIDE.INI", "OLD_OVERRIDE", support: false),
                            FileItem("goggame-1207658934.info", InfoJson, support: false),
                            FileItem("goggame-1207658934.script", ScriptJson, support: false),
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
                            FileItem("save/keeper.cfg", "INSTALL_PATH=d:\\keeper\\", support: true),
                            FileItem("save/fake.exe", "CLOBBER_EXE", support: true),
                            FileItem("save/override.ini", "NEW_OVERRIDE", support: true),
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
}
