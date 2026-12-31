using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using DivaModManager.UI;

namespace DivaModManager
{
    public partial class MainWindow
    {
        private bool resettingLoadout;

        internal static GameConfig PrepareLoadouts(Config config)
        {
            config.Configs ??= new();
            config.CurrentGame = GameKey;
            if (!config.Configs.TryGetValue(GameKey, out var game) || game == null)
                config.Configs[GameKey] = game = new();
            game.Loadouts ??= new();
            if (String.IsNullOrWhiteSpace(game.CurrentLoadout))
                game.CurrentLoadout = game.Loadouts.Keys.FirstOrDefault() ?? DefaultLoadout;
            if (game.Loadouts.GetValueOrDefault(game.CurrentLoadout) == null)
                game.Loadouts[game.CurrentLoadout] = new();
            return game;
        }

        private static void InitializeLoadouts(Config config)
        {
            var game = PrepareLoadouts(config);
            Global.games = new List<string> { GameKey };
            Global.ModList = game.Loadouts[game.CurrentLoadout];
            Global.LoadoutItems = new ObservableCollection<string>(game.Loadouts.Keys);
        }

        internal static string LoadoutTitle(string key) => key == DefaultLoadout ? "默认方案" : key;

        private void SelectLoadout(string name)
        {
            resettingLoadout = true;
            try { LoadoutBox.SelectedItem = name; }
            finally { resettingLoadout = false; }
        }

        private void LoadoutsBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (initialized && !resettingLoadout && LoadoutBox.SelectedItem is string name && name != CurrentGame.CurrentLoadout)
                SwitchLoadout(name);
        }

        private bool SwitchLoadout(string name)
        {
            var previous = CurrentGame.CurrentLoadout;
            var current = Global.ModList;
            if (!CurrentGame.Loadouts.TryGetValue(name, out var target))
            {
                SelectLoadout(previous);
                return false;
            }
            try
            {
                CurrentGame.CurrentLoadout = name;
                Global.ModList = target ?? new();
                if (HasDirectory)
                    Refresh(switching: true);
                else
                    DisplayNoLibrary();
                SelectLoadout(name);
                Global.UpdateConfig();
                Global.logger.WriteLine($"已切换到加载方案“{LoadoutTitle(name)}”。", LoggerType.Info);
                return true;
            }
            catch (Exception ex) when (ModLoader.IsConfigError(ex))
            {
                CurrentGame.CurrentLoadout = previous;
                Global.ModList = current;
                SelectLoadout(previous);
                Refresh();
                return false;
            }
        }

        private void EditLoadouts_Click(object sender, RoutedEventArgs e)
        {
            string previous = CurrentGame.CurrentLoadout;
            var choices = new List<Choice>
            {
                new() { OptionText = "新建加载方案", OptionSubText = "复制当前开关和顺序，可在新方案中独立调整", Index = 0 },
                new() { OptionText = "重命名当前方案", OptionSubText = "保留所有模组和加载顺序", Index = 1 },
                new() { OptionText = "删除当前方案", OptionSubText = "切换到另一个方案，保留模组文件", Index = 2 }
            };
            var choice = new ChoiceWindow(choices, "编辑加载方案") { Owner = this };
            choice.ShowDialog();
            if (!choice.choice.HasValue)
                return;
            if (choice.choice == 2)
            {
                var next = Global.LoadoutItems.FirstOrDefault(item => item != previous);
                if (next == null)
                {
                    ManagerPrompt.Show(this, "至少要保留一个加载方案。", "无法删除");
                    return;
                }
                if (ManagerPrompt.Show(this, $"删除“{LoadoutTitle(previous)}”并切换到“{LoadoutTitle(next)}”？模组文件会保留。",
                    "删除加载方案", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes || !SwitchLoadout(next))
                    return;
                Global.LoadoutItems.Remove(previous);
                CurrentGame.Loadouts.Remove(previous);
                Global.UpdateConfig();
                return;
            }

            bool rename = choice.choice == 1;
            var edit = new EditWindow(rename ? previous : null, false) { Owner = this };
            edit.ShowDialog();
            if (String.IsNullOrWhiteSpace(edit.loadout))
                return;
            string key = edit.loadout;
            if (CurrentGame.Loadouts.ContainsKey(key) || Global.LoadoutItems.Any(n => LoadoutTitle(n) == LoadoutTitle(key)))
            {
                ManagerPrompt.Show(this, "已有同名方案，请换一个名称。", "加载方案名称重复");
                return;
            }
            resettingLoadout = true;
            try
            {
                if (rename)
                {
                    int index = Global.LoadoutItems.IndexOf(previous);
                    CurrentGame.Loadouts.Remove(previous);
                    CurrentGame.Loadouts.Add(key, Global.ModList);
                    CurrentGame.CurrentLoadout = key;
                    Global.LoadoutItems[index] = key;
                }
                else
                {
                    var copy = new ObservableCollection<Mod>(Global.ModList.Select(CloneRow));
                    CurrentGame.Loadouts.Add(key, copy);
                    CurrentGame.CurrentLoadout = key;
                    Global.LoadoutItems.Add(key);
                    if (HasDirectory)
                        BindRows(copy);
                    else
                        Global.ModList = copy;
                }
                LoadoutBox.SelectedItem = key;
                Global.UpdateConfig();
                Global.logger.WriteLine($"当前加载方案为“{LoadoutTitle(key)}”。", LoggerType.Info);
            }
            finally { resettingLoadout = false; }
        }

        internal static Mod CloneRow(Mod source) => new()
        {
            name = source.name, enabled = source.enabled, ValidConfig = source.ValidConfig,
            Author = source.Author, Version = source.Version, LoadIndex = source.LoadIndex,
            AdditionalData = source.AdditionalData == null ? null : new(source.AdditionalData)
        };
    }
}
