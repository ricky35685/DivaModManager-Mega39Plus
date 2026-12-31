using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DivaModManager
{
    public static class ModLoader
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

        private static string Canonical(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        private static string ConfigPath(string mods) =>
            Path.Combine(Path.GetDirectoryName(Canonical(mods)) ?? throw new InvalidDataException("模组目录缺少上级路径。"), "config.toml");

        private static string ModPath(string mods, string name)
        {
            if (String.IsNullOrWhiteSpace(name) || name is "." or ".." || Path.GetFileName(name) != name)
                throw new InvalidDataException("模组目录名无效。");
            var path = Path.Combine(mods, name, "config.toml");
            SongEditService.ValidatePathUnderRoot(mods, path);
            return path;
        }

        private static string Resolve(string mods, string name) =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(name.Replace('/', Path.DirectorySeparatorChar), Path.GetFullPath(mods)));

        internal static bool IsConfigError(Exception error) => error is IOException or UnauthorizedAccessException or
            InvalidDataException or ArgumentException or NotSupportedException or System.Security.SecurityException;

        // Refresh observes the current loader state. Only a deliberate change
        // of loadout restores the saved on/off choices from Config.json.
        internal static List<Mod> Read(string mods, IEnumerable<Mod> saved, bool switching, Action<string> warn)
        {
            var previous = saved.Where(m => !String.IsNullOrEmpty(m?.name)).DistinctBy(m => m.name, Names)
                .Select((m, i) => (m, i)).ToDictionary(item => item.m.name, Names);
            var priority = new Dictionary<string, int>(Names);
            var config = ConfigPath(mods);
            if (File.Exists(config))
            {
                try
                {
                    foreach (var name in new ModConfiguration(config).Priority)
                        priority.TryAdd(Resolve(mods, name), priority.Count);
                }
                catch (Exception ex) when (IsConfigError(ex))
                {
                    priority.Clear();
                    warn?.Invoke($"加载器配置无法读取。{ex.Message}");
                }
            }

            var result = new List<Mod>();
            foreach (var dir in new DirectoryInfo(mods).EnumerateDirectories())
            {
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                var mod = new Mod { name = dir.Name };
                result.Add(mod);
                var path = Path.Combine(dir.FullName, "config.toml");
                if (!File.Exists(path))
                    continue;
                try
                {
                    var enabled = new ModConfiguration(path).Enabled;
                    mod.ValidConfig = true;
                    mod.enabled = switching && previous.TryGetValue(dir.Name, out var old) ? old.m.enabled :
                        enabled && (priority.Count == 0 || priority.ContainsKey(dir.FullName));
                }
                catch (Exception ex) when (IsConfigError(ex))
                {
                    warn?.Invoke($"{dir.Name} 配置无法读取。{ex.Message}");
                }
            }

            var ordered = result.OrderBy(m => previous.TryGetValue(m.name, out var old) ? old.i : Int32.MaxValue)
                .ThenBy(m => m.name, Names).ToList();
            if (!switching && priority.Count > 0)
            {
                // Preserve disabled rows but show active entries in actual loader order.
                var active = new Queue<Mod>(ordered.Where(m => m.enabled)
                    .OrderBy(m => priority[Resolve(mods, m.name)]));
                for (int i = 0; i < ordered.Count; i++)
                    if (ordered[i].enabled)
                        ordered[i] = active.Dequeue();
            }
            return ordered;
        }

        internal static void Apply(string mods, IReadOnlyList<Mod> rows, IEnumerable<Mod> changed)
        {
            var edits = new List<ModConfiguration.Change>();
            foreach (var mod in changed)
            {
                var path = ModPath(mods, mod.name);
                edits.Add(new ModConfiguration(path).SetEnabled(mod.enabled));
            }
            var config = ConfigPath(mods);
            if (File.Exists(config))
            {
                var loader = new ModConfiguration(config);
                loader.CheckModsFolder(mods);
                var priority = rows.Where(m => m.enabled).Select(m => m.name).ToList();
                // The top-level grid cannot represent a nested mount. Retain
                // these entries at their original positions in the list.
                var root = Canonical(mods);
                var old = loader.Priority;
                for (int i = 0; i < old.Length; i++)
                {
                    var target = Resolve(root, old[i]);
                    if (!Names.Equals(Path.GetDirectoryName(target), root) ||
                        (Directory.Exists(target) && !rows.Any(m => Names.Equals(m.name, Path.GetFileName(target)))))
                        priority.Insert(Math.Min(i, priority.Count), old[i]);
                }
                // DML treats an empty list as "scan every folder". Keep the
                // previous restriction when turning off the last listed mod,
                // so excluded folders with enabled=true don't spring to life.
                if (priority.Count > 0 || old.Length == 0)
                    edits.Add(loader.SetPriority(priority));
            }
            ModConfiguration.ApplyAll(edits);
        }

        // Append only explicit new installs in priority-restricted libraries.
        // Replacing a package must leave a disabled directory disabled.
        internal static string RegisterInstall(string path)
        {
            try
            {
                path = Canonical(path);
                var mods = Path.GetDirectoryName(path) ?? throw new InvalidDataException("安装目录缺少上级路径。");
                var file = ConfigPath(mods);
                if (!File.Exists(file))
                    return "";
                var loader = new ModConfiguration(file);
                loader.CheckModsFolder(mods);
                var current = loader.Priority;
                var enabled = loader.Enabled;
                var name = Path.GetFileName(path);
                if (current.Length != 0 && !current.Any(p => Names.Equals(Resolve(mods, p), path)))
                {
                    if (!new ModConfiguration(ModPath(mods, name)).Enabled)
                        return "。新模组默认停用，可在主窗口启用";
                    loader.SetPriority(current.Append(name))?.Apply();
                }
                return enabled ? "" : "。加载器当前已关闭";
            }
            catch (Exception ex) when (IsConfigError(ex))
            {
                return $"。文件已安装，未能同步加载顺序，请检查 config.toml。{ex.Message}";
            }
        }

        public static void Build()
        {
            try
            {
                Apply(Global.config.Configs[Global.config.CurrentGame].ModsFolder, Global.ModList.ToArray(), Array.Empty<Mod>());
            }
            catch (Exception ex) when (IsConfigError(ex))
            {
                Global.logger?.WriteLine($"无法保存加载顺序。{ex.Message}", LoggerType.Warning);
            }
        }
    }
}
