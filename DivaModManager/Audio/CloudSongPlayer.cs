using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace DivaModManager.Audio
{
    // Delegate an explicit play command to the user's own desktop client.
    // Only its numeric catalogue ID is sent, never a URL from a mod or API.
    internal sealed class CloudSongPlayer
    {
        internal CloudSongCatalog Catalog { get; }
        private readonly Func<bool> connected;
        private readonly Action<string> launch;
        private readonly Action<Uri> preview;
        private readonly Action stopPreview;

        internal CloudSongPlayer(CloudSongCatalog catalog = null, Func<bool> connected = null, Action<string> launch = null,
            Action<Uri> preview = null, Action stopPreview = null)
        {
            Catalog = catalog ?? new CloudSongCatalog();
            this.connected = connected ?? Installed;
            this.launch = launch ?? Open;
            this.preview = preview;
            this.stopPreview = stopPreview;
        }

        internal static bool Installed()
        {
            try
            {
                using var root = Registry.ClassesRoot.OpenSubKey("orpheus");
                using var command = root?.OpenSubKey(@"shell\open\command");
                return root?.GetValue("URL Protocol") is string && command?.GetValue("") is string value &&
                    !String.IsNullOrWhiteSpace(value);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return false;
            }
        }

        internal void RequireClient()
        {
            if (!connected())
                throw new InvalidDataException("未找到网易云音乐桌面客户端，请先安装并登录，再点播放。");
        }

        internal static string Command(long id)
        {
            if (id is <= 0 or > 9007199254740991)
                throw new ArgumentOutOfRangeException(nameof(id));
            // Keep the Base64 case intact. System.Uri normalizes host names.
            var data = JsonSerializer.SerializeToUtf8Bytes(new { type = "song", id, cmd = "play" });
            return "orpheus://" + Convert.ToBase64String(data);
        }

        internal void Play(CloudRecording recording)
        {
            if (recording?.PreviewUrl is Uri previewUrl)
            {
                if (preview == null)
                    throw new InvalidDataException("当前窗口没有可用的应用内试听播放器。");
                try { preview(previewUrl); }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    throw new InvalidDataException("未能开始在线试听，请稍后重试。");
                }
                return;
            }
            RequireClient();
            try { launch(Command(recording.Id)); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                throw new InvalidDataException("未能唤起网易云音乐，请检查桌面客户端的安装和链接关联。");
            }
        }

        internal void StopPreview() => stopPreview?.Invoke();

        private static void Open(string command)
        {
            using var process = Process.Start(new ProcessStartInfo(command) { UseShellExecute = true });
        }
    }
}
