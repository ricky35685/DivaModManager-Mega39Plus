using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DivaModManager.UI
{
    public partial class ConfigureModWindow : Window
    {
        private readonly ModEditorConfiguration document;
        private readonly string initialText;
        private bool saved;

        public ConfigureModWindow(Mod mod)
        {
            InitializeComponent();
            if (mod == null)
                return;
            document = new ModEditorConfiguration(Global.config.Configs[Global.config.CurrentGame].ModsFolder, mod.name);
            ModName.Text = mod.name;
            Title = $"编辑模组配置 · {mod.name}";
            ConfigBox.Text = document.Text;
            initialText = ConfigBox.Text;
        }

        private bool HasChanges => document != null && !saved && ConfigBox.Text != initialText;

        private void ConfigBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (initialText == null)
                return;
            Status.Foreground = (Brush)FindResource("Muted");
            Status.Text = HasChanges ? "尚未保存。按 Ctrl+S 保存并检查配置。" : "内容与打开时一致。";
            CommandManager.InvalidateRequerySuggested();
        }

        private void Save_CanExecute(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = HasChanges;

        private void Save_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            try
            {
                document.Save(ConfigBox.Text);
            }
            catch (Exception ex)
            {
                Status.Foreground = Brushes.LightSalmon;
                Status.Text = $"未保存。{UserErrorMessage.From(ex)}";
                if (document.ErrorOffset is int offset)
                {
                    ConfigBox.Focus();
                    ConfigBox.CaretIndex = offset;
                    var line = ConfigBox.GetLineIndexFromCharacterIndex(offset);
                    if (line >= 0)
                        ConfigBox.ScrollToLine(line);
                }
                Global.logger?.WriteLine(Status.Text, LoggerType.Warning);
                return;
            }
            saved = true;
            Global.logger?.WriteLine($"已保存“{ModName.Text}”的模组配置。", LoggerType.Info);
            Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (HasChanges && ManagerPrompt.Show(this, "配置有未保存的更改。要放弃这些更改并关闭吗？",
                "放弃更改", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                e.Cancel = true;
            base.OnClosing(e);
        }
    }
}
