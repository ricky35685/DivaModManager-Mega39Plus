using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DivaModManager.SongPacks;
using static DivaModManager.SongConcern;

namespace DivaModManager
{
    public static partial class SongCatalogService
    {
        // Used only for an explicit link review. No audio, video, charts,
        // game archives or author DLLs are opened to identify a package.
        internal static int[] ReadPackPvIds(string modRoot, CancellationToken token) =>
            ReadPackTrackNames(modRoot, token).Keys.Order().ToArray();

        internal static Dictionary<int, string[]> ReadPackTrackNames(string modRoot, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var declared = new HashSet<int>();
            var names = new HashSet<int>();
            var tracks = new Dictionary<int, HashSet<string>>();
            var config = ReadModConfig(modRoot);
            foreach (var root in config.ContentRoots)
            {
                foreach (var file in new[] { LegacyDatabaseName, NewClassicsMetadataDatabaseName })
                {
                    token.ThrowIfCancellationRequested();
                    var path = Path.Combine(root, "rom", file);
                    if (!File.Exists(path))
                        continue;
                    SongEditService.ValidatePathUnderRoot(modRoot, path);
                    foreach (var line in File.ReadLines(path))
                    {
                        token.ThrowIfCancellationRequested();
                        if ((!line.Contains("song_name", StringComparison.OrdinalIgnoreCase) &&
                            !line.Contains("song_file_name", StringComparison.OrdinalIgnoreCase)) ||
                            !Mega39PvDatabaseSyntax.TryParse(line, out var field) || field.PvId <= 0 ||
                            Mega39PlusStockPvIds.Contains(field.PvId) || String.IsNullOrWhiteSpace(field.Value))
                            continue;
                        if (field.Key.Equals("song_file_name", StringComparison.OrdinalIgnoreCase))
                            declared.Add(field.PvId);
                        else if (field.Key.Equals("song_name", StringComparison.OrdinalIgnoreCase) ||
                            field.Key.Equals("song_name_en", StringComparison.OrdinalIgnoreCase))
                        {
                            if (field.Key.Equals("song_name", StringComparison.OrdinalIgnoreCase))
                                names.Add(field.PvId);
                            if (!tracks.TryGetValue(field.PvId, out var aliases))
                                tracks.Add(field.PvId, aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                            if (field.Value.Length <= 512 && aliases.Count < 12)
                                aliases.Add(field.Value.Trim());
                        }
                    }
                }
            }
            return declared.Intersect(names).ToDictionary(id => id, id => tracks[id].ToArray());
        }

        internal static SongLibrary ScanLibrary(string folder, CancellationToken token = default,
            SongEditService edit = null, bool verifyAudio = false, IProgress<string> progress = null,
            SongArtworkService.ArchiveCache archives = null, string verifiedPack = null)
        {
            token.ThrowIfCancellationRequested();
            var library = new SongLibrary(folder, edit) { VerifiedAudio = verifyAudio };
            archives?.Restore(library.Artwork);
            ScanModsCore(folder, true, token, library, progress);
            if (verifyAudio)
                SongFileChecks.VerifyAudio(library.Songs, token, progress);
            else if (FindVerificationTarget(library, verifiedPack) is { } target)
            {
                SongFileChecks.VerifyAudio(target.Songs, token, progress);
                if (target.Songs.Any(s => s.Audio.Count > 0))
                    library.VerifiedPack = target.Root;
            }
            token.ThrowIfCancellationRequested();
            foreach (var song in library.Songs.Where(s => !s.Entry.IsOrphanResourceEntry && s.Has(Selection | Visibility)))
            {
                token.ThrowIfCancellationRequested();
                if (song.Entry.AutomaticRunStatus == SongRunStatus.Ready)
                    song.Entry.RunStatus = SongRunStatus.Warning;
                song.Entry.RunStatusReasons = song.Entry.RunStatusReasons.Concat(song.Findings
                    .Where(f => (f.Kind & (Selection | Visibility)) != 0)
                    .Select(f => f.Title)).Distinct().ToArray();
            }
            foreach (var pack in library.Packs)
            {
                token.ThrowIfCancellationRequested();
                pack.Summarize();
            }
            return library;
        }

        // Match only a pack found by this scan. After a reinstall the old
        // folder may be gone, and a similarly named sibling is not a match.
        private static LibraryPack FindVerificationTarget(SongLibrary library, string root)
        {
            if (String.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
                return null;
            try
            {
                root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                return library.Packs.FirstOrDefault(p => String.Equals(p.Root, root, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is ArgumentException || IsFileSystemException(ex)) { return null; }
        }

        private static void DiagnoseLibrary(SongLibrary library, List<SongEntry> entries, ModScanContext[] contexts,
            LoaderActivation loader, CancellationToken token)
        {
            library.OrderNote = !loader.LoaderEnabled ? "DivaModLoader 已关闭" :
                !String.IsNullOrEmpty(loader.ConfigIssue) ? loader.ConfigIssue :
                loader.RestrictsMods ? "按加载器的优先级列表加载，靠前优先" : "未指定加载优先级，按目录名估算顺序";
            var byRoot = entries.ToLookup(s => s.ModRoot, StringComparer.OrdinalIgnoreCase);
            var plugins = contexts.Where(c => c.IsActiveByLoader && c.Config.PluginsEnabled)
                .SelectMany(c => c.Config.Plugins).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var active = contexts.Where(c => c.Active).SelectMany(c => c.Config.ContentRoots)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var configs = contexts.Select(c => c.ModRoot).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var tracks = new List<LibrarySong>();
            var sharedThumbnails = active.Select(root => Path.Combine(root, "rom", "2d", "spr_sel_pvtmb.farc"))
                .Where(File.Exists).ToArray();
            var merger = contexts.FirstOrDefault(c => c.IsActiveByLoader && c.Config.PluginsEnabled &&
                c.Config.Plugins.Contains("MegaMixThumbnailManager.dll", StringComparer.OrdinalIgnoreCase));
            string mergedRoot = null;
            if (merger != null)
            {
                if (merger.Priority == 1 && merger.Active &&
                    merger.Config.ContentRoots.Contains(merger.ModRoot, StringComparer.OrdinalIgnoreCase))
                {
                    mergedRoot = merger.ModRoot;
                    library.OrderNote += File.Exists(Path.Combine(mergedRoot, "rom", "2d", "spr_sel_pvtmb.farc"))
                        ? "  ·  已启用小图标合并，缓存以最近一次运行为准"
                        : "  ·  小图标合并已启用，尚未找到缓存";
                }
                else
                    library.OrderNote += "  ·  检查小图标合并插件是否排在首位，并核对挂载目录";
            }
            var fileChecks = new SongFileChecks();
            foreach (var context in contexts)
            {
                token.ThrowIfCancellationRequested();
                var root = context.ModRoot;
                var songs = byRoot[root].ToArray();
                var databases = songs.All(song => song.IsOrphanResourceEntry) ?
                    FindInactiveDatabases(root, context.Config, active, configs, token) : Array.Empty<string>();
                var manifestOnly = songs.Length == 0 && databases.Length == 0 && HasOnlyInstallRecord(root);
                if (songs.Length == 0 && databases.Length == 0 && !manifestOnly)
                    continue;
                var config = context.Config;
                var pack = new LibraryPack(root, config.ModName, config.ModVersion, config.ModAuthor,
                    context.Active && databases.Length == 0 && !manifestOnly, context.Priority);
                library.Packs.Add(pack);
                if (manifestOnly)
                    pack.Notices.Add(new SongFinding(Visibility, "仅剩安装记录",
                        "目录中只有 config.toml 与 mod.json，没有曲目或资源。核对原发布页与版本后，可在曲包动态中用完整包重装。", root));
                InspectConfiguration(pack, context, loader, library.Folder, databases);
                foreach (var entry in songs)
                {
                    token.ThrowIfCancellationRequested();
                    var track = new LibrarySong(entry, pack)
                    {
                        LoadDetail = $"{pack.Order}  ·  {Path.GetFileName(root)}",
                        Audio = PreviewAudioFile.FromSongs(new[] { entry }, library: library.Folder)
                    };
                    pack.Songs.Add(track);
                    tracks.Add(track);
                    track.Findings.AddRange(pack.Notices);
                    if (entry.IsOrphanResourceEntry)
                    {
                        if (entry.HasInvalidOfficialChartOverride)
                            track.Add(Conflict, "未登记谱面可能覆盖官曲", "核对原谱路径，先在单独的配置中停用该包测试。", root);
                        continue;
                    }

                    if (entry.IsMetadataFragment)
                    {
                        track.Add(Visibility, "只有零散的歌曲字段",
                            "没有标题、音频或谱面声明，可能是补丁或模板。请核对同 PV 的完整定义。", entry.DatabasePath);
                        continue;
                    }
                    InspectRecord(track, plugins);
                    InspectArtwork(track, sharedThumbnails, mergedRoot != null);
                    fileChecks.Inspect(track);
                    if (track.Audio.Count > 0)
                        track.AudioSource = DescribeSource(library.Folder, entry.ModRoot, track.Audio[0].Path);
                    else if (entry.AudioPath.StartsWith("game://", StringComparison.OrdinalIgnoreCase) ||
                        entry.HasStockExtension || entry.IsMega39PlusOfficialPvId && entry.IsSongPatch)
                        track.AudioSource = "沿用游戏资源，管理器不读取游戏音轨。";
                }
            }
            foreach (var group in tracks.Where(t => t.Entry.ModEnabled && !t.Entry.IsOrphanResourceEntry)
                .GroupBy(t => t.Entry.PvId))
            {
                token.ThrowIfCancellationRequested();
                InspectLoadOrder(group.ToArray(), plugins.Contains("patch_pv_db.dll"));
            }
            library.Artwork.InspectBindings(tracks, token, mergedRoot);
            library.Songs = tracks.OrderBy(t => t.Entry.PvId).ThenBy(t => !t.Pack.Active).ToArray();
        }

        private static bool HasOnlyInstallRecord(string root)
        {
            try
            {
                return File.Exists(Path.Combine(root, "mod.json")) && LocalSongPack.Read(root)?.ManifestOnly == true;
            }
            catch (Exception ex) when (ModLoader.IsConfigError(ex)) { return false; }
        }

        internal static string DescribeSource(string mods, string owner, string path)
        {
            if (IsUnderRoot(owner, path))
                return "本包音频  ·  " + Path.GetFileName(path);
            return "音频来自  ·  " + Path.GetRelativePath(mods, path);
        }

        // Inspect only plausible package wrappers, never the whole asset tree.
        // This lets an empty or misconfigured mod appear in the library.
        private static string[] FindInactiveDatabases(string root, ModConfig config, HashSet<string> active,
            HashSet<string> configs, CancellationToken token)
        {
            static string Find(string path) => new[] { LegacyDatabaseName, NewClassicsMetadataDatabaseName, NewClassicsDatabaseName }
                .Select(name => Path.Combine(path, "rom", name)).FirstOrDefault(File.Exists);

            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in config.ContentRoots)
                if (Find(path) is string file)
                    found.Add(file);
            var queue = new Queue<(string Path, int Depth)>();
            queue.Enqueue((root, 0));
            for (var count = 0; count < 160 && queue.TryDequeue(out var current); count++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(current.Path) & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if (current.Depth > 0 && (active.Contains(current.Path) || configs.Contains(current.Path)))
                        continue;
                    if (Find(current.Path) is string database && !ContainsReparsePoint(root, Path.GetDirectoryName(database)) &&
                        (File.GetAttributes(database) & FileAttributes.ReparsePoint) == 0)
                        found.Add(database);
                    if (current.Depth == 2)
                        continue;
                    foreach (var sub in Directory.EnumerateDirectories(current.Path).Take(80))
                    {
                        var name = Path.GetFileName(sub);
                        if (!name.StartsWith(".") && !name.Equals("rom", StringComparison.OrdinalIgnoreCase) &&
                            !name.Equals("Backups", StringComparison.OrdinalIgnoreCase))
                            queue.Enqueue((sub, current.Depth + 1));
                    }
                }
                catch (Exception ex) when (IsFileSystemException(ex)) { }
            }
            return found.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static void InspectConfiguration(LibraryPack pack, ModScanContext context, LoaderActivation loader,
            string folder, string[] databases)
        {
            var path = Path.Combine(pack.Root, "config.toml");
            var game = Path.Combine(Path.GetDirectoryName(folder) ?? folder, "config.toml");
            var config = context.Config;
            void Add(string title, string advice, string file) =>
                pack.Notices.Add(new SongFinding(Visibility, title, advice, file));
            if (!loader.LoaderEnabled)
                Add("加载器已关闭", "核对游戏目录中 config.toml 的启用开关（enabled）。", game);
            else if (!context.IsActiveByLoader)
                Add("未列入加载顺序", "当前仅加载优先级列表（priority）中的目录。请在主窗口检查此配置下是否启用该包。", game);
            if (!String.IsNullOrEmpty(loader.ConfigIssue))
                Add("检查加载器配置", loader.ConfigIssue, game);
            if (!File.Exists(path))
                Add("曲包根目录没有 config.toml", "把包含 config.toml 的完整模组目录放到 Mods 下，避免多套一层文件夹。", pack.Root);
            else if (!config.CanScan || config.ContentRoots.Count == 0)
                Add("配置或挂载目录无效", config.Warnings.FirstOrDefault(w => w.Contains("enabled")) ??
                    "用文本编辑器检查 TOML 语法和挂载列表（include），确认至少挂载一个内容目录。", path);
            else if (!config.IsEnabled)
            {
                if (config.PluginsEnabled || config.Warnings.Any(w => w.Contains("include")))
                    Add("缺少挂载列表", "加载器只挂载 include 列出的目录。若 rom 在根目录，通常应设置 include = [\".\"]。", path);
                else
                    Add("曲包已停用", "如需在游戏中使用，请在主窗口对应的配置里启用。", path);
            }
            foreach (var database in databases)
            {
                var parent = Directory.GetParent(database)?.Parent?.FullName;
                if (parent != null && !config.ContentRoots.Contains(parent, StringComparer.OrdinalIgnoreCase))
                {
                    var nested = File.Exists(Path.Combine(parent, "config.toml")) && !String.Equals(pack.Root, parent, StringComparison.OrdinalIgnoreCase);
                    var hint = nested ? "检查多层解压目录。这里还有一份 config.toml，请核对是否应将内层整个模组安装到 Mods 下。" :
                        "检查多层解压目录和挂载列表（include）。按作者说明核对要加载的子目录和 DLC 依赖。";
                    Add("发现未挂载的歌曲库", $"{Path.GetRelativePath(pack.Root, database)}。{hint}", database);
                    pack.UnmountedRoots.Add(parent);
                }
                else
                    Add("没有读到有效曲目", "检查数据库是否为空、格式是否正确。传统谱面使用 pv_编号.字段，新经典谱面需要 [[songs]] 和整数编号（id）。", database);
            }
            if (databases.Length == 0 && !context.Complete && context.Config.CanScan && File.Exists(path))
                Add("扫描不完整", "检查 include 路径和歌曲数据库格式。列表可能缺少部分曲目。", path);
        }

        private static void InspectRecord(LibrarySong song, HashSet<string> plugins)
        {
            var e = song.Entry;
            var db = e.DatabasePath;
            var nc = e.NewClassicsDatabasePath;
            var charts = e.Difficulties;
            if (e.PvId <= 0 || String.IsNullOrWhiteSpace(e.SongName) && !e.IsSongPatch)
                song.Add(Visibility, "编号或标题为空", "检查正整数 PV ID 和 song_name，确认曲包包含完整歌曲定义。", db);
            if (e.PvId == 2119)
                song.Add(Conflict, "PV 2119 登记有疑问", "Diva 云盘将这个编号列为游戏本体曲目。请核对作者说明和本机曲目，管理器不会据此阻止安装。", db);
            if (e.HasInvalidOfficialChartOverride)
                song.Add(Conflict | Visibility, "谱面可能覆盖官曲", "检查作者是否明确要求替换官曲。不要只改数据库中的 PV 编号。", db);
            if (e.HasStockExtension)
                song.Add(Dependency, "借用官曲的基础谱面", "确认已安装对应的游戏内容及 DLC，并检查同一编号的翻唱或歌词补丁。", db);
            if (e.RequiresEdenProjectCore && e.RunStatusReasons.Any(reason => reason.Contains("Eden Core")))
                song.Add(Dependency, "核对 Eden 资源", "未检测到完整的 Eden Core，请按具体曲包的发布说明核对依赖。", db);
            if (e.Format == SongFormat.AdditionalDifficulty && e.AutomaticRunStatus == SongRunStatus.Broken &&
                e.RunStatusReasons.Any(r => r.Contains("目标歌曲")))
                song.Add(Visibility | Dependency, "缺少追加难度的原曲", "先安装并启用这个 PV 的完整曲包，再加载追加谱面。", nc);
            if (e.Format == SongFormat.NewClassics && String.IsNullOrEmpty(nc))
                song.Add(Visibility | Dependency, "只有 mod_nc_pv_db.txt", "核对作者要求的插件和基础曲包，常规 DML 歌曲库使用 mod_pv_db.txt。", db);

            // ExPatch bypasses the game's Hard clear requirement. Missing
            // Hard doesn't hide Easy or Normal, and a different patch or a
            // previous unlock could already make these charts accessible.
            if (e.Format == SongFormat.Legacy && !e.IsSongPatch && !e.HasStockExtension && !plugins.Contains("ExPatch.dll") &&
                !charts.Any(d => d.NormalizedName == "hard" && d.ScriptExists) &&
                charts.Any(d => d.NormalizedName is "extreme" or "ex_extreme" && d.ScriptExists && !d.IsDeclaredByNewClassicsDatabase))
            {
                var onlyHigh = !charts.Any(d => d.ScriptExists && d.NormalizedName is not ("extreme" or "ex_extreme"));
                song.Add(Dependency | (onlyHigh ? Visibility : None), "缺少困难谱面，请核对高难度解锁条件",
                    "通常要先通关困难，才能选择极限或追加极限。未检测到启用的 ExPatch，请核对已有解锁状态或作者要求的插件。", db);
            }
            var ncCharts = charts.Where(d => d.IsDeclaredByNewClassicsDatabase).ToArray();
            if (ncCharts.Length != 0 && !plugins.Contains("NewClassics.dll"))
            {
                var standalone = !charts.Any(d => !d.IsDeclaredByNewClassicsDatabase && d.ScriptExists);
                song.Add(Dependency | (standalone ? Visibility : None), "未检测到启用的 New Classics",
                    standalone ? "这些谱面依赖该插件。核对插件的动态库列表（dll）、文件和加载顺序。" : "普通谱面仍可能可用，附加玩法需要 New Classics 插件。", nc);
            }
            foreach (var group in ncCharts.GroupBy(d => d.NormalizedName))
            {
                if (group.Any(d => d.UsesNestedNewClassicsKey))
                    song.Add(Visibility, "旧版嵌套难度写法", $"当前公开的 New Classics 源码读取 [[songs.{group.Key}]]，请核对作者要求的版本。", nc);
                if (group.Count() > 3 || group.GroupBy(d => String.IsNullOrWhiteSpace(d.Style) ? "ARCADE" : d.Style).Any(g => g.Count() > 1))
                    song.Add(Visibility | Conflict, "玩法槽位可能被替换", $"{SongDifficulty.NameForDisplay(group.Key)} 最多读取 3 项，同一玩法的重复条目可能互相覆盖。", nc);
                if (group.Any(d => d.Style is not ("" or "ARCADE" or "CONSOLE" or "MIXED")))
                    song.Add(Visibility, "玩法名称未识别", "核对玩法字段（style）和作者要求的 New Classics 版本。", nc);
            }
            if (charts.Any(d => !String.IsNullOrEmpty(d.Level) && d.NumericLevel == null))
                song.Add(Visibility, "星级字段异常", "检查 level 格式和范围，例如 PV_LV_07_5。", db.Length > 0 ? db : nc);
        }

        private static void InspectArtwork(LibrarySong song, string[] thumbnails, bool merger)
        {
            var e = song.Entry;
            if (e.IsSongPatch || e.HasStockExtension)
                return;
            var dir = Path.Combine(e.ContentRoot, "rom", "2d");
            if (!e.ArtworkComplete)
            {
                var missing = new[] { e.ThumbnailExists ? null : "小图标", e.JacketExists ? null : "封面", e.BackgroundExists ? null : "背景" };
                var reason = !Directory.Exists(dir) ? "包里没有 rom/2d，先查看作者是否另发了图片包。" :
                    File.Exists(e.ArtworkPath) ? "已找到图片档，检查 mod_spr_db.bin 的编号、图块名称和贴图范围。" :
                    "核对图片补丁是否启用，检查 spr_sel_pv*.farc 和小图标图集。";
                song.Add(Artwork, "缺少" + String.Join("、", missing.Where(x => x != null)), reason,
                    File.Exists(e.ArtworkPath) ? e.ArtworkPath : Directory.Exists(dir) ? dir : e.ContentRoot);
            }
            var atlas = Path.Combine(dir, "spr_sel_pvtmb.farc");
            if (e.ModEnabled && thumbnails.Length > 1 &&
                (!merger || !String.Equals(e.ModRoot, e.ContentRoot, StringComparison.OrdinalIgnoreCase)) &&
                thumbnails.Contains(atlas, StringComparer.OrdinalIgnoreCase))
                song.Add(Artwork | Conflict, "多个包使用同名小图标图集",
                    merger ? "此图集位于子目录，合并插件可能只读取曲包根目录的 rom/2d。请核对实际缓存。" :
                    "核对缩略图合并插件及其加载顺序。DML 0.0.16 支持带独立后缀的图集，单独改文件名可能使索引失效。", atlas);
        }

        private static void InspectLoadOrder(LibrarySong[] group, bool merger)
        {
            var definitions = group.Where(song => Path.GetFileName(song.Entry.DatabasePath)
                .Equals(LegacyDatabaseName, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (definitions.Length > 1)
            {
                var first = definitions[0];
                var source = first.Pack.Folder + " / " + Path.GetRelativePath(first.Pack.Root, first.Entry.DatabasePath);
                foreach (var song in definitions)
                {
                    song.Shadowed = !merger && song != first;
                    song.LoadDetail = merger ? "检测到 Patch PV DB，按插件生成的内容复核" :
                        song == first ? $"当前优先  ·  另有 {definitions.Length - 1} 份同 PV 定义" :
                        "可能被覆盖  ·  优先来源 " + first.Pack.Folder;
                    song.Add(Conflict | (song.Shadowed ? Visibility : None), song.LoadDetail,
                        merger ? "插件可能合并演唱版本。静态检查无法确定最终记录。" :
                            $"普通加载顺序首先采用 {source}。请在主窗口调整优先级或停用重复定义后复查。", first.Entry.DatabasePath);
                }
            }
            var provider = definitions.FirstOrDefault(song => !song.Entry.IsSongPatch && song.Audio.Count > 0);
            if (provider != null)
                foreach (var target in group.Where(t => t.Entry.Format == SongFormat.AdditionalDifficulty && t.Audio.Count == 0))
                {
                    target.Audio = provider.Audio;
                    target.AudioSource = "沿用原曲  ·  " + provider.Pack.Folder;
                }

            var slots = group.SelectMany(song => song.Entry.Difficulties.Where(d => d.IsDeclaredByNewClassicsDatabase)
                .Select(d => (Song: song, Slot: d.NormalizedName))).Distinct().GroupBy(x => x.Slot);
            foreach (var shared in slots.Where(slot => slot.Count() > 1))
                foreach (var item in shared)
                    item.Song.Add(Conflict | Visibility, $"多个包定义 New Classics 的{SongDifficulty.NameForDisplay(shared.Key)}谱面",
                        "相同 PV 和难度的玩法列表可能互相替换。请核对各包 nc_db.toml，单独启用后对比。",
                        item.Song.Entry.NewClassicsDatabasePath);
        }
    }
}
