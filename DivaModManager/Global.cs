using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;

namespace DivaModManager
{
    public static class Global
    {
        public static Config config;
        public static Logger logger;
        public static char s = Path.DirectorySeparatorChar;
        public static string assemblyLocation = AppDomain.CurrentDomain.BaseDirectory;
        public static List<string> games;
        public static ObservableCollection<Mod> ModList;
        public static ObservableCollection<String> LoadoutItems;
        internal static ManagerConfigFile Settings { get; private set; }

        internal static void ReadConfig()
        {
            Settings = new ManagerConfigFile(Path.Combine(assemblyLocation, "Config.json"));
            try { config = Settings.Read(); }
            catch (Exception ex) when (ModLoader.IsConfigError(ex) || ex is JsonException)
            {
                config = new Config();
                logger?.WriteLine($"无法读取 Config.json，本次不会覆盖原配置。请修复或移走该文件并重启管理器。{UserErrorMessage.From(ex)}", LoggerType.Error);
            }
        }

        public static void UpdateConfig()
        {
            if (config == null || Settings?.Loaded != true)
                return;
            try
            {
                if (ModList != null && config.CurrentGame != null && config.Configs != null &&
                    config.Configs.TryGetValue(config.CurrentGame, out var game) && game.Loadouts != null &&
                    !String.IsNullOrEmpty(game.CurrentLoadout))
                    game.Loadouts[game.CurrentLoadout] = ModList;
                Settings.Save(config);
            }
            catch (Exception ex) when (ModLoader.IsConfigError(ex) || ex is JsonException)
            {
                logger?.WriteLine($"无法保存管理器 Config.json。{UserErrorMessage.From(ex)}", LoggerType.Error);
            }
        }
    }
}
