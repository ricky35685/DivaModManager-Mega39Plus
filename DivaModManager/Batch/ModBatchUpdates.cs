using DivaModManager.SongPacks;
using DivaModManager.UI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Update = System.Func<System.IProgress<string>, System.Threading.CancellationToken,
    System.Threading.Tasks.Task<DivaModManager.Batch.BatchResult>>;

namespace DivaModManager.Batch
{
    // Checking the selected folders must never change an install receipt. Each
    // returned action still has to verify the local snapshot before committing.
    internal static class ModBatchUpdates
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private sealed record Installed(ModUpdater.Candidate Mod, string Name, string Version, string Stamp);
        private sealed record Source(TransferFile File, DriveLink Drive, long Size);
        private const string SongPack = "这是曲包，请在「曲包动态」中检查更新。";
        private const string Program = "包含插件、可执行文件或脚本，请核对来源并手动更新。";

        internal static async Task<IReadOnlyDictionary<string, Update>> PrepareAsync(string mods,
            IReadOnlyCollection<string> folders, IReadOnlySet<int> tracked, IProgress<string> progress,
            CancellationToken token, ModTransferCatalog catalog = null, Func<string, Task<bool>> confirmDrive = null)
        {
            token.ThrowIfCancellationRequested();
            var names = folders.Where(name => name != null).Distinct(Names).ToArray();
            var plan = new Dictionary<string, Update>(Names);
            if (names.Length == 0)
                return plan;
            try { mods = ModTransferInstaller.ModsPath(mods); }
            catch (Exception ex) when (ModLoader.IsConfigError(ex))
            {
                var blocked = Explain(BatchResult.Fail(UserErrorMessage.From(ex)));
                return names.ToDictionary(name => name, _ => blocked, Names);
            }

            progress?.Report($"正在核对 {names.Length} 个本地模组…");
            var pending = new Dictionary<string, Installed>(Names);
            await Task.Run(() =>
            {
                foreach (var name in names)
                {
                    token.ThrowIfCancellationRequested();
                    try { pending.Add(name, ReadLocal(mods, name, tracked)); }
                    catch (Exception ex) when (ModLoader.IsConfigError(ex) || ex is JsonException)
                    {
                        plan[name] = Explain(BatchResult.Review(UserErrorMessage.From(ex)));
                    }
                }
            }, token).ConfigureAwait(false);
            if (pending.Count == 0)
                return plan;

            var pages = pending.Values.Select(x => x.Mod.Page).Distinct().ToArray();
            progress?.Report($"正在检查 {pages.Length} 个模组发布页…");
            catalog ??= new ModTransferCatalog();
            var results = await catalog.LookupAsync(pages, token).ConfigureAwait(false);
            foreach (var (name, installed) in pending)
            {
                token.ThrowIfCancellationRequested();
                var result = results[installed.Mod.Page];
                try
                {
                    plan[name] = Plan(mods, installed, result, catalog.DownloadHandler, confirmDrive);
                }
                catch (Exception ex) when (ModLoader.IsConfigError(ex) || ex is FormatException)
                {
                    plan[name] = Explain(BatchResult.Review(UserErrorMessage.From(ex)));
                }
            }
            return plan;
        }

        private static Update Explain(BatchResult result) => (_, token) =>
            token.IsCancellationRequested ? Task.FromCanceled<BatchResult>(token) : Task.FromResult(result);

        private static bool IsSong(string category) =>
            Names.Equals(category, "Song") || category?.Contains("Custom Song", StringComparison.OrdinalIgnoreCase) == true ||
            category?.Contains("Additional Difficult", StringComparison.OrdinalIgnoreCase) == true;

        private static bool Reliable(DateTime? value) => value.HasValue &&
            ModUpdater.Utc(value.Value) > DateTime.UnixEpoch && ModUpdater.Utc(value.Value) <= DateTime.UtcNow.AddMinutes(5);

        private static Installed ReadLocal(string mods, string folder, IReadOnlySet<int> tracked)
        {
            if (!BatchGuard.IsFolderName(folder))
                throw new InvalidDataException("请只选择当前模组目录中的独立文件夹。");
            var root = Path.Combine(mods, folder);
            SongEditService.ValidatePathUnderRoot(mods, Path.Combine(root, "mod.json"));
            if (!Directory.Exists(root))
                throw new InvalidDataException("本地模组目录已不存在，请刷新列表。");
            if (!File.Exists(Path.Combine(root, "mod.json")))
                throw new InvalidDataException("尚未关联发布页，请先使用「获取模组资料」。");
            var mod = ModUpdater.ReadCandidate(root);
            if (mod.Page == null || !mod.Page.IsDiva && mod.Metadata.id is > 0)
                throw new InvalidDataException("发布页未关联或编号不一致，请重新获取模组资料。");
            if (mod.Page.PackKey != 0 && tracked?.Contains(mod.Page.PackKey) == true || IsSong(mod.Metadata.cat))
                throw new InvalidDataException(SongPack);
            if (!Reliable(mod.Metadata.lastupdate))
                throw new InvalidDataException("本地已安装版本的更新日期不明，请先手动核对。");
            var config = ReadConfig(root, folder);
            if (SongEditService.IsPackageRoot(root))
                throw new InvalidDataException(SongPack);
            return new Installed(mod, config.Name, config.Version, config.Stamp);
        }

        private static (string Name, string Version, string Stamp, string[] Roots) ReadConfig(
            string root, string fallback, bool incoming = false)
        {
            var path = Path.Combine(root, "config.toml");
            SongEditService.ValidatePathUnderRoot(root, path);
            var values = ModTransferInstaller.ValidateConfig(root, out var config);
            // ResourceIncludes rejects declared plugins even with a disguised extension.
            var includes = config.ResourceIncludes;
            string[] mounts = values.ContainsKey("include") ? includes.Select(relative =>
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(relative, root))).Distinct(Names).ToArray() : [root];
            if (incoming && (mounts.Length == 0 || mounts.Any(directory => !Directory.Exists(directory))))
                throw new InvalidDataException("完整包中缺少配置声明的资源目录，请手动核对。");
            if (SongPackRow.CompareVersions(config.Version, "0") == null)
                throw new InvalidDataException("模组版本缺失或无法比较，请手动核对版本。");
            return (LocalSongPack.Value(values, "name") ?? fallback, config.Version, config.ContentStamp, mounts);
        }

        private static Update Plan(string mods, Installed installed, ModTransferResult result,
            Func<HttpMessageHandler> handler, Func<string, Task<bool>> confirmDrive)
        {
            if (result.Error != null)
                return Explain(BatchResult.Fail(result.Error));
            if (result.IsSongPack || IsSong(result.Diva?.PostType) || IsSong(result.Banana?.CategoryName))
                return Explain(BatchResult.Review(SongPack));

            var local = installed.Mod.Metadata;
            var notice = result.Banana == null ? null : ModTransferMetadata.Latest(result.Banana);
            if (result.Banana?.HasUpdates == false && notice == null)
                return Explain(BatchResult.Skip("发布页没有更新记录。"));
            // A page edit alone is not a release. DMA supplies a single post timestamp.
            var date = notice?.DateAdded ?? result.Diva?.Time;
            if (!Reliable(date))
                return Explain(BatchResult.Review("没有可靠的发布更新日期，请手动核对版本。"));
            var stamp = ModUpdater.Utc(date.Value);
            if (stamp <= ModUpdater.Utc(local.lastupdate.Value))
                return Explain(BatchResult.Skip("本地已是此版本或更新版本。"));
            if (local.skippedupdate is DateTime skipped && ModUpdater.Utc(skipped) >= stamp)
                return Explain(BatchResult.Skip("已按你的选择跳过此版本。"));
            if (!String.IsNullOrWhiteSpace(notice?.Version) &&
                SongPackRow.CompareVersions(installed.Version, notice.Version) is not < 0)
                return Explain(BatchResult.Review("无法确认发布版本比本地版本新，请手动核对。"));

            var change = ModUpdater.Available(local, result);
            if (change == null || change.Stamp != stamp || ModTransferPage.From(change.Incoming) != installed.Mod.Page)
                return Explain(BatchResult.Review("无法确认更新来源与版本。"));
            var source = SelectFile(result, ModUpdater.Utc(local.lastupdate.Value), notice?.Version);
            // Preserve metadata that was not supplied by this response. Clear only
            // the obsolete skipped release after the actual folder swap.
            var incoming = change.Incoming;
            incoming.lastupdate = stamp;
            incoming.preview ??= local.preview;
            incoming.submitter ??= local.submitter;
            incoming.avi ??= local.avi;
            incoming.upic ??= local.upic;
            incoming.caticon ??= local.caticon;
            incoming.description ??= local.description;
            if (String.IsNullOrWhiteSpace(incoming.cat))
                incoming.cat = local.cat;
            return (progress, token) => Task.Run(async () =>
            {
                try { return await ExecuteAsync(mods, installed, change, source, handler, confirmDrive, progress, token); }
                catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException)
                {
                    token.ThrowIfCancellationRequested();
                    return BatchResult.FromValidation(ex);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    return BatchResult.Fail("下载超时，请检查网络后重试。");
                }
            }, token);
        }

        private static Source SelectFile(ModTransferResult result, DateTime installed, string version)
        {
            var banana = result.Banana;
            var count = (banana?.Files?.Count ?? 0) + (banana?.AlternateFileSources?.Count ?? 0) +
                (result.Diva?.Files?.Count ?? 0);
            if (count != 1 || result.Diva?.FileNames?.Count > 1)
                throw new InvalidDataException(count == 0 ? "发布页没有可用的下载文件。" : "提供了多个文件或下载来源，请手动选择完整包。");

            var alternate = banana?.AlternateFileSources?.FirstOrDefault();
            var original = banana?.Files?.FirstOrDefault();
            var file = alternate != null ? new TransferFile(alternate.DisplayDescription, alternate.Url) :
                (banana != null ? TransferDialog.FilesFor(banana.Files) : TransferDialog.FilesFor(result.Diva)).SingleOrDefault();
            if (file == null || !PackSource.IsWebUrl(file.FileUrl) || file.FileUrl.Scheme != Uri.UriSchemeHttps ||
                !file.FileUrl.IsDefaultPort)
                throw new InvalidDataException("未找到可核对的下载链接，请查看发布页。");
            if (file.ContainsExe || ModTransferInstaller.IsProgram(file.FileName))
                throw new InvalidDataException(Program);
            if (DriveLink.LooksPartial(file.FileName) || DriveLink.LooksPartial(file.Description))
                throw new InvalidDataException("文件可能只是补丁，请手动选择完整包。");
            var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (extension is ".zip" or ".7z" or ".rar" && !BatchPackSource.EligibleFile(file.FileName, version))
                throw new InvalidDataException("文件名与发布版本不符，或文件可能是分卷、补丁或下载说明。");

            var drive = DriveLink.Parse(file.FileUrl.AbsoluteUri);
            if (drive?.IsFolder == true)
                throw new InvalidDataException("Google Drive 分享的是文件夹，请手动选择完整包。");
            if (drive == null)
            {
                if (alternate != null || banana != null && ModTransferPage.BananaFileId(file.FileUrl) == 0)
                    throw new InvalidDataException("备用地址无法确认为公开的 Google Drive 文件，请手动选择。");
                if (extension is not ("" or ".zip" or ".7z" or ".rar"))
                    throw new InvalidDataException("请手动选择 ZIP、7z 或 RAR 完整包。");
                if (original != null && !String.IsNullOrWhiteSpace(original.Id) &&
                    (!Int32.TryParse(original.Id, out var id) || ModTransferPage.BananaFileId(file.FileUrl) != id))
                    throw new InvalidDataException("文件编号与下载地址不一致。");
            }
            if (original?.DateAddedLong > 0 && (!Reliable(original.DateAdded) || ModUpdater.Utc(original.DateAdded) <= installed))
                throw new InvalidDataException("文件上传日期无法确认比本地版本新，请核对发布页。");
            return new Source(file, drive, original?.Filesize ?? 0);
        }

        private sealed class DownloadStatus(IProgress<string> output) :
            IProgress<DownloadProgress>, IProgress<PackTransferProgress>
        {
            public void Report(DownloadProgress value) => Report(value.DownloadedBytes, value.TotalBytes);
            public void Report(PackTransferProgress value) => Report(value.Received, value.Length ?? 0);

            private void Report(long bytes, long length) => output?.Report(length > 0
                ? $"正在下载…  {100.0 * bytes / length:0.#}%  ·  {StringConverters.FormatSize(bytes)}"
                : $"正在下载…  {StringConverters.FormatSize(bytes)}");
        }

        private static async Task<BatchResult> ExecuteAsync(string mods, Installed installed, ModUpdater.Pending change,
            Source source, Func<HttpMessageHandler> handler, Func<string, Task<bool>> confirmDrive,
            IProgress<string> progress, CancellationToken token)
        {
            var mod = installed.Mod;
            var folder = Path.GetFileName(mod.Path);
            token.ThrowIfCancellationRequested();
            progress?.Report("正在核对本地文件…");
            BatchGuard.CheckTarget(mods, folder, token);
            var target = RepairTarget.Capture(mods, mod.Path, token);
            if (!ModUpdater.ReadCandidate(mod.Path).Original.AsSpan().SequenceEqual(mod.Original) ||
                new ModConfiguration(Path.Combine(mod.Path, "config.toml")).ContentStamp != installed.Stamp)
                return BatchResult.Review("本地资料或配置已变更，请重新检查更新。");
            if (InspectFiles(mod.Path, null, token) is string reason)
                return BatchResult.Review(reason);

            var status = new DownloadStatus(progress);
            progress?.Report("正在下载模组…");
            if (source.Drive != null)
            {
                string confirmedName = null;
                async Task<bool> Confirm(string label)
                {
                    token.ThrowIfCancellationRequested();
                    confirmedName = BatchPackSource.FileFromWarning(label);
                    if (confirmDrive == null || !BatchPackSource.EligibleFile(confirmedName, change.Notice?.Version))
                        return false;
                    return await confirmDrive($"「{folder}」  {label}").ConfigureAwait(false);
                }

                using var client = new PackDownloadClient(handler?.Invoke());
                try
                {
                    using var archive = await client.DownloadAsync(new PackDownloadLink(source.Drive), mods,
                        Confirm, status, token).ConfigureAwait(false);
                    if (confirmedName != null && !Names.Equals(confirmedName, archive.Name))
                        return BatchResult.Review("下载文件与 Google Drive 确认的文件名不一致。");
                    return Install(archive.FilePath, archive.Name);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    return BatchResult.Review("Google Drive 的下载警告尚未确认，请手动核对文件。");
                }
            }

            using var custom = handler == null ? null : new HttpClient(handler());
            using var download = await ModTransferArchive.DownloadDirectAsync(custom, source.File, mods,
                change.Incoming, status, token).ConfigureAwait(false);
            return Install(download.FilePath, download.ReportedName ?? source.File.FileName);

            BatchResult Install(string path, string actualName)
            {
                token.ThrowIfCancellationRequested();
                if (!BatchPackSource.EligibleFile(actualName, change.Notice?.Version))
                    return BatchResult.Review("实际下载的文件名或版本不符，请手动核对完整包。");
                if (source.Size > 0 && new FileInfo(path).Length != source.Size)
                    return BatchResult.Review("下载大小与发布页不一致，请重新核对文件。");

                progress?.Report("正在解压并核对模组名称、版本和内容…");
                using var stage = ModTransferInstaller.Prepare([path], mods, null, token);
                if (stage.SinglePackage is not { } package)
                    return BatchResult.Review("压缩包包含多个模组，请手动选择要替换的目录。");
                var candidate = ReadConfig(package.Folder, package.Name, true);
                if (InspectFiles(package.Folder, candidate.Roots, token) is string warning)
                    return BatchResult.Review(warning);
                if (!Names.Equals(installed.Name, candidate.Name))
                    return BatchResult.Review("压缩包中的模组名称与本地模组不符。");
                if (SongPackRow.CompareVersions(installed.Version, candidate.Version) is not < 0 ||
                    !String.IsNullOrWhiteSpace(change.Notice?.Version) &&
                    SongPackRow.CompareVersions(candidate.Version, change.Notice.Version) != 0 ||
                    !BatchPackSource.EligibleFile(actualName, candidate.Version))
                    return BatchResult.Review("压缩包中的版本不高于本地版本，或与发布说明不符。");
                if (File.Exists(Path.Combine(package.Folder, "mod.json")))
                {
                    var bundled = ModUpdater.ReadCandidate(package.Folder);
                    if (IsSong(bundled.Metadata.cat) || (bundled.Metadata.homepage != null || bundled.Metadata.id.HasValue) &&
                        bundled.Page != mod.Page)
                        return BatchResult.Review("压缩包自带的模组资料与发布页不一致。");
                }

                token.ThrowIfCancellationRequested();
                progress?.Report("正在备份旧目录并安装更新…");
                var result = stage.ReplaceChecked(mod.Path, mod.Original, change.Incoming, installed.Stamp, token, () =>
                {
                    BatchGuard.CheckTarget(mods, folder, token);
                    if (target != RepairTarget.Capture(mods, mod.Path, token))
                        throw new InvalidDataException("下载期间本地模组内容已变化，请重新检查更新。");
                    BatchGuard.CheckGameStopped(mods);
                });
                return result.Success ? BatchResult.Done(
                    $"{installed.Version}  →  {candidate.Version}  ·  已备份旧目录并保留启用状态。", result.BackupPath) :
                    BatchResult.Fail(result.Message, result.BackupPath, result.BackupPath != null);
            }
        }

        private static string InspectFiles(string root, string[] incomingMounts, CancellationToken token)
        {
            var queue = new Stack<DirectoryInfo>();
            queue.Push(new DirectoryInfo(root));
            var data = incomingMounts == null;
            while (queue.TryPop(out var directory))
            {
                token.ThrowIfCancellationRequested();
                foreach (var item in directory.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                        return "模组目录中有链接或联接点，请手动核对。";
                    if (item is DirectoryInfo child)
                    {
                        queue.Push(child);
                        continue;
                    }
                    var name = item.Name.ToLowerInvariant();
                    if (ModTransferInstaller.IsProgram(name))
                        return Program;
                    if (name is "mod_pv_db.txt" or "mod_nc_pv_db.txt" or "nc_db.toml")
                        return SongPack;
                    if (name == "config.toml" && !Names.Equals(directory.FullName, root))
                        return "目录中还有其他模组配置，请手动核对。";
                    if (!data && name is not ("mod.json" or "config.toml") && !name.StartsWith("preview.", StringComparison.Ordinal) &&
                        !name.StartsWith("readme", StringComparison.Ordinal) && item is FileInfo { Length: > 0 })
                        data = incomingMounts.Any(mount => item.FullName.StartsWith(
                            mount + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
                }
            }
            return data ? null : "配置声明的目录中未找到可安装的模组内容。";
        }
    }
}
