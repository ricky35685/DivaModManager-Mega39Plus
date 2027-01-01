using DivaModManager.Audio;
using DivaModManager.SongPacks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace DivaModManager.UI
{
    public partial class PackPlaylistWindow
    {
        private readonly CloudSongPlayer onlinePlayer;
        private readonly Dictionary<PublishedSong, IReadOnlyList<CloudRecording>> found = new();
        private CancellationTokenSource matching;
        private int version;
        private bool played;

        private async void PlaySingle(object sender, EventArgs e)
        {
            ContentRendered -= PlaySingle;
            if (IsVisible && !played && Songs.SelectedItem is PreviewTrack)
                await ToggleTrackAsync();
        }

        private void CloudPrevious_Click(object sender, RoutedEventArgs e) => Step(-1);
        private void CloudNext_Click(object sender, RoutedEventArgs e) => Step(1);
        private async void CloudPlay_Click(object sender, RoutedEventArgs e) => await ToggleTrackAsync();
        private async void CloudAnother_Click(object sender, RoutedEventArgs e) => await ToggleTrackAsync(nextVersion: true);

        private void SetCloudStatus(string text, bool warning = false)
        {
            CloudStatus.Text = text;
            CloudStatus.Foreground = (Brush)FindResource(warning ? "WarningInk" : "Muted");
        }

        private void CancelMatch()
        {
            var prior = matching;
            matching = null;
            prior?.Cancel();
            onlinePlayer?.StopPreview();
            version = 0;
            CloudAnother.Visibility = Visibility.Collapsed;
            CloudPlay.Content = "▶  播放";
        }

        internal async Task ToggleTrackAsync(bool nextVersion = false)
        {
            if (!IsVisible || Songs.SelectedItem is not PreviewTrack track)
                return;
            played = true;
            if (!track.Online)
            {
                await Player.ToggleAsync();
                return;
            }
            if (matching != null)
            {
                CancelMatch();
                SetCloudStatus("已取消匹配");
                return;
            }
            using var request = matching = new CancellationTokenSource();
            var token = request.Token;
            CloudPlay.Content = "取消";
            CloudAnother.Visibility = Visibility.Collapsed;
            SetCloudStatus("正在匹配网易云音乐，找不到时自动尝试其他平台…");
            try
            {
                var song = track.Published;
                if (!found.TryGetValue(song, out var options))
                {
                    options = await onlinePlayer.Catalog.MatchAsync(song, token);
                    token.ThrowIfCancellationRequested();
                    if (options.Count == 0)
                    {
                        SetCloudStatus("未能确认同名歌曲或歌手，已跳过。", true);
                        return;
                    }
                    found.Add(song, options);
                }
                // Only the last explicit request may send a command, even if
                // an earlier lookup completed after a selection change or close.
                if (matching != request || !IsVisible || Songs.SelectedItem != track)
                    return;
                if (nextVersion)
                    version = (version + 1) % options.Count;
                var recording = options[version];
                onlinePlayer.Play(recording);
                SetCloudStatus(recording.PreviewUrl == null
                    ? "已发送至网易云音乐  ·  " + recording.Label
                    : "正在播放 " + recording.Provider + " 试听  ·  " + recording.Label);
                CloudAnother.Visibility = options.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (matching == request)
                    SetCloudStatus(ex is InvalidDataException ? UserErrorMessage.From(ex) : "暂时无法播放，请稍后重试。", true);
            }
            finally
            {
                if (matching == request)
                {
                    matching = null;
                    CloudPlay.Content = "▶  播放";
                }
            }
        }
    }
}
