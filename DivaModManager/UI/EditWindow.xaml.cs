using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DivaModManager.UI
{
    public partial class EditWindow : Window
    {
        private readonly string original;
        private readonly bool folder;
        private readonly string hint;
        public string loadout { get; private set; }

        public EditWindow(string name, bool folder)
        {
            InitializeComponent();
            this.folder = folder;
            original = folder ? name : MainWindow.LoadoutTitle(name);
            bool creating = !folder && String.IsNullOrEmpty(name);
            Title = Heading.Text = folder ? "重命名模组文件夹" : creating ? "新建加载方案" : "重命名加载方案";
            ConfirmButton.Content = creating ? "创建方案" : "重命名";
            hint = folder ? "所有加载方案中的相应目录和加载顺序会一起更新。" :
                creating ? "新方案沿用当前模组的启用状态。" : "更改名称会保留本方案的模组和加载顺序。";
            NameBox.Text = original ?? String.Empty;
            NameBox.SelectAll();
            UpdateValidation();
        }

        private void NameBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateValidation();

        private void UpdateValidation()
        {
            var text = NameBox.Text;
            var error = text.Length == 0 ? null : ModEditorFiles.NameError(text, folder);
            ConfirmButton.IsEnabled = text.Length > 0 && text != original && error == null;
            Status.Text = error ?? hint;
            Status.Foreground = error == null ? (Brush)FindResource("Muted") : Brushes.LightSalmon;
        }

        private void ConfirmButton_Click(object sender, RoutedEventArgs e)
        {
            var game = Global.config.Configs[Global.config.CurrentGame];
            try
            {
                if (folder)
                    ModEditorFiles.Rename(game, original, NameBox.Text);
                else
                    loadout = ModEditorFiles.LoadoutName(game, NameBox.Text);
            }
            catch (Exception ex)
            {
                Status.Foreground = Brushes.LightSalmon;
                Status.Text = UserErrorMessage.From(ex);
                Global.logger?.WriteLine($"{Title}失败。{Status.Text}", LoggerType.Warning);
                NameBox.Focus();
                return;
            }
            Close();
        }
    }
}
