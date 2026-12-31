using DivaModManager.UI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager
{
    public static class ModUpdater
    {
        internal sealed record Candidate(string Path, ModTransferPage Page, Metadata Metadata, byte[] Original);
        internal sealed record Pending(DateTime Stamp, Metadata Incoming, GameBananaItemUpdate Notice);

        public static async Task CheckForUpdates(string path, MainWindow main)
        {
            if (!Directory.Exists(path))
            {
                Global.logger?.WriteLine("请先在「游戏设置」中指定游戏与模组目录。", LoggerType.Warning);
                return;
            }
            try
            {
                path = ModTransferInstaller.ModsPath(path);
                var tracked = await main.BeginPackCheckAsync(path);
                using var cancellation = new CancellationTokenSource();
                var token = cancellation.Token;
                var wait = new ProgressBox(cancellation) { Title = "检查模组更新" };
                var warnings = new List<string>();
                List<Candidate> installed;
                IReadOnlyDictionary<ModTransferPage, ModTransferResult> remote;
                try
                {
                    wait.BeginProcessing("正在读取本地模组资料…", "已关联的曲包由「曲包动态」单独检查。");
                    wait.Show();
                    installed = await Task.Run(() => ReadCandidates(path, tracked, warnings.Add, token), token);
                    var pages = installed.Select(mod => mod.Page).Distinct().ToArray();
                    wait.BeginProcessing("正在检查发布页…",
                        $"GameBanana {pages.Count(p => !p.IsDiva)} 个  ·  Diva 云盘 {pages.Count(p => p.IsDiva)} 个");
                    remote = await new ModTransferCatalog().LookupAsync(pages, token);
                    token.ThrowIfCancellationRequested();
                }
                finally { wait.Complete(); }

                foreach (var warning in warnings)
                    Global.logger?.WriteLine(warning, LoggerType.Warning);
                var changes = 0;
                var failed = warnings.Count;
                foreach (var mod in installed)
                {
                    var item = remote[mod.Page];
                    var name = Path.GetFileName(mod.Path);
                    if (item.Error != null)
                    {
                        failed++;
                        Global.logger?.WriteLine($"「{name}」检查失败。{item.Error}", LoggerType.Warning);
                        continue;
                    }
                    // A category can have changed since the cached local sidecar.
                    if (item.IsSongPack)
                    {
                        Global.logger?.WriteLine($"请在「曲包动态」中关联并检查「{name}」。", LoggerType.Info);
                        continue;
                    }
                    try
                    {
                        var update = Available(mod.Metadata, item);
                        if (update == null)
                            continue;
                        changes++;
                        await ReviewAsync(main, path, mod, item, update);
                    }
                    catch (OperationCanceledException)
                    {
                        Global.logger?.WriteLine($"已取消更新「{name}」。", LoggerType.Info);
                    }
                    catch (Exception error)
                    {
                        failed++;
                        ModDownloader.ReportFailure(error, $"更新「{name}」失败");
                    }
                }
                var summary = installed.Count == 0 ? "没有需要单独检查的普通模组。" :
                    changes == 0 ? "未发现新的模组更新。" : $"检查完毕，共发现 {changes} 个待核对的模组更新。";
                if (failed > 0)
                    summary = $"检查完毕，发现 {changes} 个待核对的更新，{failed} 个模组未能检查或更新。请查看上方提示。";
                Global.logger?.WriteLine(summary, failed > 0 ? LoggerType.Warning : LoggerType.Info);
            }
            catch (OperationCanceledException)
            {
                Global.logger?.WriteLine("已取消检查普通模组更新。", LoggerType.Info);
            }
            catch (Exception error)
            {
                Global.logger?.WriteLine($"无法检查模组更新。{UserErrorMessage.From(error)}", LoggerType.Error);
            }
        }

        internal static List<Candidate> ReadCandidates(string mods, IReadOnlySet<int> tracked,
            Action<string> warn, CancellationToken token)
        {
            var result = new List<Candidate>();
            foreach (var directory in new DirectoryInfo(mods).EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                var file = new FileInfo(Path.Combine(directory.FullName, "mod.json"));
                if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                try
                {
                    var candidate = ReadCandidate(directory.FullName);
                    var page = candidate.Page;
                    if (page == null)
                    {
                        if (candidate.Metadata.homepage != null || candidate.Metadata.id.HasValue)
                            warn($"「{directory.Name}」关联地址无效或编号不一致，请重新获取模组资料。");
                        continue;
                    }
                    if (page.PackKey != 0 && tracked.Contains(page.PackKey))
                        continue;
                    result.Add(candidate);
                }
                catch (Exception error) when (ModLoader.IsConfigError(error) || error is JsonException)
                {
                    warn($"「{directory.Name}」模组资料读取失败。{UserErrorMessage.From(error)}");
                }
            }
            return result;
        }

        internal static Candidate ReadCandidate(string folder)
        {
            var file = new FileInfo(Path.Combine(folder, "mod.json"));
            SongEditService.ValidatePathUnderRoot(folder, file.FullName);
            if (file.Length > 16 * 1024 * 1024)
                throw new InvalidDataException("模组资料文件过大。");
            var bytes = File.ReadAllBytes(file.FullName);
            var metadata = ModTransferMetadata.Read(bytes);
            return new Candidate(folder, ModTransferPage.From(metadata), metadata, bytes);
        }

        internal static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

        internal static Pending Available(Metadata local, ModTransferResult item)
        {
            var notice = item.Banana == null ? null : ModTransferMetadata.Latest(item.Banana);
            if (item.Banana != null && notice == null && item.Banana.HasUpdates != true)
                return null;
            var incoming = item.Banana != null ? ModTransferMetadata.From(item.Banana) : ModTransferMetadata.From(item.Diva);
            var date = notice?.DateAdded ?? incoming.lastupdate;
            if (date == null || local.lastupdate is DateTime installed && Utc(installed) >= Utc(date.Value) ||
                local.skippedupdate is DateTime skipped && Utc(skipped) >= Utc(date.Value))
                return null;
            // A missing local timestamp is unknown, never evidence of a successful update.
            return new Pending(Utc(date.Value), incoming, notice);
        }

        internal static void Skip(Candidate mod, DateTime stamp)
        {
            var metadata = ModTransferMetadata.Read(mod.Original);
            metadata.skippedupdate = stamp;
            var path = Path.Combine(mod.Path, "mod.json");
            SongEditService.ValidatePathUnderRoot(mod.Path, path);
            ModConfiguration.WriteAtomic(path, ModTransferMetadata.Merge(mod.Original, metadata), mod.Original);
        }

        private static async Task ReviewAsync(MainWindow main, string mods, Candidate mod,
            ModTransferResult item, Pending change)
        {
            var name = Path.GetFileName(mod.Path);
            var prompt = mod.Metadata.lastupdate == null
                ? $"「{name}」没有本地安装日期，请核对是否需要更新。"
                : $"「{name}」有可用更新。";
            prompt += "请选完整包。原模组将备份到模组目录旁的 .DivaModManager-Backups\\Mods。";
            var dialog = item.Diva != null
                ? new ChangelogBox(item.Diva, name, prompt, true)
                : new ChangelogBox(change.Notice ?? new GameBananaItemUpdate
                {
                    Title = "发布页有变动",
                    Text = "作者未提供更新说明，请先核对发布页和本地版本。"
                }, name, prompt, change.Incoming.preview, true);
            dialog.ShowDialog();
            if (dialog.Skip)
            {
                Skip(mod, change.Stamp);
                Global.logger?.WriteLine($"已跳过「{name}」本次更新。", LoggerType.Info);
                return;
            }
            if (!dialog.YesNo)
                return;
            var file = item.Diva != null
                ? ModDownloader.ChooseDiva(item.Diva)
                : ModDownloader.ChooseBanana(main, item.Banana.Files, item.Banana.AlternateFileSources,
                    name, change.Incoming, true);
            if (file != null)
                await ModDownloader.TransferAsync(main, file, mods, name, change.Incoming, mod.Path, mod.Original);
        }
    }
}
