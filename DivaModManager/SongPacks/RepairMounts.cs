using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DivaModManager.SongPacks
{
    internal sealed record RepairMount(string Root, string Label, string Detail, bool Recommended)
    {
        public IReadOnlyList<int> PvIds { get; init; } = Array.Empty<int>();
        internal string Stamp { get; init; }
        internal string[] MediaPaths { get; init; } = Array.Empty<string>();
    }

    // A mount changes one include array. It does not activate the parent,
    // flatten an archive, copy a DLL, or change the global priority list.
    internal static class RepairMounts
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        private static readonly string[] Databases = { "mod_pv_db.txt", "mod_nc_pv_db.txt", "nc_db.toml" };
        private static readonly HashSet<string> Resources = new(Paths)
        {
            ".toml", ".txt", ".json", ".md", ".vtt", ".srt", ".csv", ".xml",
            ".dsc", ".farc", ".bin", ".adp", ".a3da", ".diva", ".mot", ".osd", ".txd",
            ".ogg", ".oga", ".wav", ".mp3", ".usm", ".mp4", ".webm",
            ".jpg", ".jpeg", ".png", ".dds", ".dxt5", ".tga", ".bmp", ".webp", ".psd"
        };

        internal static IReadOnlyList<RepairMount> Options(LibraryPack pack, CancellationToken token) =>
            Options(pack, token, out _);

        internal static IReadOnlyList<RepairMount> Options(LibraryPack pack, CancellationToken token, out string[] warnings)
        {
            token.ThrowIfCancellationRequested();
            var notes = new List<string>();
            var choices = new List<RepairMount>();
            try
            {
                var mods = Directory.GetParent(pack.Root)?.FullName ?? throw new InvalidDataException("找不到模组目录。");
                var path = Path.Combine(pack.Root, "config.toml");
                SongEditService.ValidatePathUnderRoot(mods, path);
                if (!File.Exists(path))
                    throw new InvalidDataException("缺少外层 config.toml，请按作者说明安装内层完整曲包。");
                var config = new ModConfiguration(path);
                var enabled = config.Enabled;
                var existing = config.ResourceIncludes.Select(relative => Resolve(pack.Root, relative)).ToHashSet(Paths);
                var candidates = Discover(pack, existing, notes, token);
                if (candidates.Count != 0)
                {
                    var mounted = SongCatalogService.GetMountedContentRoots(mods).ToHashSet(Paths);
                    var reserved = new HashSet<int>();
                    var media = new Dictionary<string, HashSet<string>>(Paths);
                    foreach (var root in existing.Where(HasDatabase))
                    {
                        token.ThrowIfCancellationRequested();
                        var scan = SongCatalogService.ScanPackForPreview(root, token, directOnly: true);
                        if (!scan.IsComplete)
                            throw new InvalidDataException("已挂载的数据库读取不完整，无法核对 PV。");
                        reserved.UnionWith(scan.Entries.Where(s => !s.IsMetadataFragment).Select(s => s.PvId));
                    }

                    foreach (var root in candidates.OrderBy(r => r, Paths))
                    {
                        token.ThrowIfCancellationRequested();
                        var label = Path.GetRelativePath(pack.Root, root).Replace('\\', '/');
                        try
                        {
                            if (mounted.Contains(root))
                                throw new InvalidDataException("该目录已由其他模组加载，请核对现有 include。");
                            var item = Inspect(pack, config, root, label, token);
                            var overlap = item.PvIds.Intersect(reserved).ToArray();
                            if (overlap.Length > 0)
                                throw new InvalidDataException($"与本包已加载的 PV {String.Join("、", overlap.Take(5))} 重合。");
                            CheckMountedMedia(item, existing, media, token);
                            choices.Add(item with { Recommended = enabled && candidates.Count == 1 && item.Recommended });
                        }
                        catch (Exception ex) when (ModLoader.IsConfigError(ex))
                        {
                            notes.Add($"{label}  ·  {UserErrorMessage.From(ex)}");
                        }
                    }
                    if (!enabled)
                        notes.Add("此包已停用。挂载只修改 include，请在主窗口确认是否启用。");
                }
            }
            catch (Exception ex) when (ModLoader.IsConfigError(ex))
            {
                choices.Clear();
                notes.Add(UserErrorMessage.From(ex));
            }
            warnings = notes.Distinct().ToArray();
            return choices;
        }

        // Also find remaining optional siblings after one of them has been
        // mounted: the library's empty-package diagnostic then no longer runs.
        private static HashSet<string> Discover(LibraryPack pack, HashSet<string> existing,
            List<string> notes, CancellationToken token)
        {
            var candidates = new HashSet<string>(Paths);
            void Check(string directory)
            {
                var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
                if (existing.Contains(root) || candidates.Contains(root))
                    return;
                SongEditService.ValidatePathUnderRoot(pack.Root, Path.Combine(root, "rom", Databases[0]));
                if (HasDatabase(root))
                    candidates.Add(root);
            }

            Check(pack.Root);
            foreach (var known in pack.UnmountedRoots)
            {
                token.ThrowIfCancellationRequested();
                try { Check(known); }
                catch (Exception ex) when (ModLoader.IsConfigError(ex)) { notes.Add(UserErrorMessage.From(ex)); }
            }
            var queue = new Queue<(string Path, int Depth)>();
            queue.Enqueue((pack.Root, 0));
            for (var count = 0; queue.TryDequeue(out var current) && count < 160; count++)
            {
                token.ThrowIfCancellationRequested();
                foreach (var sub in new DirectoryInfo(current.Path).EnumerateDirectories().Take(80))
                {
                    if (sub.Name.StartsWith(".") || Paths.Equals(sub.Name, "rom") || Paths.Equals(sub.Name, "Backups") ||
                        (sub.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    try
                    {
                        Check(sub.FullName);
                        if (current.Depth == 0 && !File.Exists(Path.Combine(sub.FullName, "config.toml")))
                            queue.Enqueue((sub.FullName, 1));
                    }
                    catch (Exception ex) when (ModLoader.IsConfigError(ex)) { notes.Add($"{sub.Name}  ·  {UserErrorMessage.From(ex)}"); }
                }
            }
            return candidates;
        }

        private static string Resolve(string root, string relative)
        {
            var parts = relative.Replace('\\', '/').Split('/');
            if (Path.IsPathRooted(relative) || relative.Contains(':') || parts.Contains(".."))
                throw new InvalidDataException("include 包含绝对路径或上级目录，请先人工核对。");
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(relative, root));
            SongEditService.ValidatePathUnderRoot(root, Path.Combine(path, "rom", Databases[0]));
            return path;
        }

        private static bool HasDatabase(string path) => Databases.Any(name => File.Exists(Path.Combine(path, "rom", name)));

        private static RepairMount Inspect(LibraryPack pack, ModConfiguration config, string root, string label, CancellationToken token)
        {
            if (!Paths.Equals(Resolve(pack.Root, label), root))
                throw new InvalidDataException("无法确认目录归属。");
            var direct = Paths.Equals(root, pack.Root);
            if (!direct)
            {
                for (var parent = Directory.GetParent(root); parent != null && !Paths.Equals(parent.FullName, pack.Root); parent = parent.Parent)
                    if (File.Exists(Path.Combine(parent.FullName, "config.toml")))
                        throw new InvalidDataException("目录属于另一份嵌套模组，请单独安装。");
            }

            var nestedFile = Path.Combine(root, "config.toml");
            var nested = !direct && File.Exists(nestedFile);
            var stamp = config.ContentStamp;
            if (nested)
            {
                var inner = new ModConfiguration(nestedFile);
                var includes = inner.ResourceIncludes;
                if (!inner.Enabled || includes.Length != 1 || !Paths.Equals(Resolve(root, includes[0]), root))
                    throw new InvalidDataException("内层模组停用或另有 include 规则，请单独安装。");
                stamp += inner.ContentStamp;
            }
            var media = ValidateTree(root, token);
            var scan = SongCatalogService.ScanPackForPreview(root, token, directOnly: true);
            var entries = scan.Entries.Where(s => !s.IsMetadataFragment && s.PvId > 0).ToArray();
            if (!scan.IsComplete || entries.Length == 0)
                throw new InvalidDataException("数据库不完整或没有可识别曲目。");
            var ids = entries.Select(s => s.PvId).Distinct().OrderBy(id => id).ToArray();
            var hashes = entries.SelectMany(s => new[] { s.DatabaseHash, s.NewClassicsDatabaseHash }).Distinct().OrderBy(h => h);
            var detail = $"{ids.Length} 首  ·  " + (direct ? "挂载本目录的 rom" : nested ?
                "仅使用内层资源，不应用内层其他设置" : "按作者说明选择可选曲库");
            if (File.Exists(Path.Combine(root, "rom", "nc_db.toml")))
                detail += "  ·  核对 New Classics";
            var dlc = label.Contains("DLC", StringComparison.OrdinalIgnoreCase);
            if (dlc)
                detail += "  ·  仅在已拥有所需 DLC 时选择";
            return new RepairMount(root, label, detail, !dlc && (direct || nested && Paths.Equals(pack.Folder, Path.GetFileName(root))))
            {
                PvIds = ids,
                MediaPaths = media,
                Stamp = stamp + String.Join(".", hashes)
            };
        }

        private static string[] ValidateTree(string root, CancellationToken token)
        {
            var media = new List<string>();
            var rom = Path.Combine(root, "rom") + Path.DirectorySeparatorChar;
            var stack = new Stack<DirectoryInfo>();
            stack.Push(new DirectoryInfo(root));
            while (stack.TryPop(out var directory))
            {
                foreach (var item in directory.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException($"含链接或联接点 {item.Name}，已跳过。");
                    if (item is DirectoryInfo child)
                        stack.Push(child);
                    else if (!Resources.Contains(item.Extension) ||
                        Paths.Equals(item.Name, "config.toml") && !Paths.Equals(directory.FullName, root))
                        throw new InvalidDataException($"含插件、其他模组或未识别的资源 {item.Name}，请人工核对。");
                    else if (item.FullName.StartsWith(rom, StringComparison.OrdinalIgnoreCase) &&
                        item.Extension.ToLowerInvariant() is ".dsc" or ".ogg" or ".oga" or ".wav" or ".mp3" or ".usm" or ".mp4" or ".webm")
                        media.Add(Path.GetRelativePath(root, item.FullName));
                }
            }
            return media.ToArray();
        }

        // A second mount must obey the same collision rules as a single
        // multi-selection. Index only the matching folders in this pack's
        // includes. Two PVs referencing one physical file can still share it.
        private static void CheckMountedMedia(RepairMount item, HashSet<string> existing,
            Dictionary<string, HashSet<string>> index, CancellationToken token)
        {
            foreach (var file in item.MediaPaths)
            {
                token.ThrowIfCancellationRequested();
                var folder = Path.GetDirectoryName(file);
                if (!index.TryGetValue(folder, out var names))
                {
                    names = new HashSet<string>(Paths);
                    foreach (var root in existing)
                    {
                        token.ThrowIfCancellationRequested();
                        SongEditService.ValidatePathUnderRoot(root, Path.Combine(root, file));
                        var path = Path.Combine(root, folder);
                        if (!Directory.Exists(path))
                            continue;
                        foreach (var source in Directory.EnumerateFiles(path))
                        {
                            token.ThrowIfCancellationRequested();
                            names.Add(Path.GetFileName(source));
                        }
                    }
                    index.Add(folder, names);
                }
                if (names.Contains(Path.GetFileName(file)))
                    throw new InvalidDataException($"本包已挂载的目录提供同一路径的谱面或媒体 {file}，请核对版本。");
            }
        }

        internal static ModConfiguration.Change Prepare(LibraryPack pack, IReadOnlyList<RepairMount> selected, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (selected == null || selected.Count == 0)
                throw new InvalidDataException("请先选择要挂载的目录。");
            var path = Path.Combine(pack.Root, "config.toml");
            SongEditService.ValidatePathUnderRoot(pack.Root, path);
            var config = new ModConfiguration(path);
            var available = Options(pack, token, out var warnings).ToDictionary(m => m.Root, Paths);
            var include = new List<string>();
            var ids = new HashSet<int>();
            var files = new HashSet<string>(Paths);
            foreach (var item in selected)
            {
                token.ThrowIfCancellationRequested();
                if (String.IsNullOrWhiteSpace(item?.Root) || !available.Remove(item.Root, out var current) ||
                    current.Label != item.Label || current.Stamp != item.Stamp || !current.PvIds.SequenceEqual(item.PvIds))
                    throw new InvalidDataException("所选目录、配置或数据库已变化，或选择重复。请刷新后重试。" +
                        (warnings.Length == 0 ? "" : "\n" + String.Join("\n", warnings.Take(3))));
                foreach (var id in current.PvIds)
                    if (!ids.Add(id))
                        throw new InvalidDataException($"所选目录重复定义 PV {id}，请分别核对后选择。");
                foreach (var file in current.MediaPaths)
                    if (!files.Add(file))
                        throw new InvalidDataException($"所选目录提供同一路径的谱面或媒体 {file}，请分别核对后选择。");
                include.Add(current.Label);
            }
            token.ThrowIfCancellationRequested();
            return config.AppendIncludes(include.ToArray());
        }
    }
}
