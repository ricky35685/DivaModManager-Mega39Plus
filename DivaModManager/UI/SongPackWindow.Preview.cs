using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    public partial class SongPackWindow
    {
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
                if (await PreviewAsync(path, label, target, false) && target != null)
                {
                    operation.Token.ThrowIfCancellationRequested();
                    Status("正在核对歌曲文件和 PV ID…");
                    await InstallAsync(target, path);
                }
            }
            catch (Exception ex) { Report(ex); }
            finally { EndOperation(); }
        }

        private async Task<bool> PreviewAsync(string path, string label, SongPackRow target, bool temporary)
        {
            var token = operation.Token;
            var previous = target?.Local == null ? null : Path.Combine(session.ModsFolder, target.Local.Folder);
            Status("正在读取包内曲目和音轨，未改动 Mods…");
            using var playlist = await Task.Run(() => PackPlaylist.Open(path, session.ModsFolder, previous, token), token);
            token.ThrowIfCancellationRequested();
            var action = target == null ? null : target.Installed ? "用此包更新" : "安装此包";
            var window = new PackPlaylistWindow(this, playlist, label, action, temporary);
            var install = await window.ShowPreviewAsync();
            token.ThrowIfCancellationRequested();
            if (!install)
                Status(temporary ? "试听结束，已关闭临时曲包。安装记录未改变。" : "已关闭试听，未改变曲包或安装记录。");
            return install;
        }
    }
}
