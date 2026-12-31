using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DivaModManager.SongPacks;
using Microsoft.Win32;

namespace DivaModManager.UI
{
    public partial class SongPackWindow
    {
        private void Change(Func<PackPreference, PackPreference> update, string message)
        {
            if (Selected is not SongPackRow row)
                return;
            try
            {
                session.Change(row.Id, update);
                Status(message);
            }
            catch (Exception ex) { Report(ex); }
        }

        private void Follow_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            if (row.Following)
                Change(p => p with { FollowedAt = null }, row.Installed ? "已取消关注，已安装曲包仍会检查更新。" : "已取消关注。");
            else
            {
                Change(p => p.Follow(row.Release), $"已关注 {row.Title}，后续更新将出现在“待更新”。");
                if (view == PackView.New)
                    Navigate(PackView.Following, row.Key);
            }
        }

        private void Seen_Click(object sender, RoutedEventArgs e) =>
            Change(p => p with { Seen = true }, "已读，可从“全部曲包”重新找到。");

        private void ReadAll_Click(object sender, RoutedEventArgs e)
        {
            var ids = Packs.Items.OfType<ListItem>().Where(i => i.Row.IsNew).Select(i => i.Row.Id).ToArray();
            if (ids.Length == 0 || MessageBox.Show(this,
                $"将当前显示的 {ids.Length} 个新发布标为已读？\n其余曲包、安装记录及更新提醒不会改变。",
                "标为已读", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            try
            {
                session.Change(ids, p => p with { Seen = true });
                Status($"已将 {ids.Length} 个新发布标为已读。");
            }
            catch (Exception ex) { Report(ex); }
        }

        private void Ignore_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            Change(p => p with { Ignored = !p.Ignored },
                row.Preference.Ignored ? $"已恢复 {row.Title}。" : $"已忽略 {row.Title}，可在“已忽略”中恢复。");
        }

        private void Skip_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            Change(p => p with { Skipped = row.Skipped ? null : row.Release.Stamp },
                row.Skipped ? "已恢复本次更新提醒。" : "已跳过本次更新，本地版本未改变。");
        }

        private void RemovePending_Click(object sender, RoutedEventArgs e) =>
            Change(p => p with { Pending = null }, "已移出待导入，本地版本未改变。");

        private void Custom_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SongPackDialog(this, "保存网盘链接",
                "粘贴此曲包的 HTTP 或 HTTPS 分享链接。只保存在本机，清空后保存可移除。", "保存", Selected.Preference.CustomUrl ?? "");
            if (dialog.ShowDialog() != true)
                return;
            if (dialog.Answer.Length > 0 && !PackSource.TryParse(dialog.Answer, out _))
            {
                MessageBox.Show(this, "链接无效，请使用完整的 HTTP 或 HTTPS 分享地址。", "网盘链接");
                return;
            }
            Change(p => p with { CustomUrl = dialog.Answer.Length == 0 ? null : dialog.Answer }, "已保存下载来源。");
        }

        private bool OpenWeb(string address)
        {
            if (!PackSource.TryParse(address, out var url))
            {
                Status("此链接不是有效的网页地址。", true);
                return false;
            }
            try
            {
                Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
                return true;
            }
            catch (Exception ex)
            {
                Global.logger?.WriteLine(ex.Message, LoggerType.Warning);
                Status("无法打开链接，请检查默认浏览器。", true);
                return false;
            }
        }

        private void Page_Click(object sender, RoutedEventArgs e) => OpenWeb($"https://gamebanana.com/mods/{Selected.Id}");

        private void Source_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            if (sender is not Button { DataContext: PackSource source } || row?.Release == null)
                return;
            if (row.Preference.Pending is PendingPack pending && pending.Revision.Stamp != row.Release.Stamp &&
                MessageBox.Show(this, $"原有待导入记录是 {pending.Revision.Label}。改为跟踪当前发布的 {row.RemoteText}？",
                    "更换待导入版本", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            if (!OpenWeb(source.Url))
                return;
            try
            {
                session.Change(row.Id, p => p.Queue(row.Release, $"{source.Provider}  ·  {source.DisplayLabel}"));
                Navigate(PackView.Pending, row.Key);
                Status("已在浏览器打开链接。下载完成后，将完整包拖入此窗口。");
            }
            catch (Exception ex) { Report(ex); }
        }

        private void OpenFolder(string path)
        {
            if (!Directory.Exists(path))
            {
                Status("目录不存在或已移走，请刷新后重试。", true);
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo(Path.GetFullPath(path)) { UseShellExecute = true });
            }
            catch (Exception ex) { Report(ex); }
        }

        private void Local_Click(object sender, RoutedEventArgs e) =>
            OpenFolder(Path.Combine(session.ModsFolder, Selected.Local.Folder));

        private void Backup_Click(object sender, RoutedEventArgs e) =>
            OpenFolder(Selected.Preference.History.FirstOrDefault(entry => Directory.Exists(entry.Backup))?.Backup);

        private async void AddPage_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SongPackDialog(this, "添加发布页", "粘贴 GameBanana 曲包地址或数字编号，例如 https://gamebanana.com/mods/123456 。",
                "查找并关注", "");
            if (dialog.ShowDialog() == true)
            {
                if (SongPackRelease.TryGetId(dialog.Answer, out var id))
                    await LocateAsync(id, true);
                else
                    MessageBox.Show(this, "请填写有效的 GameBanana 模组地址或编号。", "添加发布页");
            }
        }

        private void StartOperation(string text)
        {
            operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            ShowProgress();
            Status(text);
        }

        private void EndOperation()
        {
            operation?.Dispose();
            operation = null;
            ShowProgress();
            if (closeAfterOperation)
                Close();
        }

        private async Task LocateAsync(int id, bool follow, LocalSongPack link = null)
        {
            StartOperation("正在查找发布页…");
            try
            {
                if (!session.Catalog.Releases.ContainsKey(id) || session.Catalog.Unavailable.Contains(id))
                    await session.LookupAsync(id, operation.Token);
                var release = session.Catalog.Releases[id];
                if (link != null)
                {
                    if (!ConfirmLink(release, link))
                        return;
                    session.Link(id, link);
                }
                if (follow)
                    session.Change(id, p => p.Follow(release));
                var target = session.Preferences.Get(id).Ignored ? PackView.Ignored :
                    link != null ? PackView.Installed : follow ? PackView.Following : PackView.All;
                Navigate(target, id.ToString());
                Status(link != null ? $"已将 {link.Folder} 关联到 {release.Title}。" :
                    follow ? $"已关注 {release.Title}。" : $"已定位 {release.Title}。");
            }
            catch (Exception ex) { Report(ex); }
            finally { EndOperation(); }
        }

        private bool ConfirmLink(SongPackRelease release, LocalSongPack local) =>
            MessageBox.Show(this, $"将本地目录“{local.Folder}”关联到以下发布页？\n\n{release.Title}\n{release.Author}  ·  #{release.Id}\n\n" +
                "仅保存跟踪关系，不会写入曲包或标记为已更新。", "核对曲包关联",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;

        private async void Link_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            try
            {
                if (row.Id == 0)
                {
                    var options = session.Rows.Where(r => r.Release != null && !r.Installed && !r.Unavailable && !r.Preference.Ignored)
                        .OrderByDescending(r => SimilarName(r.Title, row.Local.Name)).ThenBy(r => r.Title)
                        .Select(r => new PackOption(r.Title, $"{r.Author}   ·   #{r.Id}   ·   {r.RemoteText}", r.Id)).ToArray();
                    var dialog = new SongPackDialog(this, "关联 GameBanana 发布页",
                        $"{row.Local.Folder}\n搜索发布页名称、作者，或直接粘贴网址和编号。", "核对关联", "", options, true);
                    if (dialog.ShowDialog() == true)
                    {
                        var id = SongPackRelease.TryGetId(dialog.Answer, out var input) ? input : (int)dialog.Selected;
                        await LocateAsync(id, false, row.Local);
                    }
                }
                else if (row.Installed)
                {
                    session.Link(row.Id, null);
                    Navigate(PackView.Installed, "local:" + row.Local.Folder);
                    Status("已解除关联，保留原文件。");
                }
                else
                {
                    var options = session.Rows.Where(r => r.Id == 0)
                        .OrderByDescending(r => SimilarName(r.Local.Name, row.Title) || SimilarName(r.Local.Folder, row.Title))
                        .ThenBy(r => r.Local.Folder)
                        .Select(r => new PackOption(r.Local.Folder, $"{r.Local.Name}   ·   {r.Author}   ·   {r.VersionText}", r.Local)).ToArray();
                    var dialog = new SongPackDialog(this, "关联已有目录",
                        $"{row.Title}\n搜索已安装但未关联的曲包。相似名称会排在前面。", "核对关联", "", options);
                    if (dialog.ShowDialog() == true)
                        await LocateAsync(row.Id, false, (LocalSongPack)dialog.Selected);
                }
            }
            catch (Exception ex) { Report(ex); }
        }

        private static bool SimilarName(string a, string b) => !String.IsNullOrWhiteSpace(a) &&
            !String.IsNullOrWhiteSpace(b) && (a.Contains(b, StringComparison.OrdinalIgnoreCase) ||
            b.Contains(a, StringComparison.OrdinalIgnoreCase));

        private PackRevision SelectRevision(SongPackRow row, PackInspection preview)
        {
            var remote = row.Release;
            var pending = row.Preference.Pending?.Revision;
            var configured = preview == null ? row.Local.Version : preview.ConfigVersion;
            var choices = new List<PackOption>();
            if (pending != null && pending.Stamp != remote.Stamp)
                choices.Add(new PackOption(pending.Label, "上次打开下载链接时的版本，作者已再发更新。", pending));
            choices.Add(new PackOption(remote.VersionLabel, $"作者当前发布  ·  {row.UpdatedText}", PackRevision.From(remote)));
            if (remote.Previous is PackRevision previous && previous.Updated != pending?.Updated &&
                previous.Updated < remote.Updated)
                choices.Add(new PackOption(previous.Label, $"上一次更新公告  ·  {SongPackRelease.FormatDate(previous.Updated)}", previous));
            choices.Add(new PackOption("其他版本…", "手动填写版本号或日期，保留当前更新提醒。", "custom"));
            var prompt = preview == null
                ? $"{row.Title}\n本地目录  {row.Local.Folder}\n请确认已手动装好的版本。此操作只修改记录。"
                : $"选中的发布页  {row.Title}\n包内名称  {preview.Name}  ·  {preview.Author ?? "未填写作者"}\n" +
                    $"目标目录  {preview.Folder}\n共 {preview.Total} 首  ·  新增 {preview.Added} 首  ·  移除 {preview.Removed} 首" +
                    (preview.BackupPath == null ? "" : $"\n\n将完整替换原目录并保留启用状态。本地改动保存在备份中。\n{preview.BackupPath}") +
                    (preview.Removed > 0 ? "\n注意：有旧歌曲将被移除，请确认拖入的是完整包。" : "") +
                    (preview.HasPlugin ? "\n注意：此包包含 DLL 或插件配置，请核对来源。" : "");
            var matches = LocalSongPack.SameVersion(configured, remote.Version);
            prompt += $"\n\n配置版本  {configured ?? "未填写"}。请选择实际安装的版本。";
            var dialog = new SongPackDialog(this, preview == null ? "记录已装版本" : "核对完整曲包",
                prompt, preview == null ? "确认记录" : preview.BackupPath == null ? "安装并记录" : "备份并更新",
                options: choices, requireSelection: !matches || (pending != null && pending.Stamp != remote.Stamp) ||
                    preview?.Removed > 0 || preview?.HasPlugin == true);
            if (dialog.ShowDialog() != true)
                return null;
            if (dialog.Selected is PackRevision revision)
                return revision;
            var input = new SongPackDialog(this, "记录其他版本", "输入实际的版本号或作者发布的日期。", "确认", configured ?? "");
            if (input.ShowDialog() != true || String.IsNullOrWhiteSpace(input.Answer))
                return null;
            return new PackRevision(null, input.Answer, 0);
        }

        private void Record_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            var revision = SelectRevision(row, null);
            if (revision == null)
                return;
            try
            {
                if (LocalSongPack.Read(Path.Combine(session.ModsFolder, row.Local.Folder)) != row.Local)
                    throw new InvalidDataException("本地曲包已变化，请刷新后重新核对版本。");
                session.Change(row.Id, p => p.Record(new InstalledPack(row.Local.Folder, row.Local.Version, revision,
                    "手动确认", DateTimeOffset.UtcNow, null)));
                Status($"已记录 {row.Title} 的本地版本 {revision.Label}。");
            }
            catch (Exception ex) { Report(ex); }
        }

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            e.Handled = true;
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && CanImport()
                ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private async void Window_Drop(object sender, DragEventArgs e)
        {
            e.Handled = true;
            if (!CanImport())
                return;
            if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths)
                await ImportAsync(paths[0]);
            else
                Status("请一次拖入一个完整曲包。", true);
        }

        private bool CanImport() => operation == null && !session.Refreshing && Selected?.Release != null &&
            ImportPanel.Visibility == Visibility.Visible && !loading;

        private async void Import_Click(object sender, RoutedEventArgs e)
        {
            if (!CanImport())
                return;
            var dialog = new OpenFileDialog
            {
                Title = "选择完整曲包 · " + Selected.Title,
                Filter = "完整曲包 (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar",
                CheckFileExists = true,
                Multiselect = false
            };
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(downloads))
                dialog.InitialDirectory = downloads;
            if (dialog.ShowDialog(this) == true)
                await ImportAsync(dialog.FileName);
        }

        private async Task ImportAsync(string path)
        {
            var row = Selected;
            StartOperation("正在解包、核对歌曲文件和 PV ID，确认前不会替换原目录…");
            PackRevision revision = null;
            PackInspection inspection = null;
            try
            {
                ImportingChanged?.Invoke(true);
                var request = new PackImportRequest(row.Release, row.Local, preview => Dispatcher.Invoke(() =>
                {
                    operation.Token.ThrowIfCancellationRequested();
                    inspection = preview;
                    revision = SelectRevision(row, preview);
                    return revision;
                }));
                var result = await new SongEditService().ImportTrackedPackAsync(path, session.ModsFolder, request, operation.Token);
                if (!result.Success)
                {
                    Status("导入失败，未推进版本记录。", true);
                    MessageBox.Show(this, result.Message, "导入未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                ModsChanged = true;
                var source = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                if (row.Preference.Pending is PendingPack opened && opened.Revision == revision)
                    source += $"  ·  上次打开 {opened.Source}";
                var entry = new InstalledPack(inspection.Folder, inspection.ConfigVersion, revision,
                    source, DateTimeOffset.UtcNow, result.BackupPath);
                try
                {
                    session.Change(row.Id, p => p.Record(entry));
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, $"曲包已安装，但记录保存失败。请核对目录后手动记录版本。\n{UserErrorMessage.From(ex)}",
                        "曲包动态", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                await session.ScanAsync(CancellationToken.None);
                Navigate(PackView.Installed, row.Key);
                Status(result.Message + (result.BackupPath == null ? "" : "，旧目录已备份。可在安装记录中打开。"));
            }
            catch (Exception ex) { Report(ex); }
            finally
            {
                ImportingChanged?.Invoke(false);
                EndOperation();
            }
        }
    }
}
