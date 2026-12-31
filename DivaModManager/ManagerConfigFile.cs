using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace DivaModManager
{
    // The portable manager's Config.json is separate from the loader's TOML.
    // Do not let a failed read, two running copies or an external edit reset
    // existing loadouts when the window is closed.
    internal sealed class ManagerConfigFile
    {
        private readonly string path;
        private byte[] original;
        private readonly object gate = new();

        internal ManagerConfigFile(string path) => this.path = path;
        internal bool Loaded { get; private set; }

        internal Config Read()
        {
            Loaded = false;
            original = File.Exists(path) ? File.ReadAllBytes(path) : null;
            if (original == null)
            {
                Loaded = true;
                return new Config();
            }
            var data = original.AsSpan();
            if (data.StartsWith(Encoding.UTF8.Preamble))
                data = data[Encoding.UTF8.Preamble.Length..];
            var value = JsonSerializer.Deserialize<Config>(data);
            if (String.IsNullOrWhiteSpace(value?.CurrentGame) || value.Configs == null ||
                !value.Configs.ContainsKey(value.CurrentGame) || value.Configs.Values.Any(game => game == null))
                throw new InvalidDataException("没有找到有效的游戏配置。");
            foreach (var game in value.Configs.Values.Where(game => game.FirstOpen && !game.LauncherOptionConverted))
            {
                game.LauncherOptionIndex = Convert.ToInt32(game.LauncherOption);
                game.LauncherOptionConverted = true;
            }
            Loaded = true;
            return value;
        }

        internal void Save(Config value)
        {
            if (!Loaded)
                throw new InvalidDataException("管理器配置未成功读取。原文件保持不变。");
            lock (gate)
            {
                var content = JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions { WriteIndented = true });
                if (original != null && content.AsSpan().SequenceEqual(original))
                    return;
                ModConfiguration.WriteAtomic(path, content, original, createOnly: original == null);
                original = content;
            }
        }
    }
}
