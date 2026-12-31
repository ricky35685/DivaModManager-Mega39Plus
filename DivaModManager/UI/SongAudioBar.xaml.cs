using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using DivaModManager.Audio;
using DivaModManager.SongPacks;
using NAudio;
using NAudio.Wave;

namespace DivaModManager.UI
{
    public partial class SongAudioBar : UserControl
    {
        private static double lastVolume = 35;
        private static double beforeMute = 35;
        private readonly PreviewPlayer player = new();
        private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(160) };
        private bool selecting;
        private bool updating;
        private TimeSpan cue;
        internal event Action<int> Step;
        internal event Action Changed;
        internal event Action<PreviewAudioFile> VoiceSelected;
        internal bool Playing => player.State == PlaybackState.Playing;
        internal bool Active => player.Loading || player.State != PlaybackState.Stopped;
        private PreviewAudioFile Selected => Voice.SelectedItem as PreviewAudioFile;

        public SongAudioBar()
        {
            InitializeComponent();
            player.Changed += Refresh;
            player.Failed += ShowError;
            timer.Tick += (_, _) => RefreshPosition();
            Gain.Value = lastVolume;
            ShowVolume();
            Refresh();
        }

        private void Bar_Resize(object sender, SizeChangedEventArgs e)
        {
            VolumeText.Visibility = e.NewSize.Width < 322 ? Visibility.Collapsed : Visibility.Visible;
            Gain.Width = e.NewSize.Width < 300 ? 48 : 74;
        }

        internal void SetSongs(IReadOnlyList<PreviewAudioFile> files, string reason, string previewStart = null)
        {
            _ = StopAsync();
            selecting = true;
            Error.Visibility = Visibility.Collapsed;
            var canPlay = files?.Count > 0;
            Voice.ItemsSource = files;
            Voice.SelectedIndex = canPlay ? 0 : -1;
            Voice.ToolTip = Selected?.Label;
            Missing.Text = reason;
            Missing.Visibility = canPlay ? Visibility.Collapsed : Visibility.Visible;
            Controls.Visibility = canPlay ? Visibility.Visible : Visibility.Collapsed;
            Versions.Visibility = files?.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            cue = SongFileChecks.ParseSeconds(previewStart, out var seconds) ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;
            Cue.Visibility = canPlay && cue > TimeSpan.Zero ? Visibility.Visible : Visibility.Collapsed;
            Cue.Content = $"从选歌位置试听  ·  {Format(cue)}";
            selecting = false;
            Refresh();
        }

        internal void EnableSteps(bool enabled)
        {
            PreviousButton.Visibility = NextButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        }

        internal Task StopAsync() => player.StopAsync();

        private async void Control_Unloaded(object sender, RoutedEventArgs e)
        {
            timer.Stop();
            await StopAsync();
        }

        private static string Format(TimeSpan time) => $"{(int)time.TotalMinutes}:{time.Seconds:00}";

        private void Refresh()
        {
            timer.IsEnabled = Playing;
            PlayText.Text = player.Loading ? "取消" : Playing ? "暂停" : Active ? "继续" : "试听";
            PlayIcon.Text = player.Loading ? "\uE711" : Playing ? "\uE769" : "\uE768";
            ToggleButton.IsEnabled = Selected != null;
            StopButton.IsEnabled = Active;
            Seek.IsEnabled = player.Duration > TimeSpan.Zero;
            Duration.Text = Seek.IsEnabled ? Format(player.Duration) : "–:––";
            RefreshPosition();
            Changed?.Invoke();
        }

        private void RefreshPosition()
        {
            if (Seek.IsMouseCaptureWithin)
                return;
            updating = true;
            Seek.Maximum = player.Duration > TimeSpan.Zero ? player.Duration.TotalSeconds : 1;
            Seek.Value = player.Position.TotalSeconds;
            Elapsed.Text = Format(player.Position);
            updating = false;
        }

        private void ShowError(Exception error)
        {
            Error.Text = error switch
            {
                MmException => "无法使用音频输出设备，请检查默认播放设备后重试。",
                FileNotFoundException or DirectoryNotFoundException => "音频已移走，请刷新曲目。",
                UnauthorizedAccessException => "无法读取音频，请检查文件权限。",
                ArgumentOutOfRangeException { ParamName: "position" } => "选歌起点超过音频时长，请从头试听并核对曲包版本。",
                InvalidDataException ex when ex.Message.StartsWith("Ogg") => ex.Message,
                _ => "无法播放这条音轨，请检查文件是否完整，或切换演唱版本。支持 Ogg Vorbis 和 WAV。"
            };
            Error.Visibility = Visibility.Visible;
            Global.logger?.WriteLine($"歌曲试听失败。{error.Message}", LoggerType.Warning);
        }

        internal async Task ToggleAsync()
        {
            if (player.Loading)
                await StopAsync();
            else if (Active)
            {
                try { player.TogglePause(); }
                catch (Exception ex) { await StopAsync(); ShowError(ex); }
            }
            else if (Selected is PreviewAudioFile file)
            {
                Error.Visibility = Visibility.Collapsed;
                await player.PlayAsync(file);
            }
        }

        private async void Play_Click(object sender, RoutedEventArgs e) => await ToggleAsync();
        private async void Cue_Click(object sender, RoutedEventArgs e)
        {
            if (Selected is not PreviewAudioFile file || cue <= TimeSpan.Zero)
                return;
            Error.Visibility = Visibility.Collapsed;
            await player.PlayAsync(file, cue, requirePosition: true);
        }
        private async void Stop_Click(object sender, RoutedEventArgs e) => await StopAsync();
        private void Previous_Click(object sender, RoutedEventArgs e) => Step?.Invoke(-1);
        private void Next_Click(object sender, RoutedEventArgs e) => Step?.Invoke(1);

        private async void Voice_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (selecting)
                return;
            Error.Visibility = Visibility.Collapsed;
            Voice.ToolTip = Selected?.Label;
            VoiceSelected?.Invoke(Selected);
            if ((Playing || player.Loading) && Selected is PreviewAudioFile file)
                await player.PlayAsync(file, player.Position);
            else
                await StopAsync();
        }

        private void Seek_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (updating || !Seek.IsEnabled)
                return;
            Elapsed.Text = Format(TimeSpan.FromSeconds(e.NewValue));
            if (!Seek.IsMouseCaptureWithin)
                ApplySeek();
        }

        private void Seek_Completed(object sender, DragCompletedEventArgs e)
        {
            if (!e.Canceled)
                ApplySeek();
        }

        private async void ApplySeek()
        {
            try { player.Seek(TimeSpan.FromSeconds(Seek.Value)); }
            catch (Exception ex) { await StopAsync(); ShowError(ex); }
        }

        private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) => ShowVolume();

        private void ShowVolume()
        {
            lastVolume = Gain.Value;
            if (lastVolume > 0)
                beforeMute = lastVolume;
            player.Volume = (float)(lastVolume / 100);
            VolumeText.Text = $"{lastVolume:0}%";
            MuteButton.Content = lastVolume == 0 ? "\uE74F" : "\uE767";
        }

        private void Mute_Click(object sender, RoutedEventArgs e) => Gain.Value = Gain.Value == 0 ? beforeMute : 0;
    }
}
