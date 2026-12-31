using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.SongPacks;
using Tomlyn;
using Tomlyn.Model;

namespace DivaModManager.Batch
{
    internal static class BatchLocalRepair
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

        internal static Task<BatchResult> RunAsync(SongLibrary library, LibraryPack pack,
            IProgress<string> progress, CancellationToken token, string previousStep = null) =>
            Task.Run(() => RunCoreAsync(library, pack, progress, token, previousStep), token);

        private static async Task<BatchResult> RunCoreAsync(SongLibrary library, LibraryPack pack,
            IProgress<string> progress, CancellationToken token, string previousStep)
        {
            token.ThrowIfCancellationRequested();
            if (library == null || pack == null || !library.Packs.Contains(pack))
                return BatchResult.Review("曲包与本次检查不一致，请刷新曲库。");

            var writing = false;
            try
            {
                var checkCues = pack.Songs.Any(s => s.Has(SongConcern.Selection) &&
                    (s.Entry.PreviewStart.Length != 0 || s.Entry.PreviewLength.Length != 0));
                // With no include key the catalog still reads the root for management,
                // so an unmounted root can have songs but no UnmountedRoots entry.
                var checkMount = pack.UnmountedRoots.Count > 0 || !pack.Active && pack.Count > 0;
                if (!checkCues && !checkMount)
                    return BatchResult.Skip("没有需要自动调整的选歌时间或挂载目录。");

                var target = RepairTarget.Capture(library.Folder, pack.Root, token);
                if (previousStep != null)
                {
                    var journal = RepairJournal.Latest(target);
                    if (journal == null || journal.Record.Whole || !Paths.Equals(previousStep, journal.Backup) ||
                        journal.Record.After != target.Stamp)
                        return BatchResult.Review("补齐文件后目录或修复记录有变化，已停止后续修复。");
                }
                target.VerifyLibraryEntry(pack, token);
                RepairSelection selection = null;
                string message = null;
                if (checkCues)
                {
                    progress?.Report("正在核对各演唱版本的选歌时间…");
                    var cues = RepairCues.Options(pack, token).ToArray();
                    if (cues.Length > 0)
                    {
                        if (SongEditService.HasRepairCode(pack.Root))
                            return BatchResult.Review("本地曲包含插件或脚本，调整选歌时间前请手动核对。");
                        if (!library.VerifiedAudio && !Paths.Equals(library.VerifiedPack, pack.Root))
                            return BatchResult.Review("请先深度检查这个曲包，再自动调整选歌时间。");
                        selection = new RepairSelection(Cues: cues);
                        message = $"已调整 {cues.Length} 首歌的选歌时间。";
                    }
                }

                if (selection == null && checkMount)
                {
                    progress?.Report("正在确认漏挂目录和资源归属…");
                    var options = RepairMounts.Options(pack, token, out var warnings);
                    if (warnings.Length > 0)
                        return BatchResult.Review(warnings[0]);
                    if (options.Count == 0 && pack.UnmountedRoots.Count == 0)
                        return BatchResult.Skip("没有发现漏挂的曲库。");
                    if (options.Count != 1 || !options[0].Recommended)
                        return BatchResult.Review("没有唯一且明确的漏挂目录，请核对可选内容及启用设置。");
                    var mount = options[0];
                    CheckLayout(pack, mount, token);
                    var ids = mount.PvIds.ToHashSet();
                    var conflict = library.Songs.FirstOrDefault(s => s.Pack != pack && ids.Contains(s.Entry.PvId));
                    if (conflict != null)
                        return BatchResult.Review($"PV {conflict.Entry.PvId} 也出现在 {conflict.Pack.Folder}，请核对加载顺序。");
                    var files = CheckContents(pack, mount, progress, token);
                    // The target stamp protects the selected package. Other packages
                    // and the game's load order can change while waiting for the lock.
                    selection = new RepairSelection(Mounts: new[] { mount })
                    {
                        VerifyBeforeWrite = ct => CheckConflicts(target, mount, files, ct)
                    };
                    message = $"已挂载 {mount.Label}，包含 {mount.PvIds.Count} 首歌。";
                }

                if (selection == null)
                    return BatchResult.Skip("没有可安全调整的本地选歌时间。");

                progress?.Report($"正在复核并{selection.Action}…");
                token.ThrowIfCancellationRequested();
                writing = true;
                var result = await new SongEditService().ApplyRepairAsync(target, pack, selection, token);
                return result.Success ? BatchResult.Done(message, result.BackupPath)
                    : BatchResult.Fail(result.Message, result.BackupPath);
            }
            catch (Exception ex) when (ModLoader.IsConfigError(ex) || ex is InvalidOperationException)
            {
                token.ThrowIfCancellationRequested();
                return !writing || ex is InvalidDataException
                    ? BatchResult.Review(UserErrorMessage.From(ex))
                    : BatchResult.Fail(UserErrorMessage.From(ex));
            }
        }

        // The interactive repair window can offer optional subfolders. An unattended
        // repair only accepts a missing root include or a doubled package folder.
        private static void CheckLayout(LibraryPack pack, RepairMount mount, CancellationToken token)
        {
            var direct = Paths.Equals(pack.Root, mount.Root);
            if (pack.Active || pack.Songs.Any(s => s.Entry.ModEnabled) ||
                !direct && (pack.Songs.Count != 0 || !Paths.Equals(mount.Label, pack.Folder)))
                throw new InvalidDataException("已挂载其他曲目或目录归属不明确，请手动确认。");

            TomlTable CheckConfig(string root, bool missingInclude)
            {
                var path = Path.Combine(root, "config.toml");
                var config = new ModConfiguration(path);
                var text = File.ReadAllText(path);
                if (!config.Enabled || !Toml.TryToModel(text, out TomlTable values, out _) ||
                    values.Keys.Any(k => k is not ("name" or "author" or "version" or "description" or "enabled" or "include" or "dll")) ||
                    (missingInclude ? values.ContainsKey("include") : !config.ResourceIncludes.SequenceEqual(new[] { "." })))
                    throw new InvalidDataException("配置包含停用、指定挂载或其他规则，请按作者说明处理。");

                // A commented-out include or an optional/dependency hint is enough
                // to require an explicit choice, even for a same-name wrapper.
                var hints = new[] { "optional", "disabled", "dlc", "restore", "cut song", "alternative",
                    "requires", "dependenc", "conflict", "可选", "选装", "禁用", "停用", "依赖", "冲突", "オプション" };
                var metadata = Path.Combine(root, "mod.json");
                if (File.Exists(metadata) && new FileInfo(metadata).Length > 2 * 1024 * 1024)
                    throw new InvalidDataException("曲包信息文件过大，无法安全确认依赖。");
                var instructions = Path.GetFileName(root) + "\n" + text +
                    (File.Exists(metadata) ? "\n" + File.ReadAllText(metadata) : "");
                var comments = text.Split('\n').Where(line => line.Contains('#')).Select(line => line[(line.IndexOf('#') + 1)..]);
                if (comments.Any(note => note.Contains("include", StringComparison.OrdinalIgnoreCase) ||
                        note.Contains('\'') || note.Contains('"')) ||
                    DriveLink.LooksPartial(Path.GetFileName(root)) || DriveLink.LooksPartial(LocalSongPack.Value(values, "name")) ||
                    hints.Any(h => instructions.Contains(h, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("目录名、配置或注释可能含有可选内容或依赖说明，请手动确认。");
                return values;
            }

            var outer = CheckConfig(pack.Root, direct);
            if (!direct)
            {
                var inner = CheckConfig(mount.Root, false);
                foreach (var key in new[] { "name", "version", "author" })
                {
                    var left = LocalSongPack.Value(outer, key);
                    var right = LocalSongPack.Value(inner, key);
                    if (left != null && right != null && !Paths.Equals(left, right))
                    {
                        var field = key switch { "name" => "名称", "version" => "版本", _ => "作者" };
                        throw new InvalidDataException($"内外层的{field}不一致，请确认曲包及版本。");
                    }
                }
            }

            // RepairMounts already checks the selected content tree, but a double
            // wrapper also needs its outer directory checked for scripts and siblings.
            foreach (var root in new[] { pack.Root, mount.Root }.Distinct(Paths))
            {
                var onlyDirectory = Paths.Equals(root, mount.Root) ? Path.Combine(root, "rom") : mount.Root;
                foreach (var item in new DirectoryInfo(root).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (item is DirectoryInfo ? Paths.Equals(item.FullName, onlyDirectory) :
                        item.Name.ToLowerInvariant() is "config.toml" or "mod.json" ||
                        item.Extension.ToLowerInvariant() is ".md" or ".txt" or ".png" or ".jpg")
                        continue;
                    throw new InvalidDataException($"发现额外目录、插件或其他文件 {item.Name}，请手动核对。");
                }
            }
        }

        private static HashSet<string> CheckContents(LibraryPack pack, RepairMount mount,
            IProgress<string> progress, CancellationToken token)
        {
            var scan = SongCatalogService.ScanPackForPreview(mount.Root, token, directOnly: true);
            if (!scan.IsComplete || scan.Entries.Count != mount.PvIds.Count ||
                !scan.Entries.Select(e => e.PvId).OrderBy(id => id).SequenceEqual(mount.PvIds))
                throw new InvalidDataException("歌曲库读取不完整或存在重复、零散的 PV 声明。");

            var checks = new SongFileChecks();
            var songs = new List<LibrarySong>();
            var declared = new HashSet<string>(Paths);
            foreach (var entry in scan.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Format != SongFormat.Legacy || entry.IsSongPatch || entry.IsMega39PlusOfficialPvId ||
                    entry.PvId == 2119 || entry.HasInvalidOfficialChartOverride ||
                    entry.AutomaticRunStatus != SongRunStatus.Ready || String.IsNullOrWhiteSpace(entry.SongName) ||
                    entry.Difficulties.All(d => !d.ScriptExists || d.NormalizedName is "extreme" or "ex_extreme") ||
                    entry.Difficulties.Any(d => d.ScriptExists && !Paths.Equals(Path.GetExtension(d.ScriptPath), ".dsc")))
                    throw new InvalidDataException($"PV {entry.PvId} 可能覆盖官曲、缺少资源或需要其他插件。");

                var row = new LibrarySong(entry, pack) { Audio = PreviewAudioFile.FromSongs(new[] { entry }) };
                checks.Inspect(row);
                if (row.Has(SongConcern.Selection) ||
                    !entry.AlternateAudioPaths.Append(entry.AudioPath).ToHashSet(Paths).SetEquals(row.Audio.Select(f => f.Path)))
                    throw new InvalidDataException($"PV {entry.PvId} 的本地音频或谱面需要核对。");
                songs.Add(row);
                declared.Add(entry.AudioPath);
                declared.UnionWith(entry.AlternateAudioPaths);
                declared.UnionWith(entry.VideoPaths);
                declared.UnionWith(entry.Difficulties.Select(d => d.ScriptPath));
                declared.UnionWith(entry.ArtworkPaths);
                declared.UnionWith(entry.AdditionalParameterPaths);
            }

            var files = new HashSet<string>(Paths);
            var rom = Path.Combine(mount.Root, "rom");
            var database = Path.Combine(rom, "mod_pv_db.txt");
            // The catalog merges aliases and keeps the last assignment for a key.
            // A duplicate assignment is ambiguous for an automatic installation.
            var fields = new HashSet<string>(Paths);
            foreach (var line in File.ReadLines(database))
            {
                token.ThrowIfCancellationRequested();
                if (!Mega39PvDatabaseSyntax.TryParse(line, out var field))
                {
                    if (line.TrimStart().StartsWith("pv_", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("发现无法解析的 PV 声明，请先核对数据库。");
                    continue;
                }
                if (!fields.Add($"{field.PvId}.{field.Key}"))
                    throw new InvalidDataException($"PV {field.PvId} 重复声明了 {field.Key}。");
            }
            foreach (var path in Directory.EnumerateFiles(rom, "*", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                if (Paths.Equals(path, database))
                    continue;
                if (!declared.Contains(path))
                    throw new InvalidDataException($"无法确认 {Path.GetFileName(path)} 的归属，请核对额外资源或覆盖文件。");
                var relative = Path.GetRelativePath(mount.Root, path);
                if (SongCatalogService.IsGameStockMediaReference(relative, "script") ||
                    SongCatalogService.IsGameStockMediaReference(relative, "sound/song") ||
                    SongCatalogService.IsGameStockMediaReference(relative, "movie"))
                    throw new InvalidDataException($"文件 {relative} 可能替换官曲资源。");
                files.Add(relative);
                // The virtual resolver can use either movie format for one
                // reference. Reserve both spellings when checking overrides.
                if (Path.GetExtension(relative).ToLowerInvariant() is ".mp4" or ".usm")
                {
                    files.Add(Path.ChangeExtension(relative, ".usm"));
                    files.Add(Path.ChangeExtension(relative, ".mp4"));
                }
            }
            SongFileChecks.VerifyAudio(songs, token, progress);
            if (songs.Any(song => song.Has(SongConcern.Selection)))
                throw new InvalidDataException("待挂载曲包的选歌音频或试听时间异常，请先核对。");
            return files;
        }

        private static void CheckConflicts(RepairTarget target, RepairMount mount,
            HashSet<string> files, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(target.Parent, "config.toml");
            RepairTarget.Guard(target.Parent, path);
            if (Directory.Exists(path))
                throw new InvalidDataException("加载器配置路径无效，请先核对。");
            if (File.Exists(path))
            {
                var loader = new ModConfiguration(path);
                loader.CheckModsFolder(target.Mods);
                var priority = loader.Priority;
                if (!loader.Enabled || priority.Length > 0 && !priority.Any(name =>
                    Paths.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(name, target.Mods)), target.Root)))
                    throw new InvalidDataException("加载器已停用或当前方案未启用这个曲包。");
            }

            // Check the live content roots without full-library artwork or audio
            // decoding. The catalog snapshot cannot see newly installed packs.
            var ids = mount.PvIds.ToHashSet();
            var folders = files.Select(Path.GetDirectoryName).Distinct(Paths).ToArray();
            foreach (var root in SongCatalogService.GetMountedContentRoots(target.Mods))
            {
                token.ThrowIfCancellationRequested();
                if (Paths.Equals(root, mount.Root))
                    throw new InvalidDataException("该目录已被其他模组挂载。");
                var rom = Path.Combine(root, "rom");
                if (!Directory.Exists(rom))
                    continue;
                RepairTarget.Guard(target.Mods, rom);
                var current = SongCatalogService.ScanPackForPreview(root, token, directOnly: true);
                if (!current.IsComplete)
                    throw new InvalidDataException($"无法完整核对 {Path.GetFileName(root)} 的歌曲库。");
                foreach (var entry in current.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (ids.Contains(entry.PvId))
                        throw new InvalidDataException($"PV {entry.PvId} 也出现在 {entry.ModName}，请核对加载顺序。");
                    var references = entry.AlternateAudioReferences.Append(entry.AudioReference)
                        .Concat(entry.VideoReferences).Concat(entry.Difficulties.Select(d => d.ScriptReference));
                    if (references.Any(reference => files.Contains(reference.Trim().Replace('/', '\\').TrimStart('.', '\\'))))
                        throw new InvalidDataException($"待挂载的资源也被其他曲包的 PV {entry.PvId} 引用。");
                }

                // A resource-only mod can override a track without declaring a PV.
                foreach (var folder in folders)
                {
                    token.ThrowIfCancellationRequested();
                    var directory = Path.Combine(root, folder);
                    if (!Directory.Exists(directory))
                        continue;
                    SongEditService.ValidatePathUnderRoot(target.Mods, Path.Combine(directory, "_"));
                    foreach (var other in Directory.EnumerateFiles(directory))
                    {
                        token.ThrowIfCancellationRequested();
                        var relative = Path.GetRelativePath(root, other);
                        if (files.Contains(relative))
                            throw new InvalidDataException($"另一个挂载目录已提供 {relative}，请核对资源覆盖。");
                    }
                }
            }
        }
    }
}
