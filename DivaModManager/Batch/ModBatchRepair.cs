using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.Audio;
using DivaModManager.SongPacks;
using MikuMikuLibrary.Archives;
using MikuMikuLibrary.IO;

namespace DivaModManager.Batch
{
    // A folder saved by a previous install is a snapshot, not an authoritative
    // manifest. Require evidence of the *same* package before inferring a gap.
    internal static class ModBatchRepair
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private static readonly Regex Optional = new(
            @"(?:^|[^a-z])(?:disable|off|options?|alt(?:ernate|ernative)?|variants?|backup|bak|old|unused|ignored?|inactive|extras?|dlc)(?:$|[^a-z])|disabled|optional|禁用|停用|可选|可選|备份|備份|备用|備用|差分|無効|オプション",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        private static readonly Regex CommentedSetting = new(@"^\s*#\s*(?:include|dll|enabled)\s*=",
            RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

        private sealed record Identity(ModTransferPage Page, string Name, string Version, string Config,
            string Submitter, string Category, DateTime? Release, string Rom);
        private sealed record Gap(string Relative, string Source, string Hash, bool Empty);

        internal static Task<BatchResult> RunAsync(string mods, string folder, IProgress<string> progress,
            CancellationToken token) => Task.Run(() => Run(mods, folder, progress, token), token);

        private static BatchResult Run(string mods, string folder, IProgress<string> progress, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (!BatchGuard.IsFolderName(folder) || !Path.IsPathFullyQualified(mods) ||
                    Path.GetFullPath(mods).StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(mods).DriveType == DriveType.Network)
                    return BatchResult.Review("请在本机的模组目录中选择单个模组。");
                mods = ModTransferInstaller.ModsPath(mods);
                var root = Path.Combine(mods, folder);
                var parent = Path.GetDirectoryName(mods);
                var storage = Path.Combine(parent, ".DivaModManager-Backups", "Mods");
                progress?.Report("正在查找同名的本地备份…");
                var backups = Backups(mods, storage, folder, token);
                if (backups.Length == 0)
                    return BatchResult.Skip("没有此模组的本地完整备份。请从原发布页获取同版本完整包。");

                BatchGuard.CheckTarget(mods, folder, token);
                var identity = ReadIdentity(root);
                var sources = Match(identity, backups, token);
                if (sources.Length == 0)
                    return BatchResult.Skip($"没有与当前版本 {identity.Version} 一致的完整备份，已保留现有文件。");

                progress?.Report("正在比对同版本备份和本地资源…");
                var target = RepairTarget.Capture(mods, root, token);
                CheckEnabled(target);
                var gaps = Compare(target, identity, sources, token);
                if (gaps.Count == 0)
                    return BatchResult.Skip("未发现能从同版本备份补齐的缺失或空白资源。");
                progress?.Report($"正在复核并补齐 {gaps.Count} 个资源…");
                lock (ModTransferInstaller.CommitGate)
                    return Commit(target, identity, storage, sources, gaps, token);
            }
            catch (Exception ex) when (ModLoader.IsConfigError(ex) ||
                ex is JsonException or InvalidOperationException or RegexMatchTimeoutException)
            {
                token.ThrowIfCancellationRequested();
                return BatchResult.Review(UserErrorMessage.From(ex));
            }
        }

        private static BatchResult Commit(RepairTarget target, Identity identity, string storage,
            string[] sources, List<Gap> gaps, CancellationToken token)
        {
            var current = Backups(target.Mods, storage, target.Folder, token);
            BatchGuard.CheckTarget(target.Mods, target.Folder, token);
            if (target != RepairTarget.Capture(target.Mods, target.Root, token) || identity != ReadIdentity(target.Root) ||
                !sources.SequenceEqual(Match(identity, current, token)))
                return BatchResult.Review("模组或备份已变化，请刷新列表并重新检查。");

            // The source cannot change while the journal stages it. An existing
            // empty file can still be renamed for rollback, but not written to.
            var held = new List<FileStream>();
            var writing = false;
            try
            {
                foreach (var gap in gaps)
                {
                    token.ThrowIfCancellationRequested();
                    RepairTarget.Guard(sources[0], gap.Source);
                    held.Add(File.OpenRead(gap.Source));
                    ValidateResource(sources[0], gap.Source, token);
                    if (gap.Empty)
                    {
                        var dest = Path.Combine(target.Root, gap.Relative);
                        RepairTarget.Guard(target.Root, dest);
                        held.Add(File.Open(dest, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
                    }
                }
                if (!gaps.SequenceEqual(Compare(target, identity, sources, token)))
                    return BatchResult.Review("待修复文件或备份已有变化，请重新检查。");
                var assets = gaps.Select(g => new RepairAsset(g.Relative, g.Source, 0,
                    g.Empty ? "原资源为空" : "原资源缺失")).ToArray();
                CheckEnabled(target);
                BatchGuard.CheckGameStopped(target.Mods);
                writing = true;
                var journal = RepairJournal.ReplaceFiles(target, "补齐普通模组资源",
                    Array.Empty<ModConfiguration.Change>(), assets, sources[0], token);
                return BatchResult.Done($"已从同版本备份补齐 {assets.Length} 个资源，可撤销本次修复。", journal.Backup);
            }
            catch (Exception ex) when (writing && (ModLoader.IsConfigError(ex) || ex is InvalidOperationException))
            {
                return BatchResult.Fail("未能完成修复。" + UserErrorMessage.From(ex));
            }
            finally
            {
                foreach (var stream in held)
                    stream.Dispose();
            }
        }

        // Only probe <stamp>/<selected folder>. No walk through the library or
        // through unrelated packages, even if a backup does not exist.
        private static string[] Backups(string mods, string storage, string folder, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var parent = Directory.GetParent(mods);
            for (var d = parent; d != null; d = d.Parent)
                if (d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("游戏路径包含链接或联接点，无法安全修复。");
            RepairTarget.Guard(parent.FullName, Path.Combine(mods, folder));
            RepairTarget.Guard(parent.FullName, storage);
            if (storage.StartsWith(mods + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("备份目录不能位于模组目录中。");
            var result = new List<string>();
            if (Directory.Exists(storage))
            {
                foreach (var stamp in new DirectoryInfo(storage).EnumerateDirectories())
                {
                    token.ThrowIfCancellationRequested();
                    if ((stamp.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.Offline)) != 0 ||
                        IsOptional(stamp.Name))
                        continue;
                    var path = Path.Combine(stamp.FullName, folder);
                    RepairTarget.Guard(storage, path);
                    if (Directory.Exists(path))
                        result.Add(path);
                }
            }
            return result.OrderByDescending(p => p, StringComparer.Ordinal).ToArray();
        }

        private static void CheckEnabled(RepairTarget target)
        {
            var path = Path.Combine(target.Parent, "config.toml");
            RepairTarget.Guard(target.Parent, path);
            if (!File.Exists(path))
                return;
            var loader = new ModConfiguration(path);
            loader.CheckModsFolder(target.Mods);
            var order = loader.Priority;
            if (!loader.Enabled || order.Length > 0 && !order.Any(name =>
                Names.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(name, target.Mods)), target.Root)))
                throw new InvalidDataException("加载器未启用或此模组未列入加载顺序，请先核对启用状态。");
        }

        private static Identity ReadIdentity(string root, Identity expected = null)
        {
            var config = Path.Combine(root, "config.toml");
            var metadata = Path.Combine(root, "mod.json");
            RepairTarget.Guard(root, config);
            RepairTarget.Guard(root, metadata);
            if (!File.Exists(config) || !File.Exists(metadata))
                throw new InvalidDataException("缺少模组配置或发布页记录，无法确认备份来源和版本。");
            var item = ModUpdater.ReadCandidate(root);
            if (item.Page == null || item.Page.Type is not ("Mod" or "DMA" or "Sound" or "Skin" or "Gui" or
                    "Model" or "Gamefile" or "Texture" or "Effect" or "Sprite") || !item.Page.IsDiva && item.Metadata.id is > 0)
                throw new InvalidDataException("无法确认唯一的 GameBanana 或 Diva 云盘模组发布页。");
            var category = item.Metadata.cat?.Trim().ToLowerInvariant() ?? "";
            if (category.Contains("song") || category.Contains("difficult") || category.Contains("plugin") ||
                category is "cover" or "covers" or "曲包" or "歌曲" or "插件")
                throw new InvalidDataException("曲包和插件不能使用普通模组的资源修复。");
            var model = ModTransferInstaller.ValidateConfig(root, out var settings);
            if (!model.TryGetValue("name", out var name) || name is not string title ||
                String.IsNullOrWhiteSpace(title) || !settings.Version.Any(Char.IsAsciiDigit))
                throw new InvalidDataException("配置中缺少明确的模组名称或版本，无法判断是否为同一版本。");
            if (expected != null)
            {
                if (item.Page != expected.Page || title != expected.Name)
                    throw new InvalidDataException("同名备份的发布页或模组名称不一致，请核对来源。");
                // Older releases may have had entirely different mounts and
                // switches. Do not inspect or mix their resources into this one.
                if (settings.Version != expected.Version)
                    return null;
            }
            var includes = settings.ResourceIncludes;
            if (!settings.Enabled || includes.Length != 1 ||
                model.Keys.Any(key => key is not ("name" or "author" or "description" or "version" or "enabled" or "include" or "dll")) ||
                IsOptional(title) || IsOptional(Path.GetFileName(root)) || CommentedSetting.IsMatch(File.ReadAllText(config)))
                throw new InvalidDataException("模组已停用，或包含可选内容、补丁或自定义设置，请手动核对。");
            var mount = Path.TrimEndingDirectorySeparator(includes[0]);
            if (mount != "." && (!BatchGuard.IsFolderName(mount) || IsOptional(mount)))
                throw new InvalidDataException("资源目录不明确或包含可选内容，已保留当前设置。");
            return new Identity(item.Page, title, settings.Version, settings.ContentStamp, item.Metadata.submitter, category,
                item.Metadata.lastupdate is DateTime date ? ModUpdater.Utc(date) : null,
                mount == "." ? "rom" : Path.Combine(mount, "rom"));
        }

        private static string[] Match(Identity identity, string[] backups, CancellationToken token)
        {
            var sources = new List<string>();
            foreach (var backup in backups)
            {
                token.ThrowIfCancellationRequested();
                var saved = ReadIdentity(backup, identity);
                if (saved == null)
                    continue;
                if (saved != identity)
                    throw new InvalidDataException("同版本备份的发布者、更新日期或配置不一致，无法确认是同一份资源。");
                sources.Add(backup);
            }
            return sources.ToArray();
        }

        private static bool IsOptional(string name) => name.StartsWith('.') ||
            Optional.IsMatch(name) || DriveLink.LooksPartial(name);

        private static Dictionary<string, FileInfo> Inventory(string root, string rom, CancellationToken token)
        {
            var files = new Dictionary<string, FileInfo>(Names);
            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(root));
            while (pending.TryPop(out var directory))
            {
                token.ThrowIfCancellationRequested();
                RepairTarget.Guard(root, directory.FullName);
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    var path = Path.GetRelativePath(root, entry.FullName);
                    if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Hidden |
                            FileAttributes.System)) != 0 || !BatchGuard.IsFolderName(entry.Name) || IsOptional(entry.Name))
                        throw new InvalidDataException($"发现链接、隐藏或可选内容，请手动核对。{path}");
                    var resource = path.StartsWith(rom + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                    if (entry is DirectoryInfo sub)
                    {
                        if (!resource && !Names.Equals(path, rom) && !Names.Equals(path, Path.GetDirectoryName(rom)))
                            throw new InvalidDataException($"存在未挂载的目录，无法排除可选资源。{path}");
                        pending.Push(sub);
                        continue;
                    }
                    var name = entry.Name.ToLowerInvariant();
                    var suffix = entry.Extension.ToLowerInvariant();
                    if (ModTransferInstaller.IsProgram(name) || suffix is ".dsc" or ".usm" or ".mp4" ||
                        name is "mod_pv_db.txt" or "mod_nc_pv_db.txt" or "nc_db.toml" ||
                        name.StartsWith("spr_sel_pv", StringComparison.Ordinal) || name.StartsWith("pv_", StringComparison.Ordinal) ||
                        name == "config.toml" && !Names.Equals(path, "config.toml"))
                        throw new InvalidDataException($"发现插件、脚本、曲包或嵌套模组，请手动核对。{path}");
                    if (!resource)
                    {
                        if (name is not ("mod.json" or "config.toml" or "meta.json") &&
                            suffix is not (".md" or ".txt" or ".png" or ".jpg" or ".jpeg" or ".webp"))
                            throw new InvalidDataException($"存在未挂载的文件，请手动核对。{path}");
                        continue;
                    }
                    var relative = path[(rom.Length + 1)..].Replace('\\', '/').ToLowerInvariant();
                    if (relative.StartsWith("sound/song/", StringComparison.Ordinal) || relative.StartsWith("script", StringComparison.Ordinal) ||
                        relative.StartsWith("movie/", StringComparison.Ordinal) || !files.TryAdd(path, (FileInfo)entry))
                        throw new InvalidDataException($"资源属于曲包或路径不唯一，已停止修复。{path}");
                }
            }
            return files;
        }

        private static bool CanRestore(string path, string rom)
        {
            var relative = path[(rom.Length + 1)..].Replace('\\', '/').ToLowerInvariant();
            var directory = Path.GetDirectoryName(relative).Replace('\\', '/');
            if (PreviewAudioFile.Supports(relative))
                return directory is "sound/se" or "sound/bgm";
            return relative is "mod_gm_module_tbl.farc" or "mod_gm_customize_item_tbl.farc" or "mod_chritm_prop.farc" ||
                Path.GetExtension(relative) == ".farc" && directory is "objset" or "2d" or "rob" or "auth_3d" or
                    "stage" or "skin_param" or "light_param" or "add_param" or "osage_play_data" or "ibl";
        }

        private static List<Gap> Compare(RepairTarget target, Identity identity, string[] sources, CancellationToken token)
        {
            var local = Inventory(target.Root, identity.Rom, token);
            var copies = sources.Select(root => Inventory(root, identity.Rom, token)).ToArray();
            var first = copies[0];
            if (copies.Any(c => c.Count != first.Count || !first.Keys.All(c.ContainsKey)) || !local.Keys.All(first.ContainsKey))
                throw new InvalidDataException("资源清单存在差异，备份可能不完整或当前模组已自定义。");
            var gaps = new List<Gap>();
            var siblings = new Dictionary<string, string>(Names);
            foreach (var (path, original) in first.OrderBy(pair => pair.Key, Names))
            {
                token.ThrowIfCancellationRequested();
                if (original.Length == 0)
                    throw new InvalidDataException($"备份含空文件，无法确认完整性。{path}");
                var hash = RepairTarget.FileHash(original.FullName, token);
                if (copies.Skip(1).Any(copy => RepairTarget.FileHash(copy[path].FullName, token) != hash))
                    throw new InvalidDataException($"同版本的多份备份内容不一致。{path}");
                var present = local.TryGetValue(path, out var file);
                if (present && file.Length > 0)
                {
                    if (file.Length != original.Length || RepairTarget.FileHash(file.FullName, token) != hash)
                        throw new InvalidDataException($"现有非空资源与备份不同，已保留本地内容。{path}");
                    if (CanRestore(path, identity.Rom))
                        siblings.TryAdd(Path.GetDirectoryName(path), original.FullName);
                    continue;
                }
                if (!CanRestore(path, identity.Rom) || present && file.IsReadOnly)
                    throw new InvalidDataException($"该文件不在可自动修复的游戏资源范围内。{path}");
                var destination = Path.Combine(target.Root, path);
                RepairTarget.Guard(target.Root, destination);
                if (Directory.Exists(destination) || !Directory.Exists(Path.GetDirectoryName(destination)))
                    throw new InvalidDataException($"本地目录结构与备份不同，请核对资源位置。{path}");
                gaps.Add(new Gap(path, original.FullName, hash, present));
            }
            foreach (var group in gaps.GroupBy(g => Path.GetDirectoryName(g.Relative), Names))
            {
                if (siblings.TryGetValue(group.Key, out var sibling))
                    ValidateResource(sources[0], sibling, token);
                else if (!group.All(g => g.Empty) || !(identity.Release > DateTime.UnixEpoch &&
                    identity.Release <= DateTime.UtcNow.AddMinutes(5)))
                    throw new InvalidDataException($"缺少同目录原始资源佐证，无法排除有意移除的文件。{group.First().Relative}");
            }
            return gaps;
        }

        private static void ValidateResource(string root, string path, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                RepairTarget.Guard(root, path);
                if (PreviewAudioFile.Supports(path))
                {
                    if (SongFileChecks.InspectHeader(path) != null)
                        throw new InvalidDataException();
                    using var decoder = new PreviewDecoder(new PreviewAudioFile(root, path, "模组音效"), token);
                    if (decoder.Read(new float[256], 0, 256) <= 0)
                        throw new InvalidDataException();
                    return;
                }

                using var stream = File.OpenRead(path);
                Span<byte> header = stackalloc byte[8];
                stream.ReadExactly(header);
                var size = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
                if (!(header[..4].SequenceEqual("FArc"u8) || header[..4].SequenceEqual("FArC"u8) ||
                    header[..4].SequenceEqual("FARC"u8)) || size is < 4 or > 16 * 1024 * 1024 || size > stream.Length - 8)
                    throw new InvalidDataException();
                stream.Position = 0;
                using var archive = BinaryFile.Load<FarcArchive>(stream, true);
                if (!archive.FileNames.Any())
                    throw new InvalidDataException();
                foreach (var name in archive.FileNames)
                {
                    token.ThrowIfCancellationRequested();
                    if (!BatchGuard.IsFolderName(name) || Path.GetExtension(name).ToLowerInvariant() is not
                        (".bin" or ".osd" or ".osi" or ".txd" or ".txi" or ".txp" or ".a3da" or ".dds" or
                         ".spi" or ".spr" or ".aet" or ".aei" or ".aec" or ".mot" or ".txt"))
                        throw new InvalidDataException();
                    using var entry = archive.Open(name, EntryStreamMode.OriginalStream);
                    using var data = entry.Source;
                    if (data.Length <= 0 || data.Length > 1024L * 1024 * 1024)
                        throw new InvalidDataException();
                    PreviewArchive.Copy(data, Stream.Null, data.Length, token);
                }
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                throw new InvalidDataException($"备份资源不完整或格式不受支持。{Path.GetFileName(path)}", ex);
            }
        }
    }
}
