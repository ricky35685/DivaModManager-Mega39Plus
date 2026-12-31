using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.IO;
using System.Reflection;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Collections.ObjectModel;
using Tomlyn;

namespace DivaModManager.UI
{
    /// <summary>
    /// Interaction logic for ConfigureModWindow.xaml
    /// </summary>
    public partial class ConfigureModWindow : Window
    {
        public Mod _mod;
        private string configPath;
        private byte[] original;
        public ConfigureModWindow(Mod mod)
        {
            InitializeComponent();
            if (mod != null)
            {
                _mod = mod;
                configPath = $"{Global.config.Configs[Global.config.CurrentGame].ModsFolder}{Global.s}{mod.name}{Global.s}config.toml";
                original = File.ReadAllBytes(configPath);
                using var input = new StreamReader(new MemoryStream(original), Encoding.UTF8, true);
                ConfigBox.Text = input.ReadToEnd();
                Title = $"Configure {_mod.name}";
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(ConfigBox.Text))
                    throw new InvalidDataException("配置不能为空。");
                Toml.ToModel(ConfigBox.Text);
                var text = original.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? "\uFEFF" + ConfigBox.Text : ConfigBox.Text;
                ModConfiguration.WriteAtomic(configPath, Encoding.UTF8.GetBytes(text), original);
            }
            catch (Exception ex)
            {
                Global.logger.WriteLine($"Invalid config: {ex.Message}", LoggerType.Error);
                return;
            }
            Global.logger.WriteLine($"Successfully saved config!", LoggerType.Info);
            Close();
        }
    }
}
