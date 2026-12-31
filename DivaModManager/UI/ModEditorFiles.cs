using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Tomlyn;
using Tomlyn.Model;

namespace DivaModManager.UI
{
    internal static class ModEditorFiles
    {
        internal static string NameError(string name, bool folder)
        {
            if (String.IsNullOrWhiteSpace(name))
                return folder ? "请输入模组名称。" : "请输入加载方案名称。";
            if (name.Any(Char.IsControl))
                return "名称中不能包含换行或其他控制字符。";
            if (!folder)
                return null;
            if (name.Length > 255)
                return "文件夹名称不能超过 255 个字符。";
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return "文件夹名称不能包含 \\ / : * ? \" < > | 等字符。";
            if (name.EndsWith(' ') || name.EndsWith('.'))
                return "文件夹名称不能以空格或句点结尾。";
            var stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(stem[3]))
                return "这是 Windows 保留的设备名，请换一个名称。";
            return null;
        }

        private static string Root(string mods)
        {
            if (String.IsNullOrWhiteSpace(mods) || !Path.IsPathFullyQualified(mods) || !Directory.Exists(mods))
                throw new DirectoryNotFoundException("找不到模组目录，请先在主窗口设置游戏路径。");
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mods));
            if (Path.GetDirectoryName(root) == null)
                throw new InvalidDataException("请选择游戏的模组目录，不能使用驱动器根目录。");
            return root;
        }

        internal static string ModFile(string mods, string name, string file)
        {
            if (NameError(name, true) is string error)
                throw new InvalidDataException(error);
            var root = Root(mods);
            var path = Path.Combine(root, name, file);
            SongEditService.ValidatePathUnderRoot(root, path);
            return path;
        }

        private static string NewFolder(string root, string name, string source = null)
        {
            var folder = Path.GetDirectoryName(ModFile(root, name, "config.toml"));
            // Windows supports case-only renames. Directory.Move still refuses a distinct target.
            if (!String.Equals(folder, source, StringComparison.OrdinalIgnoreCase) &&
                (Directory.Exists(folder) || File.Exists(folder)))
                throw new IOException("模组目录中已有同名文件或文件夹，请换一个名称。");
            return folder;
        }

        internal static string LoadoutName(GameConfig game, string name)
        {
            if (NameError(name, false) is string error)
                throw new InvalidDataException(error);
            if (game.Loadouts.ContainsKey(name))
                throw new InvalidDataException("已有同名加载方案，请换一个名称。");
            return name;
        }

        internal static void Rename(GameConfig game, string oldName, string newName)
        {
            var root = Root(game.ModsFolder);
            var source = Path.GetDirectoryName(ModFile(root, oldName, "config.toml"));
            if (oldName == newName)
                throw new InvalidDataException("请输入不同的名称。");
            var target = NewFolder(root, newName, source);
            var rows = game.Loadouts.Values.Where(list => list != null).SelectMany(list => list)
                .Where(row => String.Equals(row?.name, oldName, StringComparison.OrdinalIgnoreCase)).ToArray();
            var loaderPath = Path.Combine(Path.GetDirectoryName(root), "config.toml");
            ModConfiguration.Change change = null;
            if (File.Exists(loaderPath))
            {
                var loader = new ModConfiguration(loaderPath);
                loader.CheckModsFolder(root);
                change = loader.SetPriority(loader.Priority.Select(entry => RenamePriority(root, source, target, entry)));
            }

            Directory.Move(source, target);
            try
            {
                change?.Apply();
            }
            catch (Exception error) when (ModLoader.IsConfigError(error))
            {
                try { Directory.Move(target, source); }
                catch (Exception rollback) when (ModLoader.IsConfigError(rollback))
                {
                    throw new IOException($"保存加载顺序失败，目录也未能还原。请核对“{newName}”和“{oldName}”。", rollback);
                }
                throw;
            }
            foreach (var row in rows)
                row.name = newName;
        }

        // Only change entries that point to this mod or one of its explicitly mounted subdirectories.
        private static string RenamePriority(string root, string source, string target, string entry)
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry, root));
            if (!String.Equals(path, source, StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return entry;
            var result = target + path[source.Length..];
            if (!Path.IsPathFullyQualified(entry))
                result = Path.GetRelativePath(root, result);
            return entry.Contains('/') && !entry.Contains('\\') ? result.Replace('\\', '/') : result;
        }

        internal static TomlTable NewConfig(string name, string author, string version, string date, string description)
        {
            var table = new TomlTable { ["enabled"] = true, ["include"] = new[] { "." }, ["name"] = name };
            void Add(string key, string value)
            {
                if (!String.IsNullOrWhiteSpace(value))
                    table.Add(key, value);
            }
            Add("author", author);
            Add("version", version);
            Add("date", date);
            Add("description", description);
            return table;
        }

        internal static async Task<(string Folder, string Note)> CreateAsync(
            string mods, TomlTable config, string preview, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var root = Root(mods);
            var folder = NewFolder(root, (string)config["name"]);
            var staging = Path.Combine(Path.GetDirectoryName(root), ".dmm-create-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                await File.WriteAllTextAsync(Path.Combine(staging, "config.toml"), Toml.FromModel(config), token)
                    .ConfigureAwait(false);
                if (!String.IsNullOrWhiteSpace(preview))
                    await CopyPreviewAsync(preview.Trim().Trim('"'), staging, token).ConfigureAwait(false);

                // Publish once, only after both files are ready. A concurrent install wins without being replaced.
                token.ThrowIfCancellationRequested();
                SongEditService.MovePackageDirectory(staging, folder, token);
                return (folder, ModLoader.RegisterInstall(folder));
            }
            finally
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, true);
            }
        }

        private static async Task CopyPreviewAsync(string path, string staging, CancellationToken token)
        {
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
                throw new FileNotFoundException("找不到预览图，请重新选择图片。");
            var extension = Path.GetExtension(path);
            if (extension.ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".ico" or ".webp"))
                throw new InvalidDataException("不支持这种预览图格式，请选择常用图片文件。");

            using var input = File.OpenRead(path);
            try
            {
                var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
                if (decoder.Frames.Count == 0 || decoder.Frames[0].PixelWidth <= 0)
                    throw new InvalidDataException("预览图没有可读取的画面。");
            }
            catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException)
            {
                throw new InvalidDataException("预览图损坏或系统无法解码，请改用其他图片。", ex);
            }
            input.Position = 0;
            using var output = new FileStream(Path.Combine(staging, "Preview" + extension), FileMode.CreateNew, FileAccess.Write);
            await input.CopyToAsync(output, token).ConfigureAwait(false);
        }
    }
}
