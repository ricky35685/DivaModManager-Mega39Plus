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
        private bool Change(SongPackRow row, Func<PackPreference, PackPreference> update, string message)
        {
            // A modal dialog pumps dispatcher messages. A refresh can replace
            // the current row while the user is editing a link or a version.
            if (row == null || !ReferenceEquals(Selected, row))
            {
                Status("曲包信息已刷新，未保存改动。请核对选中的曲包后重试。", true);
                return false;
            }
            try
            {
                session.Change(row.Id, update);
                Status(message);
                return true;
            }
            catch (Exception ex) { Report(ex); return false; }
        }

        private void Follow_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            if (row.Following)
                Change(row, p => p with { FollowedAt = null }, row.Installed ? "已取消关注，已安装曲包仍会检查更新。" : "已取消关注。");
            else
            {
                if (Change(row, p => p.Follow(row.Release), $"已关注 {row.Title}，后续更新将出现在“待更新”。") &&
                    view == PackView.New)
                    Navigate(PackView.Following, row.Key);
            }
        }

        private void Seen_Click(object sender, RoutedEventArgs e) =>
            Change(Selected, p => p with { Seen = true }, "已读，可从“全部曲包”重新找到。");

        private void ReadAll_Click(object sender, RoutedEventArgs e)
        {
            var ids = Packs.Items.OfType<ListItem>().Where(i => i.Row.IsNew).Select(i => i.Row.Id).ToArray();
            if (ids.Length == 0 || ManagerPrompt.Show(this,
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
            Change(row, p => p with { Ignored = !p.Ignored },
                row.Preference.Ignored ? $"已恢复 {row.Title}。" : $"已忽略 {row.Title}，可在“已忽略”中恢复。");
        }

        private void Skip_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            Change(row, p => p with { Skipped = row.Skipped ? null : row.Release.Stamp },
                row.Skipped ? "已恢复本次更新提醒。" : "已跳过本次更新，本地版本未改变。");
        }

        private void RemovePending_Click(object sender, RoutedEventArgs e) =>
            Change(Selected, p => p with { Pending = null }, "已移出待导入，本地版本未改变。");

        private void Custom_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            var dialog = new SongPackDialog(this, "保存网盘链接",
                $"{row.Title}\n粘贴 Google Drive 公开文件或文件夹链接，即可在管理器内安装。其他网页链接可用浏览器打开。仅保存在本机，清空后保存可移除。", "保存", row.Preference.CustomUrl ?? "",
                allowBlank: !String.IsNullOrWhiteSpace(row.Preference.CustomUrl));
            if (dialog.ShowDialog() != true)
                return;
            if (dialog.Answer.Length > 0 && !PackSource.TryParse(dialog.Answer, out _))
            {
                ManagerPrompt.Show(this, "链接无效，请使用完整的 HTTP 或 HTTPS 分享地址。", "网盘链接");
                return;
            }
            var remove = dialog.Answer.Length == 0;
            Change(row, p => p with { CustomUrl = remove ? null : dialog.Answer }, remove ? "已移除网盘链接。" : "已保存网盘链接。");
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
                Global.logger?.WriteLine("无法打开曲包链接。" + UserErrorMessage.From(ex), LoggerType.Warning);
                Status("无法打开链接，请检查默认浏览器。", true);
                return false;
            }
        }

        private void Page_Click(object sender, RoutedEventArgs e) =>
            OpenWeb(PackPage.Url(sender == MirrorButton ? Selected.Release.MirrorId : Selected.Id));

        private void Source_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            if (sender is not Button { DataContext: SourceItem item } || row?.Release == null)
                return;
            var source = item.Source;
            if (row.Preference.Pending is PendingPack pending && !row.Release.MatchesStamp(pending.Revision.Stamp) &&
                ManagerPrompt.Show(this, $"原有待导入记录是 {pending.Revision.Label}。改为跟踪当前发布的 {row.RemoteText}？",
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
            var dialog = new SongPackDialog(this, "添加发布页", "粘贴 GameBanana 或 Diva 云盘的曲包地址。\n也可输入“香蕉网 123456”或“Diva 云盘 134”。纯数字按香蕉网编号查找。",
                "查找并关注", "");
            if (dialog.ShowDialog() == true)
            {
                if (PackPage.TryParseInput(dialog.Answer, out var id))
                    await LocateAsync(id, true);
                else
                    ManagerPrompt.Show(this, "请填写有效的 GameBanana 或 Diva 云盘地址或编号。", "添加发布页");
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
                operation.Token.ThrowIfCancellationRequested();
                var found = session.Rows.First(row => row.MatchesPage(id));
                var release = found.Release;
                id = found.Id;
                if (link != null)
                {
                    if (!SongPackSession.AvailableForLink(found))
                        throw new InvalidOperationException("该发布页不可用、已忽略或已关联其他目录。请先恢复或解除原关联。");
                    if (!ConfirmLink(release, link))
                    {
                        Status("未更改曲包关联。");
                        return;
                    }
                    operation.Token.ThrowIfCancellationRequested();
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
            ManagerPrompt.Show(this, $"将本地目录“{local.Folder}”关联到以下发布页？\n\n{release.Title}\n{release.Author}  ·  {PackPage.Label(release.Id)}\n\n" +
                "仅保存跟踪关系，不会写入曲包或标记为已更新。", "核对曲包关联",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;

        private async void Match_Click(object sender, RoutedEventArgs e)
        {
            if (operation != null || session.Refreshing || loading)
                return;
            var targets = MatchTargets();
            var scope = targets.SelectMany(r => r.Locals)
                .Select(l => l.Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (scope.Count == 0)
                return;
            if (!targets.Any(r => r.Id == 0 && r.Local != null))
            {
                var records = new PackLinkReview([], [], [], "仅显示已保存的关联。如需解除，可在曲包详情中选择“解除关联”。");
                new PackLinkWindow(this, records, session, OpenWeb, scope).ShowDialog();
                return;
            }
            StartOperation("正在准备自动匹配发布页…");
            var current = operation;
            var saved = 0;
            try
            {
                var token = current.Token;
                var progress = new Progress<string>(message =>
                {
                    if (current == operation && !token.IsCancellationRequested)
                        Status(message);
                });
                var review = await session.MatchAndLinkAsync(scope, progress, token);
                saved = review.Automatic.Length;
                token.ThrowIfCancellationRequested();
                Status($"已自动关联 {saved} 个目录。请核对其余候选。");
                var dialog = new PackLinkWindow(this, review, session, OpenWeb, scope);
                var selected = dialog.ShowDialog() == true ? dialog.Selected : Array.Empty<PackLinkSuggestion>();
                if (selected.Length > 0)
                {
                    Status("正在复查你选择的关联…");
                    await session.LinkManyAsync(selected, token);
                }
                var linked = selected.Concat(review.Automatic).Select(m => m.Release.Id).ToHashSet();
                if (linked.Count > 0)
                    Navigate(PackView.Installed, linked.First().ToString());
                var updated = session.Rows.Count(row => row.UpdateAvailable && linked.Contains(row.Id));
                Status($"自动关联 {saved} 个，手动确认 {selected.Length} 个，仍未关联 {review.Total - linked.Count} 个。" +
                    (updated > 0 ? $"其中 {updated} 个有更新，尚未下载。" : "未修改曲包。"));
            }
            catch (Exception ex)
            {
                Report(ex);
                if (saved > 0)
                    Status($"已保留 {saved} 个自动关联。手动选择未保存，请重新核对。", true);
            }
            finally { EndOperation(); }
        }

        private async void Link_Click(object sender, RoutedEventArgs e)
        {
            var row = Selected;
            try
            {
                if (row.Id == 0)
                {
                    var options = session.Rows.Where(SongPackSession.AvailableForLink)
                        .OrderByDescending(r => SimilarName(r.Title, row.Local.Name)).ThenBy(r => r.Title)
                        .Select(r => new PackOption(r.Title, $"{r.Author}   ·   {PackPage.Label(r.Id)}   ·   {r.RemoteText}", r.Id)).ToArray();
                    var dialog = new SongPackDialog(this, "关联曲包发布页",
                        $"{row.Local.Folder}\n搜索名称、作者，或粘贴 GameBanana、Diva 云盘地址。", "核对关联", "", options, true);
                    if (dialog.ShowDialog() == true)
                    {
                        await LocateAsync(dialog.SelectedPageId, false, row.Local);
                    }
                }
                else if (!String.IsNullOrWhiteSpace(row.Preference.LinkedFolder))
                {
                    session.Link(row.Id, null);
                    Navigate(PackView.Installed, "local:" + row.Preference.LinkedFolder);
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

        private PackRevision SelectRevision(SongPackRow row, PackInspection preview, string reviewReason = null,
            PackSource downloaded = null)
        {
            var remote = row.Release;
            var pending = row.Preference.Pending?.Revision;
            var configured = preview == null ? row.Local.Version : preview.ConfigVersion;
            var choices = new List<PackOption>();
            var pendingChanged = pending != null && !remote.MatchesStamp(pending.Stamp);
            if (pendingChanged)
                choices.Add(new PackOption(pending.Label, "上次打开下载链接时的版本，作者已再发更新。", pending));
            if (downloaded?.OlderThan(remote) == true)
            {
                var date = SongPackRelease.FormatDate(downloaded.SourceUpdated);
                choices.Add(new PackOption($"{downloaded.Provider}  ·  {date}", "按所选来源的日期记录，保留另一站的更新提醒。",
                    new PackRevision(null, configured ?? date, downloaded.SourceUpdated)));
            }
            choices.Add(new PackOption(remote.VersionLabel, $"作者当前发布  ·  {row.UpdatedText}", PackRevision.From(remote)));
            if (remote.Previous is PackRevision previous && previous.Updated != pending?.Updated &&
                previous.Updated < remote.Updated)
                choices.Add(new PackOption(previous.Label, $"上一次更新公告  ·  {SongPackRelease.FormatDate(previous.Updated)}", previous));
            if (reviewReason != null && !String.IsNullOrWhiteSpace(configured) &&
                !choices.Any(item => LocalSongPack.SameVersion(item.Title, configured)))
                choices.Add(new PackOption(configured, "按包内配置记录，保留作者当前版本的提醒。", new PackRevision(null, configured, 0)));
            choices.Add(new PackOption("其他版本…", "手动填写版本号或日期，保留当前更新提醒。", "custom"));
            var prompt = preview == null
                ? $"{row.Title}\n本地目录  {row.Local.Folder}\n请确认已手动装好的版本。此操作只修改记录。"
                : $"选中的发布页  {row.Title}\n包内名称  {preview.Name}  ·  {preview.Author ?? "未填写作者"}\n" +
                    $"目标目录  {preview.Folder}\n共 {preview.Total} 首  ·  新增 {preview.Added} 首  ·  移除 {preview.Removed} 首" +
                    (String.IsNullOrEmpty(preview.ReviewNotes) ? "" : "\n\n" + preview.ReviewNotes) +
                    (preview.BackupPath == null ? "" : $"\n\n将完整替换原目录并保留启用状态。本地改动保存在备份中。\n{preview.BackupPath}") +
                    (preview.Removed > 0 ? "\n注意：有旧歌曲将被移除，请确认拖入的是完整包。" : "") +
                    (preview.HasPlugin ? "\n注意：此包包含插件配置、可执行文件或脚本，请核对来源。" : "");
            if (reviewReason != null)
                prompt = reviewReason + "\n\n" + prompt;
            var matches = LocalSongPack.SameVersion(configured, remote.Version);
            prompt += $"\n\n配置版本  {configured ?? "未填写"}。请选择实际安装的版本。";
            var dialog = new SongPackDialog(this, preview == null ? "记录已装版本" : "核对完整曲包",
                prompt, preview == null ? "确认记录" : preview.BackupPath == null ? "安装并记录" : "备份并更新",
                options: choices, requireSelection: reviewReason != null || !matches || pendingChanged ||
                    preview?.Removed > 0 || preview?.HasPlugin == true || !String.IsNullOrEmpty(preview?.ReviewNotes));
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
                Change(row, p => p.Record(new InstalledPack(row.Local.Folder, row.Local.Version, revision,
                    "手动确认", DateTimeOffset.UtcNow, null)), $"已记录 {row.Title} 的本地版本 {revision.Label}。");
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
            var file = PickArchive("选择完整曲包 · " + Selected.Title);
            if (file != null)
                await ImportAsync(file);
        }

        private string PickArchive(string title)
        {
            var dialog = new OpenFileDialog
            {
                Title = title,
                Filter = "完整曲包 (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar",
                CheckFileExists = true,
                Multiselect = false
            };
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(downloads))
                dialog.InitialDirectory = downloads;
            return dialog.ShowDialog(this) == true ? dialog.FileName : null;
        }

        private async Task ImportAsync(string path)
        {
            var row = Selected;
            StartOperation("正在解包、核对歌曲文件和 PV 编号，确认前不会替换原目录…");
            try { await InstallAsync(row, path); }
            catch (Exception ex) { Report(ex); }
            finally { EndOperation(); }
        }

        private async Task InstallAsync(SongPackRow row, string path, PackSource downloaded = null, string fileName = null,
            int? singlePvId = null)
        {
            PackRevision revision = null;
            PackInspection inspection = null;
            try
            {
                ImportingChanged?.Invoke(true);
                Status("正在解压并核对曲目、谱面和选歌音频…");
                var request = new PackImportRequest(row.Release, row.Local, preview => Dispatcher.Invoke(() =>
                {
                    operation.Token.ThrowIfCancellationRequested();
                    inspection = preview;
                    var reason = downloaded == null ? null : preview.ReviewReason(row, downloaded);
                    revision = downloaded != null && reason == null
                        ? PackRevision.From(row.Release) : SelectRevision(row, preview, reason, downloaded);
                    return revision;
                })) { SinglePvId = singlePvId };
                var result = await new SongEditService().ImportTrackedPackAsync(path, session.ModsFolder, request, operation.Token);
                if (!result.Success)
                {
                    Status("导入失败，未推进版本记录。", true);
                    ManagerPrompt.Show(this, result.Message, "导入未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                ModsChanged = true;
                var source = downloaded == null ? Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) :
                    $"{downloaded.Provider}  ·  {fileName}";
                if (downloaded == null && row.Preference.Pending is PendingPack opened && opened.Revision == revision)
                    source += $"  ·  上次打开 {opened.Source}";
                var entry = new InstalledPack(inspection.Folder, inspection.ConfigVersion, revision,
                    source, DateTimeOffset.UtcNow, result.BackupPath);
                try
                {
                    session.Change(row.Id, p => p.Record(entry));
                }
                catch (Exception ex)
                {
                    ManagerPrompt.Show(this, $"曲包已安装，但记录保存失败。请核对目录后手动记录版本。\n{UserErrorMessage.From(ex)}",
                        "曲包动态", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                await session.ScanAsync(CancellationToken.None);
                Navigate(PackView.Installed, row.Key);
                Status(result.Message + (result.BackupPath == null ? "" : "，旧目录已备份。可在安装记录中打开。"));
            }
            finally { ImportingChanged?.Invoke(false); }
        }
    }
}
