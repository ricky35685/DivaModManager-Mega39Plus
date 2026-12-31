using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DivaModManager.SongPacks;
using Tomlyn;

namespace DivaModManager.SongPacks
{
    internal sealed record RepairTrack(int Id, LibrarySong Before, LibrarySong After)
    {
        public SongEntry Entry => (After ?? Before).Entry;
        private bool Renamed => Before != null && After != null &&
            !String.Equals(Before.Entry.SongName, After.Entry.SongName, StringComparison.Ordinal);
        internal int Order => After == null ? 0 : Before == null ? 1 : Renamed ? 2 : After.Has(SongConcern.Selection) ? 3 : 4;
        public string Change => After == null ? "将移除" : Before == null ? "新增" : Renamed ? "歌名不同" : "同 PV";
        public string Color => After == null ? "#FFAB99" : Before == null ? "#72E1CC" : Renamed ? "#FFD193" : "#B8C5CF";
        public string Title => Renamed ? Before.Entry.SongName + "  →  " + Entry.SongName : Entry.SongName;
        public string Detail => String.Join("  ·  ", new[] { $"PV {Id}", Entry.AuthorSummary, Entry.DifficultiesDisplay,
            After == null ? "仅在本地" : After.Has(SongConcern.Selection) ? "来源有选歌风险" : "" }
            .Where(value => !String.IsNullOrWhiteSpace(value)));
    }

    // Only this private copy, never the selected archive or the current mod,
    // is used for audition, file selection, inspection and the final swap.
    internal sealed class RepairComparison : IDisposable
    {
        internal RepairComparison(RepairTarget target, string workspace, LibraryPack original, LibraryPack incoming,
            RepairSource remote, IReadOnlyList<RepairAsset> assets, CancellationToken token)
        {
            Target = target;
            Workspace = workspace;
            Original = original;
            Incoming = incoming;
            Remote = remote;
            Assets = assets;
            Stamp = RepairTarget.Fingerprint(incoming.Root, token, allContents: true);
            var existing = Ids(original);
            var next = Ids(incoming);
            Added = next.Except(existing).OrderBy(id => id).ToArray();
            Removed = existing.Except(next).OrderBy(id => id).ToArray();
            Common = existing.Intersect(next).Count();
        }

        internal static int[] Ids(LibraryPack pack) => pack.Songs.Select(t => t.Entry)
            .Where(e => !e.IsOrphanResourceEntry && !e.IsMetadataFragment)
            .Select(e => e.PvId).Distinct().ToArray();

        internal RepairTarget Target { get; }
        internal LibraryPack Original { get; }
        internal LibraryPack Incoming { get; }
        internal SongArtworkService Artwork { get; init; }
        internal RepairSource Remote { get; }
        internal string Workspace { get; }
        internal string Stamp { get; }
        internal IReadOnlyList<RepairAsset> Assets { get; }
        internal int[] Added { get; }
        internal int[] Removed { get; }
        internal int Common { get; }
        internal bool HasCode { get; set; }
        internal int[] Overlaps { get; set; } = Array.Empty<int>();
        internal string Blocked { get; set; }
        internal bool CanReplace => String.IsNullOrWhiteSpace(Blocked);
        internal bool SameVersion => LocalSongPack.SameVersion(Original.Version, Incoming.Version);
        internal string Version => String.IsNullOrWhiteSpace(Incoming.Version) ? "未填版本" : Incoming.Version;
        internal string Delta => $"{Incoming.Count} 首  ·  重合 {Common}  ·  新增 {Added.Length}  ·  移除 {Removed.Length}";

        internal IReadOnlyList<RepairTrack> Tracks()
        {
            static Dictionary<int, LibrarySong> ById(LibraryPack pack) => pack.Songs
                .Where(s => !s.Entry.IsOrphanResourceEntry && !s.Entry.IsMetadataFragment)
                .GroupBy(s => s.Entry.PvId).ToDictionary(g => g.Key, g => g.First());
            var before = ById(Original);
            var after = ById(Incoming);
            return before.Keys.Union(after.Keys)
                .Select(id => new RepairTrack(id, before.GetValueOrDefault(id), after.GetValueOrDefault(id)))
                .OrderBy(t => t.Order).ThenBy(t => t.Id).ToArray();
        }

        internal IEnumerable<string> Review()
        {
            if (!SameVersion)
                yield return "配置版本不同或缺失，仅可核对整包重装。不会把不同版本的单个文件混入原包。";
            else if (Assets.Count == 0)
                yield return "没有能单独补齐的同版本文件。请核对作者提供的分包、依赖或加载顺序。";
            if (SongPackRow.CompareVersions(Original.Version, Incoming.Version) > 0)
                yield return "所选来源的版本较低，整包重装将降级。";
            if (Remote != null && !Remote.Linked)
                yield return "来源为待核对的候选，整包重装会把本地目录关联到所选发布页。";
            if (Removed.Length > 0)
                yield return "将移除 PV " + IdList(Removed);
            if (Overlaps.Length > 0)
                yield return "仍与其他已启用的包共用 PV " + IdList(Overlaps) + "，请核对顺序。";
            if (HasCode)
                yield return "完整包内含插件、脚本或可执行文件。请核实来源，单独补文件不会复制它们。";
            var risks = Incoming.Songs.Where(s => s.Has(SongConcern.Selection)).ToArray();
            if (risks.Length > 0)
                yield return $"来源仍有 {risks.Length} 条选歌风险。PV " + IdList(risks.Select(s => s.Entry.PvId).Distinct().ToArray());
            var gaps = Incoming.Songs.Count(s => s.Has(SongConcern.Artwork));
            if (gaps > 0)
                yield return $"来源有 {gaps} 条图片提示。独立检查不含其他模组提供的图片。";
            if (!CanReplace)
                yield return "无法整包重装。" + Blocked;
        }

        private static string IdList(int[] ids) =>
            String.Join("、", ids.Take(10)) + (ids.Length > 10 ? $" 等 {ids.Length} 个编号" : "");

        internal void Verify(CancellationToken token)
        {
            Target.Verify(token);
            RepairTarget.Guard(Workspace, Incoming.Root);
            if (RepairTarget.Fingerprint(Incoming.Root, token, allContents: true) != Stamp)
                throw new InvalidDataException("临时文件已变化，请重新核对完整包。");
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Workspace))
                    Directory.Delete(Workspace, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Global.logger?.WriteLine($"临时目录仍被占用，稍后可清理 {Workspace}。", LoggerType.Warning);
            }
        }
    }
}

namespace DivaModManager
{
    public sealed partial class SongEditService
    {
        internal static RepairComparison CompareRepairPack(RepairTarget target, LibraryPack original, string source,
            RepairSource remote, IProgress<string> progress, CancellationToken token)
        {
            target.Verify(token);
            if (!PathEquals(target.Root, original.Root))
                throw new InvalidDataException("曲包选择已变化，请重新核对。");
            target.VerifyLibraryEntry(original, token);
            if (String.IsNullOrWhiteSpace(source))
                throw new InvalidDataException("请选择完整曲包。");
            source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
            if (IsUnderRoot(target.Mods, source) || IsUnderRoot(source, target.Mods))
                throw new InvalidDataException("请选择 Mods 目录以外的完整包或备份。");

            var workspace = Path.Combine(target.Parent, ".dmm-pack-repair-" + Guid.NewGuid().ToString("N"));
            var staging = Path.Combine(workspace, "ready", target.Folder);
            try
            {
                progress?.Report("正在准备隔离副本，原目录保持不变…");
                Directory.CreateDirectory(Path.GetDirectoryName(staging));
                if (File.Exists(source))
                {
                    if (Path.GetExtension(source).ToLowerInvariant() is not (".zip" or ".7z" or ".rar"))
                        throw new InvalidDataException("请选择 ZIP、7z、RAR 或单个曲包目录。");
                    var unpacked = Path.Combine(workspace, "unpacked");
                    Directory.CreateDirectory(unpacked);
                    ExtractArchiveSafely(source, unpacked, token);
                    MovePackageDirectory(SingleRoot(unpacked), staging, token);
                }
                else
                {
                    if (!Directory.Exists(source) || IsReparsePoint(new DirectoryInfo(source)))
                        throw new InvalidDataException("曲包目录不存在或是链接。");
                    var directory = SingleRoot(source);
                    ValidateDirectoryChain(source, directory);
                    CopyDirectorySafely(directory, staging, token);
                }
                token.ThrowIfCancellationRequested();
                ValidatePackageIncludes(staging);
                var old = LocalSongPack.Read(target.Root);
                var incoming = LocalSongPack.Read(staging);
                if (incoming == null)
                    throw new InvalidDataException("没有读到来源的曲包配置。");
                if (old?.PageId is int page && page != 0 && remote != null && !remote.Release.MatchesId(page) ||
                    incoming.PageId != 0 && (remote != null ? !remote.Release.MatchesId(incoming.PageId) :
                        old != null && old.PageId != 0 && old.PageId != incoming.PageId))
                    throw new InvalidDataException("来源的发布页与本地记录不一致，请核对曲包。");
                var existingName = ReadPackageName(target.Root);
                var name = ReadPackageName(staging);
                var sameName = SamePackName(existingName ?? target.Folder, name);
                var samePage = old != null && old.PageId != 0 &&
                    (old.PageId == incoming.PageId || remote?.Release.MatchesId(old.PageId) == true);
                var manifest = old?.ManifestOnly == true;
                var oldIds = RepairComparison.Ids(original);
                if (oldIds.Length == 0 && (!manifest || !samePage && !sameName))
                    throw new InvalidDataException("没有可核对的旧曲目。请先检查未挂载目录或核对原安装记录。");
                if (old != null && !String.Equals(old.Version ?? "", original.Version ?? "", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("曲包版本已变化，请刷新曲库。");

                progress?.Report("正在核对来源的曲目、谱面、图片与选歌音频…");
                var isolated = SongCatalogService.ScanLibrary(Path.GetDirectoryName(staging), token,
                    verifyAudio: true, progress: progress);
                var pack = isolated.Packs.SingleOrDefault(p => PathEquals(p.Root, staging));
                var ids = pack == null ? Array.Empty<int>() : RepairComparison.Ids(pack);
                var common = oldIds.Intersect(ids).Count();
                if (ids.Length == 0 || !manifest && common == 0)
                    throw new InvalidDataException("来源没有可匹配的 PV，无法确认属于同一个曲包。");
                if (!manifest && !samePage && !sameName)
                {
                    // For renamed packs require both substantial PV overlap
                    // and matching titles. A shared ID is common across authors.
                    var current = original.Songs.Select(s => s.Entry).ToLookup(e => e.PvId);
                    var matching = pack.Songs.Select(s => s.Entry).Where(e => current[e.PvId]
                        .Any(c => SamePackName(c.SongName, e.SongName))).Select(e => e.PvId).Distinct().Count();
                    if (matching < 2 || matching * 2 < Math.Max(oldIds.Length, ids.Length))
                        throw new InvalidDataException("包名不同，且无法通过发布页与曲目确认来源。请选择原包的完整版本。");
                }
                if (remote != null && !remote.Linked && !samePage && !sameName && manifest)
                    throw new InvalidDataException("仅剩记录的目录需核对原发布页。");

                progress?.Report("正在逐项对照需要补齐的文件…");
                var assets = RepairAssets.Compare(original, pack, token);
                var review = new RepairComparison(target, workspace, original, pack, remote, assets, token)
                {
                    Artwork = isolated.Artwork,
                    HasCode = HasExecutableFiles(staging)
                };
                try
                {
                    var songs = ValidateSongPackage(staging, token);
                    var broken = pack.Songs.FirstOrDefault(s => s.AudioFailure ||
                        s.Findings.Any(f => f.Kind.HasFlag(SongConcern.Selection) && f.Title.EndsWith("需复核", StringComparison.Ordinal)));
                    if (broken != null)
                        throw new InvalidDataException($"来源中 PV {broken.Entry.PvId} 仍有无法验证的音轨、视频或谱面。");
                    progress?.Report("正在检查与其他已启用曲包的 PV 冲突…");
                    CheckRepairConflicts(review, songs, token, first: true);
                    if (DriveLink.LooksPartial(name) || DriveLink.LooksPartial(Path.GetFileName(source)))
                        throw new InvalidDataException("来源名称疑似增量补丁，请选择完整包。");
                }
                catch (Exception ex) when (ModLoader.IsConfigError(ex))
                {
                    review.Blocked = UserErrorMessage.From(ex);
                }
                target.Verify(token);
                return review;
            }
            catch
            {
                TryDeleteDirectory(workspace);
                throw;
            }

            string SingleRoot(string root)
            {
                var roots = FindPackageRoots(root, token);
                if (roots.Count != 1)
                    throw new InvalidDataException(roots.Count == 0
                        ? "未识别到 config.toml 和歌曲数据库，请核对完整包。"
                        : "来源中有多个模组。请先解压，再选择其中对应的单个曲包目录。");
                return roots[0];
            }
        }

        private static bool SamePackName(string a, string b)
        {
            static string Normalize(string value) => new((value ?? "").Normalize()
                .Where(Char.IsLetterOrDigit).Select(Char.ToUpperInvariant).ToArray());
            var left = Normalize(a);
            return left.Length > 0 && left == Normalize(b);
        }

        private static bool HasExecutableFiles(string staging)
        {
            var config = Toml.ToModel(File.ReadAllText(Path.Combine(staging, "config.toml")));
            return config.Keys.Any(k => k.Equals("dll", StringComparison.OrdinalIgnoreCase)) ||
                Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Any(path =>
                    Path.GetExtension(path).ToLowerInvariant() is ".dll" or ".asi" or ".exe" or ".bat" or
                    ".cmd" or ".ps1" or ".vbs" or ".lnk" or ".com" or ".scr" or ".msi" or ".js");
        }

        private static void CheckRepairConflicts(RepairComparison review, IReadOnlyList<SongEntry> songs,
            CancellationToken token, bool first)
        {
            var target = review.Target;
            ValidateImportConflicts(songs, target.Mods, token, target.Root, out var conflicts);
            if (first)
                review.Overlaps = conflicts;
            else if (!review.Overlaps.SequenceEqual(conflicts))
                throw new InvalidDataException("其他曲包的重合 PV 已变化，请重新核对。");
            if (review.Remote != null && LocalSongPack.Scan(target.Mods, token).Any(p =>
                !String.Equals(p.Folder, target.Folder, StringComparison.OrdinalIgnoreCase) &&
                review.Remote.Release.MatchesId(p.PageId)))
                throw new InvalidDataException("已发现同一发布页的另一个本地目录，请先处理重复安装。");
        }
    }
}
