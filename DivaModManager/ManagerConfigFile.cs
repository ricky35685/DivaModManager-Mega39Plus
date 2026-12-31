using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace DivaModManager
{
    // The portable manager's Config.json is separate from the loader's TOML.
    // Do not let a failed read, two running copies or an external edit reset
    // existing loadouts when the window is closed.
    internal sealed class ManagerConfigFile
    {
        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
        };

        private readonly string path;
        private byte[] original;
        private byte[] snapshot;
        private readonly object gate = new();

        internal ManagerConfigFile(string path) => this.path = path;
        internal bool Loaded { get; private set; }

        internal Config Read()
        {
            lock (gate)
                return ReadCore();
        }

        private Config ReadCore()
        {
            Loaded = false;
            snapshot = null;
            original = File.Exists(path) ? File.ReadAllBytes(path) : null;
            if (original == null)
            {
                Loaded = true;
                return new Config();
            }
            var data = original.AsSpan();
            if (data.StartsWith(Encoding.UTF8.Preamble))
                data = data[Encoding.UTF8.Preamble.Length..];
            var value = JsonSerializer.Deserialize<Config>(data, Json);
            if (String.IsNullOrWhiteSpace(value?.CurrentGame) || value.Configs == null ||
                !value.Configs.ContainsKey(value.CurrentGame) || value.Configs.Values.Any(game => game == null))
                throw new InvalidDataException("没有找到有效的游戏配置。");
            // Compare the values, not the user's choice of indentation, BOM or
            // escaped characters. A read-only refresh should not rewrite a file.
            snapshot = JsonSerializer.SerializeToUtf8Bytes(value, Json);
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
            lock (gate)
            {
                if (!Loaded)
                    throw new InvalidDataException("管理器配置未成功读取。原文件保持不变。");
                var data = JsonSerializer.SerializeToUtf8Bytes(value, Json);
                if (snapshot != null && data.AsSpan().SequenceEqual(snapshot))
                    return;
                byte[] content = original != null && original.AsSpan().StartsWith(Encoding.UTF8.Preamble)
                    ? [.. Encoding.UTF8.Preamble, .. data] : data;
                ModConfiguration.WriteAtomic(path, content, original, createOnly: original == null);
                original = content;
                snapshot = data;
            }
        }
    }
}
