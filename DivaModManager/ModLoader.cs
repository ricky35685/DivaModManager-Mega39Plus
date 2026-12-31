using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DivaModManager
{
    public static class ModLoader
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private const string MissingLoader = "未找到加载器的 config.toml。可以单独切换模组开关，保存顺序或切换方案前请先设置游戏目录。";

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

        private static string Resolve(string root, string name)
        {
            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(name.Replace('/', Path.DirectorySeparatorChar), root));
            }
            catch (Exception ex) when (IsConfigError(ex))
            {
                throw new InvalidDataException("加载顺序中存在无效路径，请检查加载器配置文件中的 priority。", ex);
            }
        }

        internal static bool IsConfigError(Exception error) => error is IOException or UnauthorizedAccessException or
            InvalidDataException or ArgumentException or NotSupportedException or System.Security.SecurityException;

        private static Dictionary<string, int> ReadPriority(string root, Action<string> warn)
        {
            var priority = new Dictionary<string, int>(Names);
            var config = ConfigPath(root);
            if (!File.Exists(config))
            {
                warn?.Invoke(MissingLoader);
                return priority;
            }
            try
            {
                var loader = new ModConfiguration(config);
                int invalid = 0;
                foreach (var name in loader.Priority)
                {
                    // Match the song library: a broken entry does not erase the
                    // rest of the restriction. Writes still reject invalid paths.
                    try { priority.TryAdd(Resolve(root, name), priority.Count); }
                    catch (InvalidDataException) { invalid++; }
                }
                if (invalid > 0)
                    warn?.Invoke($"加载顺序中有 {invalid} 个无效路径，已跳过。请检查加载器配置文件中的 priority。");
                if (!loader.Enabled)
                    warn?.Invoke("加载器已关闭，已勾选的模组不会在游戏中生效。");
                loader.CheckModsFolder(root);
            }
            catch (Exception ex) when (IsConfigError(ex))
            {
                warn?.Invoke($"加载器配置异常。{UserErrorMessage.From(ex)}");
            }
            return priority;
        }

        // Refresh observes the current loader state. Only a deliberate change
        // of loadout restores the saved on/off choices from Config.json.
        internal static List<Mod> Read(string mods, IEnumerable<Mod> saved, bool switching, Action<string> warn)
        {
            var previous = new Dictionary<string, (Mod Row, int Index)>(Names);
            foreach (var row in saved ?? Array.Empty<Mod>())
                if (!String.IsNullOrWhiteSpace(row?.name))
                    previous.TryAdd(row.name, (row, previous.Count));
            var root = Canonical(mods);
            var priority = ReadPriority(root, warn);

            var result = new List<Mod>();
            foreach (var dir in new DirectoryInfo(root).EnumerateDirectories())
            {
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                previous.TryGetValue(dir.Name, out var old);
                var mod = new Mod { name = dir.Name, AdditionalData = old.Row?.AdditionalData };
                result.Add(mod);
                var path = Path.Combine(dir.FullName, "config.toml");
                if (!File.Exists(path))
                    continue;
                try
                {
                    var settings = new ModConfiguration(path);
                    mod.Author = settings.Author;
                    mod.Version = settings.Version;
                    var enabled = settings.Enabled;
                    mod.ValidConfig = true;
                    mod.enabled = switching && old.Row != null ? old.Row.enabled :
                        enabled && (priority.Count == 0 || priority.ContainsKey(dir.FullName));
                }
                catch (Exception ex) when (IsConfigError(ex))
                {
                    warn?.Invoke($"{dir.Name} 配置无法读取。{UserErrorMessage.From(ex)}");
                }
            }

            var ordered = result.OrderBy(m => previous.TryGetValue(m.name, out var old) ? old.Index : Int32.MaxValue)
                .ThenBy(m => m.name, Names).ToList();
            if (!switching && priority.Count > 0)
            {
                // Preserve disabled rows but show active entries in actual loader order.
                var active = new Queue<Mod>(ordered.Where(m => m.enabled)
                    .OrderBy(m => priority[Path.Combine(root, m.name)]));
                for (int i = 0; i < ordered.Count; i++)
                    if (ordered[i].enabled)
                        ordered[i] = active.Dequeue();
            }
            return ordered;
        }

        internal static void Apply(string mods, IReadOnlyList<Mod> rows, IEnumerable<Mod> changed,
            IEnumerable<Mod> createConfigs = null, bool requirePriority = false)
        {
            var root = Canonical(mods);
            var config = ConfigPath(root);
            var hasLoader = File.Exists(config);
            if (!hasLoader && (requirePriority || Directory.Exists(config)))
                throw new InvalidDataException(MissingLoader);

            var edits = new List<ModConfiguration.Change>();
            var approved = createConfigs?.Select(mod => mod?.name).ToHashSet(Names);
            var creating = approved is { Count: > 0 }
                ? rows.Where(row => approved.Contains(row.name)).ToArray() : Array.Empty<Mod>();
            if (creating.Length != (approved?.Count ?? 0) || creating.Any(mod => !mod.enabled))
                throw new InvalidDataException("待创建配置的模组已改变，请刷新后重新确认。");

            // The caller must have explicitly confirmed every missing file.
            // Commit the creations together with the switches and loader order.
            foreach (var mod in creating)
            {
                var path = ModPath(root, mod.name);
                if (File.Exists(path) || Directory.Exists(path))
                    throw new IOException($"“{mod.name}”的配置已存在，未覆盖新文件。请刷新后重试。");
                edits.Add(new ModConfiguration.Change(path, null,
                    "enabled = true\r\ninclude = [\".\"]\r\n"u8.ToArray()) { GuardRoot = root });
            }
            foreach (var mod in changed)
            {
                if (approved?.Contains(mod.name) == true)
                    continue;
                var path = ModPath(root, mod.name);
                if (new ModConfiguration(path).SetEnabled(mod.enabled) is { } change)
                    edits.Add(change with { GuardRoot = root });
            }
            if (hasLoader)
            {
                var loader = new ModConfiguration(config);
                loader.CheckModsFolder(root);
                _ = loader.Enabled;
                var old = loader.Priority;
                var priority = MergePriority(root, rows, old);
                // DML treats an empty list as "scan every folder". Keep the
                // previous restriction when turning off the last listed mod,
                // so excluded folders with enabled=true don't spring to life.
                if (priority.Count > 0 || old.Length == 0)
                    edits.Add(loader.SetPriority(priority));
            }
            ModConfiguration.ApplyAll(edits);
            foreach (var mod in creating)
                mod.ValidConfig = true;
        }

        // Reserve the original slots of nested mounts and folders the grid
        // cannot display. Fill the remaining slots in one pass in grid order.
        private static List<string> MergePriority(string root, IReadOnlyList<Mod> rows, string[] old)
        {
            var listed = rows.Select(row => row.name).ToHashSet(Names);
            var spelling = new Dictionary<string, string>(Names);
            var reserved = new bool[old.Length];
            for (int i = 0; i < old.Length; i++)
            {
                var target = Resolve(root, old[i]);
                var name = Path.GetFileName(target);
                if (!Names.Equals(Path.GetDirectoryName(target), root))
                    reserved[i] = true;
                else if (listed.Contains(name))
                    spelling.TryAdd(name, old[i]);
                else
                    reserved[i] = Directory.Exists(target);
            }

            var priority = new List<string>(Math.Max(old.Length, rows.Count));
            using var active = rows.Where(row => row.enabled).Select(row =>
                spelling.GetValueOrDefault(row.name, row.name)).GetEnumerator();
            for (int i = 0; i < old.Length; i++)
            {
                if (reserved[i])
                    priority.Add(old[i]);
                else if (active.MoveNext())
                    priority.Add(active.Current);
            }
            while (active.MoveNext())
                priority.Add(active.Current);
            return priority;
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
                return $"。文件已安装，未能同步加载顺序，请检查 config.toml。{UserErrorMessage.From(ex)}";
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
                Global.logger?.WriteLine($"无法保存加载顺序。{UserErrorMessage.From(ex)}", LoggerType.Warning);
            }
        }
    }
}
