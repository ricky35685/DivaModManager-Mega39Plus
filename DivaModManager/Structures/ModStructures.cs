using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using DivaModManager.UI;

namespace DivaModManager
{
    public class Mod : INotifyPropertyChanged
    {
        private bool isEnabled;
        private bool validConfig;
        private int loadIndex;
        public event PropertyChangedEventHandler PropertyChanged;
        public string name { get; set; }
        public bool enabled
        {
            get => isEnabled;
            set
            {
                if (isEnabled == value) return;
                isEnabled = value;
                PropertyChanged?.Invoke(this, new(nameof(enabled)));
            }
        }
        internal bool ValidConfig
        {
            get => validConfig;
            set
            {
                if (validConfig == value) return;
                validConfig = value;
                PropertyChanged?.Invoke(this, new(nameof(ConfigReady)));
            }
        }
        [JsonIgnore] public string Author { get; internal set; }
        [JsonIgnore] public string Version { get; internal set; }
        [JsonIgnore] public int LoadIndex
        {
            get => loadIndex;
            internal set
            {
                if (loadIndex == value) return;
                loadIndex = value;
                PropertyChanged?.Invoke(this, new(nameof(LoadIndex)));
            }
        }
        [JsonIgnore] public bool ConfigReady => ValidConfig;
        [JsonExtensionData] public Dictionary<string, JsonElement> AdditionalData { get; set; }
    }
    public class Metadata
    {
        public int? id { get; set; }
        public Uri preview { get; set; }
        public string submitter { get; set; }
        public Uri avi { get; set; }
        public Uri upic { get; set; }
        public Uri caticon { get; set; }
        public string cat { get; set; }
        public string description { get; set; }
        public Uri homepage { get; set; }
        public DateTime? lastupdate { get; set; }
        public DateTime? skippedupdate { get; set; }
    }
    public class Config
    {
        [JsonExtensionData] public Dictionary<string, JsonElement> AdditionalData { get; set; }
        public string CurrentGame { get; set; }
        public Dictionary<string, GameConfig> Configs { get; set; }
        public double? LeftGridWidth { get; set; }
        public double? RightGridWidth { get; set; }
        public double? TopGridHeight { get; set; }
        public double? BottomGridHeight { get; set; }
        public double? Height { get; set; }
        public double? Width { get; set; }
        public bool Maximized { get; set; }
        public bool LogCollapsed { get; set; } = true;
    }
    public class GameConfig
    {
        [JsonExtensionData] public Dictionary<string, JsonElement> AdditionalData { get; set; }
        public string Launcher { get; set; }
        public string GamePath { get; set; }
        public bool LauncherOption { get; set; }
        public int LauncherOptionIndex { get; set; }
        public bool LauncherOptionConverted { get; set; }
        public bool FirstOpen { get; set; }
        public string ModsFolder { get; set; }
        public string ModLoaderVersion { get; set; }
        public string CurrentLoadout { get; set; }
        public Dictionary<string, ObservableCollection<Mod>> Loadouts { get; set; }
    }
    public class Choice
    {
        public string OptionText { get; set; }
        public string OptionSubText { get; set; }
        public int Index { get; set; }
    }
}
