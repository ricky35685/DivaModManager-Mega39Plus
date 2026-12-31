using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace DivaModManager.UI
{
    public partial class CreateModWindow : Window
    {
        private CancellationTokenSource operation;

        public CreateModWindow() => InitializeComponent();

        private void NameBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            var error = NameBox.Text.Length == 0 ? null : ModEditorFiles.NameError(NameBox.Text, true);
            Status.Foreground = error == null ? (Brush)FindResource("Muted") : Brushes.LightSalmon;
            Status.Text = error ?? "创建成功后会打开模组文件夹。";
            SaveButton.IsEnabled = operation == null && NameBox.Text.Length > 0 && error == null;
        }

        private async void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (operation != null)
                return;
            using var source = new CancellationTokenSource();
            operation = source;
            Form.IsEnabled = SaveButton.IsEnabled = false;
            Status.Foreground = (Brush)FindResource("Accent");
            Status.Text = "正在创建模组…";
            try
            {
                var mods = Global.config.Configs[Global.config.CurrentGame].ModsFolder;
                var config = ModEditorFiles.NewConfig(NameBox.Text, AuthorBox.Text, VersionBox.Text,
                    DateBox.Text, DescriptionBox.Text);
                var preview = PreviewBox.Text;
                var result = await Task.Run(() => ModEditorFiles.CreateAsync(mods, config, preview, source.Token));
                Global.logger?.WriteLine($"已创建模组“{NameBox.Text}”{result.Note}。",
                    result.Note.Length > 0 ? LoggerType.Warning : LoggerType.Info);
                try
                {
                    Process.Start(new ProcessStartInfo(result.Folder) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    Global.logger?.WriteLine($"模组已创建，无法打开文件夹。{UserErrorMessage.From(ex)}", LoggerType.Warning);
                }
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Status.Foreground = Brushes.LightSalmon;
                Status.Text = $"创建失败。{UserErrorMessage.From(ex)}";
                Global.logger?.WriteLine(Status.Text, LoggerType.Warning);
                return;
            }
            finally
            {
                operation = null;
                Form.IsEnabled = SaveButton.IsEnabled = true;
            }
            Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (operation != null)
            {
                e.Cancel = true;
                operation.Cancel();
                Status.Text = "正在取消创建…";
            }
            base.OnClosing(e);
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Filter = "图片文件|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.tif;*.tiff;*.ico;*.webp",
                Title = "选择模组预览图",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) == true)
                PreviewBox.Text = dialog.FileName;
        }
    }
}
