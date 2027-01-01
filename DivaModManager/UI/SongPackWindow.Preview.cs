using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using DivaModManager.Audio;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    public partial class SongPackWindow
    {
        private readonly OnlinePreviewPlayer onlinePreview = new();
        internal CloudSongPlayer OnlinePlayer { get; init; }

        private async void Online_Click(object sender, RoutedEventArgs e)
        {
            if (Selected is not { Release: not null } row || operation != null || loading || session.Refreshing)
                return;
            StartOperation("正在读取公开曲名，无需下载曲包…");
            try
            {
                var token = operation.Token;
                using var playlist = await session.PublicPlaylistAsync(row, token);
                token.ThrowIfCancellationRequested();
                if (playlist.Tracks.Count == 0)
                {
                    Status("发布页和登记表中没有可识别的曲名，暂时无法在线试听。未下载曲包。", true);
                    return;
                }
                var window = new PackPlaylistWindow(this, playlist, "在线试听  ·  公开曲目", onlinePlayer: OnlinePlayer);
                await window.ShowPreviewAsync();
                Status("已关闭曲目列表。未下载曲包，安装记录未改变。");
            }
            catch (Exception ex) { Report(ex); }
            finally { EndOperation(); }
        }

        private async void Playlist_Click(object sender, RoutedEventArgs e)
        {
            if (Selected is not SongPackRow { Installed: true } row || operation != null)
                return;

            var local = row.Local;
            if (local == null)
            {
                var options = row.Locals.Select(pack => new PackOption(pack.Folder, pack.Label, pack)).ToArray();
                var choose = new SongPackDialog(this, "选择已安装的曲包", row.Title, "查看曲目", options: options);
                if (choose.ShowDialog() != true || choose.Selected is not LocalSongPack selected)
                    return;
                local = selected;
            }
            await PreviewLocalAsync(Path.Combine(session.ModsFolder, local.Folder), "已安装  ·  " + local.Folder, null);
        }

        private async void PreviewArchive_Click(object sender, RoutedEventArgs e)
        {
            var file = PickArchive("选择要试听的本地曲包");
            if (file != null)
                await PreviewLocalAsync(file, "本地压缩包  ·  " + Path.GetFileName(file), null);
        }

        private async void PreviewImport_Click(object sender, RoutedEventArgs e)
        {
            if (!CanImport())
                return;
            var row = Selected;
            var file = PickArchive("试听本地压缩包 · " + row.Title);
            if (file != null)
                await PreviewLocalAsync(file, "本地压缩包  ·  " + Path.GetFileName(file), row);
        }

        private async Task PreviewLocalAsync(string path, string label, SongPackRow target)
        {
            if (operation != null || (target != null && (session.Refreshing || loading)) ||
                (loading && initialId != 0))
                return;
            StartOperation("正在读取曲目…");
            try
            {
                if (await PreviewAsync(path, label, target) && target != null)
                {
                    operation.Token.ThrowIfCancellationRequested();
                    Status("正在核对歌曲文件和 PV 编号…");
                    await InstallAsync(target, path);
                }
            }
            catch (Exception ex) { Report(ex); }
            finally { EndOperation(); }
        }

        private async Task<bool> PreviewAsync(string path, string label, SongPackRow target)
        {
            var token = operation.Token;
            var previous = target?.Local == null ? null : Path.Combine(session.ModsFolder, target.Local.Folder);
            Status("正在读取包内曲目和音轨，未改动模组目录…");
            using var playlist = await Task.Run(() => PackPlaylist.Open(path, session.ModsFolder, previous, token), token);
            token.ThrowIfCancellationRequested();
            var action = target == null ? null : target.Installed ? "用此包更新" : "安装此包";
            var window = new PackPlaylistWindow(this, playlist, label, action);
            var install = await window.ShowPreviewAsync();
            token.ThrowIfCancellationRequested();
            if (!install)
                Status("已关闭试听，未改变曲包或安装记录。");
            return install;
        }
    }
}
