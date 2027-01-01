using System;
using System.IO;
using System.Windows.Media;

namespace DivaModManager.Audio
{
    // Plays a short provider preview directly in the current window. The WPF
    // media pipeline streams the URL and does not create a package or a disk
    // cache. Only provider preview hosts are accepted.
    internal sealed class OnlinePreviewPlayer : IDisposable
    {
        private readonly MediaPlayer player = new();
        private bool pending;
        private bool disposed;

        internal OnlinePreviewPlayer()
        {
            player.MediaOpened += MediaOpened;
            player.MediaEnded += MediaEnded;
            player.MediaFailed += MediaFailed;
        }

        internal event Action<Exception> Failed;
        internal event Action Ended;

        internal static bool IsAllowedPreview(Uri uri)
        {
            if (uri is not { IsAbsoluteUri: true, Scheme: "https" } || String.IsNullOrEmpty(uri.Host))
                return false;
            var host = uri.Host.TrimEnd('.').ToLowerInvariant();
            return host == "audio-ssl.itunes.apple.com" || host.EndsWith(".mzstatic.com", StringComparison.Ordinal) ||
                host.EndsWith(".dzcdn.net", StringComparison.Ordinal) || host == "deezer.com" ||
                host == "www.deezer.com";
        }

        internal void Play(Uri uri)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(OnlinePreviewPlayer));
            if (!IsAllowedPreview(uri))
                throw new InvalidDataException("在线试听地址不在允许的音乐平台内。");
            Stop();
            pending = true;
            player.Open(uri);
        }

        internal void Stop()
        {
            if (disposed)
                return;
            pending = false;
            player.Stop();
            player.Close();
        }

        private void MediaOpened(object sender, EventArgs e)
        {
            if (!pending)
                return;
            pending = false;
            player.Play();
        }

        private void MediaEnded(object sender, EventArgs e) => Ended?.Invoke();

        private void MediaFailed(object sender, ExceptionEventArgs e)
        {
            pending = false;
            Failed?.Invoke(e.ErrorException ?? new InvalidDataException("音乐平台没有返回可播放的试听音频。"));
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            pending = false;
            player.MediaOpened -= MediaOpened;
            player.MediaEnded -= MediaEnded;
            player.MediaFailed -= MediaFailed;
            player.Stop();
            player.Close();
        }
    }
}
