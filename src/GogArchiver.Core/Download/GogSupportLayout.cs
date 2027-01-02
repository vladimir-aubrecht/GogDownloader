using System.Globalization;
using System.IO.Compression;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameArchiver.Core;
using GogArchiver.Core.Content;

namespace GogArchiver.Core.Download;

/// <summary>
/// Materializes GOG support files and `{app}` save directories into the portable game root
/// (`{app}`), following `goggame-*.script` `supportData`, `savePath` and `{app}` `setIni`
/// instructions and falling back to ungoverned `{supportDir}/app` when no script directs it.
///
/// Both GOG Windows sources separate runtime config and initial writable files from the main game
/// files: Galaxy depots tag them as `support` (staged under `gog-support/{productId}/`), and
/// Inno Setup installers unpack them under `__support/`. Without applying `{app}`-targeted
/// instructions, portable ZIPs leave required `.cfg`/`.conf`/`.ini` and initial save data in a
/// subdirectory instead of the game folder.
/// </summary>
internal static class GogSupportLayout
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const string AppPlaceholder = "{app}";
    private const string SupportDirPlaceholder = "{supportDir}";
    private const string SupportSubdirectory = "gog-support";
    private const string AllSubdirsMarker = "*";
    private static readonly string[] FallbackAppSubdirectories = ["app"];

    /// <summary>
    /// True when a Windows Galaxy depot entry indicates the backup may contain GOG support files
    /// or install scripts whose `{app}` layout requires content revision 3.
    /// </summary>
    internal static bool AffectsWindowsBackup(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        if (normalized.StartsWith(SupportSubdirectory + "/", StringComparison.OrdinalIgnoreCase))
            return true;
        var fileName = Path.GetFileName(normalized);
        return fileName.StartsWith("goggame-", StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".script", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Inspects the metadata-recorded archive for support files or install scripts. Used only
    /// when the recorded `Files` map is empty, so a hand-edited inventory cannot be overridden
    /// by zip contents and a missing `Files` map still notices stranded support files.
    /// </summary>
    internal static bool RecordedArchiveHasSupportLayout(string gameDirectory, string archiveName)
    {
        try
        {
            var path = ArchivePaths.Within(gameDirectory, archiveName);
            if (!File.Exists(path)) return false;
            using var zip = ZipFile.OpenRead(path);
            return zip.Entries.Any(entry => AffectsWindowsBackup(entry.FullName));
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Applies `goggame-*.script` `supportData`, `savePath` and `{app}` `setIni` actions for a
    /// Galaxy depot download. Source files stay under `gog-support/{productId}/` so non-`{app}`
    /// files (such as `{userappdata}` / `{userdocs}` configs) and `ArchiveCache` reuse remain intact.
    /// </summary>
    internal static async Task ApplyDepotSupportAsync(
        string staging, string language, string? primaryProductId, CancellationToken ct)
    {
        var supportRoot = Path.Combine(staging, SupportSubdirectory);
        var governedByProduct = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var loaded = new List<(GogInstallScript Script, string? SupportDirectory, string? ProductId)>();

        foreach (var scriptPath in FindScripts(staging, primaryProductId))
        {
            ct.ThrowIfCancellationRequested();
            var script = await TryReadScriptAsync(scriptPath, ct);
            if (script is null) continue;

            var productId = ResolveProductId(script, scriptPath);
            string? supportDirectory = null;
            if (productId is not null)
            {
                var candidate = Path.Combine(supportRoot, productId);
                if (Directory.Exists(candidate) && !IsReparsePoint(candidate))
                    supportDirectory = candidate;
            }

            loaded.Add((script, supportDirectory, productId));
            var governed = productId is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : GetOrCreateSet(governedByProduct, productId);
            await ApplyScriptAsync(script, staging, supportDirectory, language, governed, ScriptPass.Copies, ct);
        }

        if (Directory.Exists(supportRoot) && !IsReparsePoint(supportRoot))
        {
            foreach (var productDirectory in Directory.EnumerateDirectories(supportRoot)
                         .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                if (IsReparsePoint(productDirectory)) continue;
                var productId = Path.GetFileName(productDirectory);
                governedByProduct.TryGetValue(productId, out var governed);
                await ApplyFallbackSubdirectoriesAsync(productDirectory, staging, governed, ct);
            }
        }

        foreach (var (script, supportDirectory, _) in loaded)
            await ApplyScriptAsync(script, staging, supportDirectory, language, governedSubdirs: null, ScriptPass.SetIni, ct);
    }

    /// <summary>
    /// Applies `goggame-*.script` `supportData`, `savePath` and `{app}` `setIni` actions for an
    /// Inno Setup extraction, reading `{supportDir}` from the `__support` directory that belongs
    /// to the same product id.
    /// </summary>
    internal static async Task ApplyInnoSupportAsync(
        string staging, IReadOnlyList<string> supportDirectories, string language, CancellationToken ct)
    {
        var existingSupportDirs = supportDirectories
            .Where(d => Directory.Exists(d) && !IsReparsePoint(d))
            .ToList();
        var loaded = new List<(GogInstallScript Script, string ScriptPath, string? ProductId)>();
        foreach (var scriptPath in FindScripts(staging, primaryProductId: null))
        {
            ct.ThrowIfCancellationRequested();
            var script = await TryReadScriptAsync(scriptPath, ct);
            if (script is null) continue;
            loaded.Add((script, scriptPath, ResolveProductId(script, scriptPath)));
        }

        var productIds = loaded.Select(s => s.ProductId).Where(id => id is not null).Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var supportByProduct = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var unownedSupport = new List<string>();
        foreach (var supportDirectory in existingSupportDirs)
        {
            var owner = InferInnoSupportProduct(supportDirectory, productIds);
            if (owner is null) unownedSupport.Add(supportDirectory);
            else GetOrCreateList(supportByProduct, owner).Add(supportDirectory);
        }

        var governedByProduct = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (script, _, productId) in loaded)
        {
            var dirs = productId is not null && supportByProduct.TryGetValue(productId, out var owned)
                ? owned
                : [];
            var governed = productId is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : GetOrCreateSet(governedByProduct, productId);

            if (dirs.Count == 0)
            {
                await ApplyScriptAsync(script, staging, supportDirectory: null, language, governed, ScriptPass.Copies, ct);
                continue;
            }

            foreach (var supportDirectory in dirs)
                await ApplyScriptAsync(script, staging, supportDirectory, language, governed, ScriptPass.Copies, ct);
        }

        foreach (var (productId, dirs) in supportByProduct)
        {
            governedByProduct.TryGetValue(productId, out var governed);
            foreach (var supportDirectory in dirs)
                await ApplyFallbackSubdirectoriesAsync(supportDirectory, staging, governed, ct);
        }

        foreach (var supportDirectory in unownedSupport)
            await ApplyFallbackSubdirectoriesAsync(supportDirectory, staging, governed: null, ct);

        foreach (var (script, _, productId) in loaded)
        {
            var dirs = productId is not null && supportByProduct.TryGetValue(productId, out var owned)
                ? owned
                : [];
            if (dirs.Count == 0)
            {
                await ApplyScriptAsync(script, staging, supportDirectory: null, language, governedSubdirs: null, ScriptPass.SetIni, ct);
                continue;
            }

            foreach (var supportDirectory in dirs)
                await ApplyScriptAsync(script, staging, supportDirectory, language, governedSubdirs: null, ScriptPass.SetIni, ct);
        }
    }

    /// <summary>
    /// Moves or merges <paramref name="sourceDirectory"/> into <paramref name="staging"/>,
    /// matching existing directory and file names case-insensitively so Linux hosts do not
    /// create case-duplicate Windows trees.
    /// </summary>
    internal static void MergeDirectoryIntoStaging(
        string sourceDirectory,
        string staging,
        bool overwrite,
        Func<string, bool>? skipTopLevelDirectory,
        CancellationToken ct)
    {
        if (!Directory.Exists(sourceDirectory) || IsReparsePoint(sourceDirectory)) return;
        Directory.CreateDirectory(staging);
        MergeDirectoryCore(sourceDirectory, staging, overwrite, skipTopLevelDirectory, isTopLevel: true, ct);
    }

    private static async Task ApplyFallbackSubdirectoriesAsync(
        string supportDirectory, string staging, HashSet<string>? governed, CancellationToken ct)
    {
        if (governed?.Contains(AllSubdirsMarker) == true) return;

        foreach (var subdir in FallbackAppSubdirectories)
        {
            ct.ThrowIfCancellationRequested();
            if (governed?.Contains(subdir) == true) continue;

            if (TryResolveExistingPath(supportDirectory, [subdir], out var sourceDir)
                && Directory.Exists(sourceDir) && !IsReparsePoint(sourceDir))
                await CopyDirectoryAsync(sourceDir, staging, overwrite: false, ct);
        }
    }

    private static void MergeDirectoryCore(
        string sourceDirectory,
        string destinationDirectory,
        bool overwrite,
        Func<string, bool>? skipTopLevelDirectory,
        bool isTopLevel,
        CancellationToken ct)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(sourceDirectory)
                     .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (IsReparsePoint(entry)) continue;

            var name = Path.GetFileName(entry);
            if (Directory.Exists(entry))
            {
                if (isTopLevel && skipTopLevelDirectory is not null && skipTopLevelDirectory(name))
                    continue;

                var existing = FindExistingEntry(destinationDirectory, name);
                if (existing is null)
                {
                    var target = Path.Combine(destinationDirectory, name);
                    if (!ContainsReparsePoint(entry))
                    {
                        Directory.Move(entry, target);
                        continue;
                    }
                    Directory.CreateDirectory(target);
                    MergeDirectoryCore(entry, target, overwrite, skipTopLevelDirectory: null, isTopLevel: false, ct);
                }
                else if (Directory.Exists(existing) && !IsReparsePoint(existing))
                {
                    MergeDirectoryCore(entry, existing, overwrite, skipTopLevelDirectory: null, isTopLevel: false, ct);
                }
            }
            else if (File.Exists(entry))
            {
                var existing = FindExistingEntry(destinationDirectory, name);
                if (existing is not null)
                {
                    if (!overwrite || Directory.Exists(existing) || IsReparsePoint(existing)) continue;
                    File.Delete(existing);
                }

                File.Move(entry, Path.Combine(destinationDirectory, name), overwrite: true);
            }
        }
    }

    private enum ScriptPass { Copies, SetIni }

    private static async Task ApplyScriptAsync(
        GogInstallScript script,
        string staging,
        string? supportDirectory,
        string language,
        HashSet<string>? governedSubdirs,
        ScriptPass pass,
        CancellationToken ct)
    {
        if (script.Actions is null) return;

        foreach (var action in script.Actions)
        {
            ct.ThrowIfCancellationRequested();
            var install = action.Install;
            if (install is null || install.Arguments is null) continue;

            var args = install.Arguments;
            if (string.Equals(install.Action, "supportData", StringComparison.OrdinalIgnoreCase)
                && governedSubdirs is not null
                && supportDirectory is not null
                && !string.IsNullOrWhiteSpace(args.Source)
                && TryParsePlaceholder(args.Source, SupportDirPlaceholder, out var sourceCheck, out _))
            {
                if (sourceCheck.Length == 0 || HasWildcard(sourceCheck[0]))
                    governedSubdirs.Add(AllSubdirsMarker);
                else
                    governedSubdirs.Add(sourceCheck[0]);
            }

            if (!MatchesLanguage(action.Languages, language) || !MatchesOsBitness(action.OsBitness))
                continue;

            if (pass == ScriptPass.SetIni)
            {
                if (string.Equals(install.Action, "setIni", StringComparison.OrdinalIgnoreCase))
                    ApplySetIni(staging, args);
                continue;
            }

            if (string.Equals(install.Action, "savePath", StringComparison.OrdinalIgnoreCase))
            {
                var rawPath = FirstNonBlank(args.SavePath, args.Target, args.Path);
                if (!string.IsNullOrWhiteSpace(rawPath)
                    && !string.Equals(args.Type?.Trim(), "file", StringComparison.OrdinalIgnoreCase)
                    && TryParsePlaceholder(rawPath, AppPlaceholder, out var saveSegments, out _)
                    && saveSegments.Length > 0 && !saveSegments.Any(HasWildcard))
                    EnsureDirectoryWithin(staging, saveSegments);
                continue;
            }

            if (!string.Equals(install.Action, "supportData", StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.IsNullOrWhiteSpace(args.Target)
                || !TryParsePlaceholder(args.Target, AppPlaceholder, out var targetSegments, out var targetTrailingSlash)
                || targetSegments.Any(HasWildcard))
                continue;

            var overwrite = ReadBool(args.Overwrite);
            var type = args.Type?.Trim();

            if (string.IsNullOrWhiteSpace(args.Source))
            {
                if (string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase) && targetSegments.Length > 0)
                    EnsureDirectoryWithin(staging, targetSegments);
                continue;
            }

            if (!TryParseSourceSpec(args.Source, staging, supportDirectory, out var sourceRoot, out var sourceSegments))
                continue;

            if (sourceSegments.Length > 0 && HasWildcard(sourceSegments[^1]))
            {
                if (sourceSegments.Take(sourceSegments.Length - 1).Any(HasWildcard)) continue;
                await ApplyWildcardCopyAsync(
                    sourceRoot, sourceSegments[..^1], sourceSegments[^1],
                    staging, targetSegments, type, overwrite, ct);
                continue;
            }

            if (sourceSegments.Any(HasWildcard)
                || !TryResolveExistingPath(sourceRoot, sourceSegments, out var sourcePath))
                continue;

            var isFolder = string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase)
                || (string.IsNullOrEmpty(type) && Directory.Exists(sourcePath));

            if (isFolder)
            {
                if (!Directory.Exists(sourcePath) || IsReparsePoint(sourcePath)) continue;
                var targetDir = EnsureDirectoryWithin(staging, targetSegments);
                if (targetDir is not null)
                    await CopyDirectoryAsync(sourcePath, targetDir, overwrite, ct);
            }
            else
            {
                if (!File.Exists(sourcePath) || IsReparsePoint(sourcePath)) continue;
                var fileSegments = targetSegments;
                if (fileSegments.Length == 0 || targetTrailingSlash
                    || (TryResolveExistingPath(staging, fileSegments, out var existingTarget) && Directory.Exists(existingTarget)))
                    fileSegments = [.. fileSegments, Path.GetFileName(sourcePath)];

                await CopyFileIntoTargetAsync(sourcePath, staging, fileSegments, overwrite, ct);
            }
        }
    }

    private static void ApplySetIni(string staging, GogSupportDataArguments args)
    {
        var filename = FirstNonBlank(args.Filename, args.Path, args.Target);
        var section = args.Section?.Trim();
        var key = FirstNonBlank(args.KeyName, args.Key);
        var value = args.KeyValue ?? args.Value;
        if (string.IsNullOrWhiteSpace(filename) || string.IsNullOrWhiteSpace(section)
            || string.IsNullOrWhiteSpace(key) || value is null)
            return;

        if (!TryParsePlaceholder(filename, AppPlaceholder, out var segments, out var trailing)
            || segments.Length == 0 || trailing || segments.Any(HasWildcard))
            return;

        if (!TryExpandPortableValue(value, out var expanded))
            return;

        if (!TryResolveExistingPath(staging, segments, out var iniPath)
            || !File.Exists(iniPath) || IsReparsePoint(iniPath))
            return;

        var utf8 = ReadBool(args.Utf8);
        var encoding = utf8 ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false) : Encoding.Latin1;
        string text;
        try { text = File.ReadAllText(iniPath, encoding); }
        catch (IOException) { return; }

        var updated = SetIniValue(text, section, key, expanded);
        var temp = iniPath + $".{Guid.NewGuid():N}.tmp";
        var committed = false;
        try
        {
            File.WriteAllText(temp, updated, encoding);
            File.Move(temp, iniPath, overwrite: true);
            committed = true;
        }
        catch (IOException)
        {
        }
        finally
        {
            if (!committed && File.Exists(temp))
                try { File.Delete(temp); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Portable archives have no stable install path, so `{app}` in an INI value becomes `.`.
    /// Values that still name `{userdocs}` or another unresolved placeholder are left unchanged.
    /// </summary>
    private static bool TryExpandPortableValue(string raw, out string expanded)
    {
        expanded = raw;
        var value = raw;
        var index = 0;
        while (index < value.Length)
        {
            var start = value.IndexOf(AppPlaceholder, index, StringComparison.OrdinalIgnoreCase);
            if (start < 0) break;
            var after = start + AppPlaceholder.Length;
            var replacement = ".";
            if (after < value.Length && value[after] is '/' or '\\')
                replacement = ".";
            value = value[..start] + replacement + value[after..];
            index = start + replacement.Length;
        }

        if (value.Contains('{') || value.Contains('}')) return false;
        expanded = value.Replace('/', '\\');
        return true;
    }

    private static string SetIniValue(string text, string section, string key, string value)
    {
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n"
            : text.Contains('\n') ? "\n" : "\r\n";
        var lines = text.Length == 0 ? [] : text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);

        var header = "[" + section + "]";
        var start = lines.FindIndex(line => line.Trim().Equals(header, StringComparison.OrdinalIgnoreCase));
        if (start < 0)
        {
            if (lines.Count > 0 && lines[^1].Length > 0) lines.Add("");
            lines.Add(header);
            lines.Add(key + "=" + value);
            return string.Join(newline, lines) + newline;
        }

        var end = lines.Count;
        for (var i = start + 1; i < lines.Count; i++)
        {
            if (lines[i].TrimStart().StartsWith('['))
            {
                end = i;
                break;
            }
        }

        for (var i = start + 1; i < end; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith(';') || trimmed.StartsWith('#')) continue;
            var split = trimmed.IndexOf('=');
            if (split <= 0) continue;
            if (trimmed[..split].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = key + "=" + value;
                return string.Join(newline, lines) + newline;
            }
        }

        var insert = end;
        while (insert > start + 1 && lines[insert - 1].Trim().Length == 0) insert--;
        lines.Insert(insert, key + "=" + value);
        return string.Join(newline, lines) + newline;
    }

    private static async Task ApplyWildcardCopyAsync(
        string sourceRoot,
        string[] parentSegments,
        string pattern,
        string staging,
        string[] targetSegments,
        string? type,
        bool overwrite,
        CancellationToken ct)
    {
        if (!TryResolveExistingPath(sourceRoot, parentSegments, out var sourceParent)
            || !Directory.Exists(sourceParent) || IsReparsePoint(sourceParent))
            return;

        var targetDir = EnsureDirectoryWithin(staging, targetSegments);
        if (targetDir is null) return;

        var filesOnly = string.Equals(type, "file", StringComparison.OrdinalIgnoreCase);

        foreach (var entry in Directory.EnumerateFileSystemEntries(sourceParent)
                     .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (IsReparsePoint(entry)) continue;

            var name = Path.GetFileName(entry);
            if (!FileSystemName.MatchesWin32Expression(pattern, name, ignoreCase: true)) continue;

            if (Directory.Exists(entry))
            {
                if (filesOnly) continue;
                var existing = FindExistingEntry(targetDir, name);
                if (existing is not null && !Directory.Exists(existing)) continue;
                var targetSubdir = existing ?? Path.Combine(targetDir, name);
                if (existing is not null && IsReparsePoint(existing)) continue;
                await CopyDirectoryAsync(entry, targetSubdir, overwrite, ct);
            }
            else if (File.Exists(entry))
            {
                await CopyFileToDirectoryAsync(entry, targetDir, name, overwrite, ct);
            }
        }
    }

    private static bool TryParseSourceSpec(
        string rawSource, string staging, string? supportDirectory, out string root, out string[] segments)
    {
        root = "";
        segments = [];

        if (TryParsePlaceholder(rawSource, SupportDirPlaceholder, out var supportSegments, out _))
        {
            if (supportDirectory is null) return false;
            root = supportDirectory;
            segments = supportSegments;
            return true;
        }

        if (TryParsePlaceholder(rawSource, AppPlaceholder, out var appSegments, out _))
        {
            root = staging;
            segments = appSegments;
            return true;
        }

        return false;
    }

    private static async Task CopyDirectoryAsync(
        string sourceDirectory, string destinationDirectory, bool overwrite, CancellationToken ct)
    {
        Directory.CreateDirectory(destinationDirectory);

        foreach (var entry in Directory.EnumerateFileSystemEntries(sourceDirectory)
                     .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (IsReparsePoint(entry)) continue;

            var name = Path.GetFileName(entry);
            if (Directory.Exists(entry))
            {
                var existing = FindExistingEntry(destinationDirectory, name);
                if (existing is not null && !Directory.Exists(existing)) continue;
                var targetSubdir = existing ?? Path.Combine(destinationDirectory, name);
                if (existing is not null && IsReparsePoint(existing)) continue;
                await CopyDirectoryAsync(entry, targetSubdir, overwrite, ct);
            }
            else if (File.Exists(entry))
            {
                await CopyFileToDirectoryAsync(entry, destinationDirectory, name, overwrite, ct);
            }
        }
    }

    private static async Task CopyFileIntoTargetAsync(
        string sourceFile, string staging, string[] targetSegments, bool overwrite, CancellationToken ct)
    {
        if (targetSegments.Length == 0) return;

        var parentDir = targetSegments.Length == 1
            ? staging
            : EnsureDirectoryWithin(staging, targetSegments[..^1]);
        if (parentDir is null) return;

        await CopyFileToDirectoryAsync(sourceFile, parentDir, targetSegments[^1], overwrite, ct);
    }

    private static async Task CopyFileToDirectoryAsync(
        string sourceFile, string destinationDirectory, string fileName, bool overwrite, CancellationToken ct)
    {
        var existing = FindExistingEntry(destinationDirectory, fileName);
        if (existing is not null)
        {
            if (!overwrite || Directory.Exists(existing) || IsReparsePoint(existing)) return;
            if (string.Equals(Path.GetFullPath(sourceFile), Path.GetFullPath(existing),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return;
        }

        var destination = Path.Combine(destinationDirectory, fileName);
        var temp = destination + $".{Guid.NewGuid():N}.tmp";
        var committed = false;
        try
        {
            await using (var source = File.OpenRead(sourceFile))
            await using (var target = File.Create(temp))
            {
                var buffer = new byte[1 << 16];
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
            }

            if (existing is not null && !string.Equals(existing, destination, StringComparison.Ordinal))
                File.Delete(existing);
            File.Move(temp, destination, overwrite: true);
            committed = true;
        }
        finally
        {
            if (!committed && File.Exists(temp))
                try { File.Delete(temp); } catch (IOException) { }
        }
    }

    private static string? EnsureDirectoryWithin(string root, IReadOnlyList<string> segments)
    {
        var current = Path.GetFullPath(root);
        if (IsReparsePoint(current)) return null;

        foreach (var segment in segments)
        {
            var existing = FindExistingEntry(current, segment);
            if (existing is not null)
            {
                if (!Directory.Exists(existing) || IsReparsePoint(existing)) return null;
                current = existing;
            }
            else
            {
                current = Path.Combine(current, segment);
                Directory.CreateDirectory(current);
            }
        }

        return current;
    }

    private static bool TryResolveExistingPath(string root, IReadOnlyList<string> segments, out string resolved)
    {
        resolved = "";
        var current = Path.GetFullPath(root);
        if (!Directory.Exists(current) || IsReparsePoint(current)) return false;

        foreach (var segment in segments)
        {
            if (!Directory.Exists(current)) return false;
            var match = FindExistingEntry(current, segment);
            if (match is null || IsReparsePoint(match)) return false;
            current = match;
        }

        resolved = current;
        return true;
    }

    private static string? FindExistingEntry(string directory, string name)
    {
        var exact = Path.Combine(directory, name);
        if (File.Exists(exact) || Directory.Exists(exact)) return exact;

        if (!Directory.Exists(directory)) return null;
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            if (string.Equals(Path.GetFileName(entry), name, StringComparison.OrdinalIgnoreCase))
                return entry;
        return null;
    }

    private static bool MatchesLanguage(List<string>? languages, string requested)
    {
        if (languages is null || languages.Count == 0) return true;

        var parsed = GogLanguage.Parse(requested);
        foreach (var raw in languages)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var tag = raw.Trim();
            if (tag == "*"
                || tag.Equals("Neutral", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("all", StringComparison.OrdinalIgnoreCase)
                || tag.Equals(requested, StringComparison.OrdinalIgnoreCase)
                || parsed?.Matches(tag) == true)
                return true;
        }

        return false;
    }

    private static bool MatchesOsBitness(JsonElement? osBitness)
    {
        if (osBitness is not { } value || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return true;

        var host = Environment.Is64BitOperatingSystem ? "64" : "32";
        return value.ValueKind switch
        {
            JsonValueKind.String => MatchesOsBitnessToken(value.GetString(), host),
            JsonValueKind.Number => MatchesOsBitnessToken(value.GetRawText(), host),
            JsonValueKind.Array => value.GetArrayLength() == 0
                || value.EnumerateArray().Any(item => item.ValueKind switch
                {
                    JsonValueKind.String => MatchesOsBitnessToken(item.GetString(), host),
                    JsonValueKind.Number => MatchesOsBitnessToken(item.GetRawText(), host),
                    _ => false,
                }),
            _ => true,
        };
    }

    private static bool MatchesOsBitnessToken(string? token, string host)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        var trimmed = token.Trim();
        return trimmed == "*"
            || trimmed.Equals(host, StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals(host + "bit", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParsePlaceholder(
        string raw, string placeholder, out string[] segments, out bool trailingSeparator)
    {
        segments = [];
        trailingSeparator = false;

        var trimmed = raw.Trim();
        if (trimmed.Equals(placeholder, StringComparison.OrdinalIgnoreCase))
        {
            trailingSeparator = true;
            return true;
        }

        if (!trimmed.StartsWith(placeholder, StringComparison.OrdinalIgnoreCase)
            || trimmed.Length <= placeholder.Length
            || trimmed[placeholder.Length] is not ('/' or '\\'))
            return false;

        var rest = trimmed[(placeholder.Length + 1)..];
        trailingSeparator = rest.Length == 0 || rest.EndsWith('/') || rest.EndsWith('\\');
        return TryParseRelativeSegments(rest, out segments);
    }

    private static bool TryParseRelativeSegments(string raw, out string[] segments)
    {
        segments = [];
        if (raw.Contains(':') || raw.Contains('\0')) return false;

        var normalized = raw.Replace('\\', '/');
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var clean = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part == ".") continue;
            if (part == "..") return false;
            clean.Add(part);
        }

        segments = [.. clean];
        return true;
    }

    private static bool HasWildcard(string segment) => segment.Contains('*') || segment.Contains('?');

    private static string? FirstNonBlank(params string?[] candidates) =>
        candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

    private static HashSet<string> GetOrCreateSet(Dictionary<string, HashSet<string>> map, string key)
    {
        if (!map.TryGetValue(key, out var set))
            map[key] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return set;
    }

    private static List<string> GetOrCreateList(Dictionary<string, List<string>> map, string key)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = [];
        return list;
    }

    private static string? InferInnoSupportProduct(string supportDirectory, IReadOnlyList<string> productIds)
    {
        var segments = Path.GetFullPath(supportDirectory)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var productId in productIds)
            if (segments.Any(segment => segment.Equals(productId, StringComparison.OrdinalIgnoreCase)))
                return productId;

        return productIds.Count == 1 ? productIds[0] : null;
    }

    private static List<string> FindScripts(string staging, string? primaryProductId)
    {
        if (!Directory.Exists(staging)) return [];

        var primaryName = primaryProductId is null ? null : $"goggame-{primaryProductId}.script";
        return Directory.EnumerateFiles(staging, "goggame-*.script", SearchOption.TopDirectoryOnly)
            .OrderBy(p => primaryName is not null
                && Path.GetFileName(p).Equals(primaryName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? ResolveProductId(GogInstallScript script, string scriptPath)
    {
        var candidate = script.ProductId?.Trim();
        if (string.IsNullOrEmpty(candidate))
        {
            var name = Path.GetFileName(scriptPath);
            const string prefix = "goggame-";
            const string suffix = ".script";
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && name.Length > prefix.Length + suffix.Length)
                candidate = name[prefix.Length..^suffix.Length];
        }

        if (string.IsNullOrEmpty(candidate)
            || candidate.Contains('/') || candidate.Contains('\\')
            || candidate.Contains(':') || candidate is "." or "..")
            return null;

        try { ArchivePaths.Relative(candidate); }
        catch (InvalidDataException) { return null; }

        return candidate;
    }

    private static async Task<GogInstallScript?> TryReadScriptAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<GogInstallScript>(stream, Json, ct);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ReadBool(JsonElement? element) => element switch
    {
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        { ValueKind: JsonValueKind.String } e when bool.TryParse(e.GetString(), out var b) => b,
        _ => false,
    };

    private static bool IsReparsePoint(string path)
    {
        if (new FileInfo(path).LinkTarget is not null) return true;
        return (File.Exists(path) || Directory.Exists(path))
               && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    private static bool ContainsReparsePoint(string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (IsReparsePoint(current)) return true;
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                if (IsReparsePoint(entry)) return true;
                if (Directory.Exists(entry)) pending.Push(entry);
            }
        }
        return false;
    }

    private sealed class ProductIdConverter : JsonConverter<string?>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString(),
                JsonTokenType.Number when reader.TryGetInt64(out var id) => id.ToString(CultureInfo.InvariantCulture),
                JsonTokenType.Null => null,
                _ => throw new JsonException("productId must be a string or number."),
            };

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
        {
            if (value is null) writer.WriteNullValue();
            else writer.WriteStringValue(value);
        }
    }

    private sealed record GogInstallScript
    {
        [JsonPropertyName("productId")]
        [JsonConverter(typeof(ProductIdConverter))]
        public string? ProductId { get; init; }
        [JsonPropertyName("actions")] public List<GogScriptAction>? Actions { get; init; }
    }

    private sealed record GogScriptAction
    {
        [JsonPropertyName("languages")] public List<string>? Languages { get; init; }
        [JsonPropertyName("osBitness")] public JsonElement? OsBitness { get; init; }
        [JsonPropertyName("install")] public GogScriptInstall? Install { get; init; }
    }

    private sealed record GogScriptInstall
    {
        [JsonPropertyName("action")] public string? Action { get; init; }
        [JsonPropertyName("arguments")] public GogSupportDataArguments? Arguments { get; init; }
    }

    private sealed record GogSupportDataArguments
    {
        [JsonPropertyName("source")] public string? Source { get; init; }
        [JsonPropertyName("target")] public string? Target { get; init; }
        [JsonPropertyName("savePath")] public string? SavePath { get; init; }
        [JsonPropertyName("path")] public string? Path { get; init; }
        [JsonPropertyName("type")] public string? Type { get; init; }
        [JsonPropertyName("overwrite")] public JsonElement? Overwrite { get; init; }
        [JsonPropertyName("filename")] public string? Filename { get; init; }
        [JsonPropertyName("section")] public string? Section { get; init; }
        [JsonPropertyName("keyName")] public string? KeyName { get; init; }
        [JsonPropertyName("key")] public string? Key { get; init; }
        [JsonPropertyName("keyValue")] public string? KeyValue { get; init; }
        [JsonPropertyName("value")] public string? Value { get; init; }
        [JsonPropertyName("utf8")] public JsonElement? Utf8 { get; init; }
    }
}
