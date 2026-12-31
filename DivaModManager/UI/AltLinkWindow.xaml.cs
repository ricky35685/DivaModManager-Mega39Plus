using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    public partial class AltLinkWindow : Window
    {
        public AltLinkWindow(List<GameBananaAlternateFileSource> files, string packageName, string game, string url, bool update = false)
        {
            InitializeComponent();
            TransferDialog.Prepare(this);
            TitleBox.Text = string.IsNullOrWhiteSpace(packageName) ? "备用下载地址" : packageName;
            var links = files?.Where(file => PackSource.TryParse(file?.Url?.OriginalString, out _))
                .DistinctBy(file => file.Url.AbsoluteUri).ToArray() ?? [];
            TransferDialog.Choose(links, FileList, Accept, CancelButton, Description,
                "暂时没有可用的备用地址。请前往发布页查看作者说明。", OpenLink);

            InstallDescription.Text = update
                ? "请先备份原模组与个人改动，再按照作者说明更新。原模组位置如下。"
                : "请按作者说明将模组解压到下方目录，或在「本地模组」中使用「本地导入」。";
            PathText.Text = Destination(game, packageName, update);
            if (PackSource.TryParse(url, out var homepage))
                UrlText.Text = homepage.AbsoluteUri;
            else
                FetchDescription.Visibility = UrlText.Visibility = Visibility.Collapsed;
        }

        private static string Destination(string game, string packageName, bool update)
        {
            var settings = Global.config;
            var key = game ?? settings?.CurrentGame;
            if (settings?.Configs == null || string.IsNullOrWhiteSpace(key) ||
                !settings.Configs.TryGetValue(key, out var target) || string.IsNullOrWhiteSpace(target?.ModsFolder))
                return "请先在「游戏设置」中指定模组目录。";
            if (!update || string.IsNullOrWhiteSpace(packageName) || packageName is "." or ".." ||
                packageName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return target.ModsFolder;
            return Path.Combine(target.ModsFolder, packageName);
        }

        private void OpenLink(GameBananaAlternateFileSource file)
        {
            if (!PackSource.TryParse(file?.Url?.OriginalString, out var address)) return;
            try
            {
                using var browser = Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
                Close();
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException or NotSupportedException)
            {
                ManagerPrompt.Show(this, $"无法打开下载地址。请检查默认浏览器设置。{UserErrorMessage.From(error)}",
                    "打开地址失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
