using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DivaModManager.SongPacks;
using DivaModManager.UI;

namespace DivaModManager
{
    public partial class FetchWindow : Window
    {
        private readonly string folder;
        private CancellationTokenSource operation;
        public bool success { get; private set; }

        public FetchWindow(Mod mod)
        {
            InitializeComponent();
            ModName.Text = folder = mod.name;
        }

        private void UrlBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ConfirmButton.IsEnabled = operation == null && !String.IsNullOrWhiteSpace(UrlBox.Text);
            Status.Foreground = (Brush)FindResource("Muted");
            Status.Text = "只保存发布页资料，不会下载模组或将它标为已更新。";
        }

        private async void ConfirmButton_Click(object sender, RoutedEventArgs e)
        {
            if (operation != null)
                return;
            using var source = new CancellationTokenSource();
            operation = source;
            UrlBox.IsEnabled = ConfirmButton.IsEnabled = false;
            Status.Foreground = (Brush)FindResource("Accent");
            Status.Text = "正在获取发布页资料…";
            try
            {
                var changes = await ModEditorMetadata.FetchAsync(Global.config.Configs[Global.config.CurrentGame].ModsFolder,
                    folder, UrlBox.Text, SongPackClient.Shared, source.Token);
                source.Token.ThrowIfCancellationRequested();
                if (changes.PreviousPage != null && ManagerPrompt.Show(this,
                    $"“{folder}”已记录其他来源。要更换发布页并更新资料吗？\n\n原发布页  {changes.PreviousPage}\n新发布页  {changes.Page}",
                    "更换模组来源", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    Status.Text = "已保留原来的发布页和模组资料。";
                    return;
                }
                changes.Save(source.Token);
                success = true;
                Global.logger?.WriteLine($"已更新“{folder}”的模组资料。", LoggerType.Info);
                Close();
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (source.IsCancellationRequested)
                    return;
                Status.Foreground = Brushes.LightSalmon;
                Status.Text = ex is OperationCanceledException ? "请求超时，请检查网络后重试。" : $"未保存。{UserErrorMessage.From(ex)}";
                Global.logger?.WriteLine(Status.Text, LoggerType.Warning);
            }
            finally
            {
                operation = null;
                if (IsVisible)
                {
                    UrlBox.IsEnabled = ConfirmButton.IsEnabled = true;
                    UrlBox.Focus();
                }
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            operation?.Cancel();
            base.OnClosed(e);
        }
    }
}
