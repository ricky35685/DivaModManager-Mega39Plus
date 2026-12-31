using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DivaModManager.UI;

namespace DivaModManager
{
    // Whole directories move on the same volume. A failed batch does not delete
    // any source or replace an unrelated folder that has since appeared.
    internal sealed class ModRemoval
    {
        private readonly string[] names;
        private readonly string mods;
        internal string Backup { get; }

        private ModRemoval(string folder, IEnumerable<string> entries)
        {
            mods = ModTransferInstaller.ModsPath(folder);
            names = entries.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (names.Length == 0)
                throw new InvalidDataException("请先选择要移除的模组。");
            Backup = Path.Combine(Path.GetDirectoryName(mods), ".DivaModManager-Backups", "RemovedMods",
                $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        }

        internal static ModRemoval MoveToBackup(string folder, IEnumerable<string> names)
        {
            var batch = new ModRemoval(folder, names);
            batch.Move(false);
            return batch;
        }

        internal void Restore(string folder)
        {
            if (!String.Equals(ModTransferInstaller.ModsPath(folder), mods, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("模组目录已变化，无法在其他游戏目录中撤销。");
            Move(true);
        }

        private void Move(bool restoring)
        {
            var pairs = new List<(string Source, string Destination)>();
            var root = Path.GetDirectoryName(mods);
            foreach (string name in names)
            {
                var active = Path.GetDirectoryName(ModEditorFiles.ModFile(mods, name, "config.toml"));
                var saved = Path.Combine(Backup, name);
                SongEditService.ValidatePathUnderRoot(root, Path.Combine(saved, "config.toml"));
                var source = restoring ? saved : active;
                var destination = restoring ? active : saved;
                if (!Directory.Exists(source))
                    throw new DirectoryNotFoundException($"找不到“{name}”的目录，请刷新后重试。");
                if (Directory.Exists(destination) || File.Exists(destination))
                    throw new IOException($"“{name}”的目标位置已被占用，没有覆盖任何文件。");
                pairs.Add((source, destination));
            }

            if (!restoring)
                Directory.CreateDirectory(Backup);
            int moved = 0;
            try
            {
                foreach (var pair in pairs)
                {
                    SongEditService.MovePackageDirectory(pair.Source, pair.Destination);
                    moved++;
                }
            }
            catch (Exception error) when (ModLoader.IsConfigError(error))
            {
                bool partial = false;
                for (int i = moved - 1; i >= 0; i--)
                {
                    try { SongEditService.MovePackageDirectory(pairs[i].Destination, pairs[i].Source); }
                    catch (Exception rollback) when (ModLoader.IsConfigError(rollback)) { partial = true; }
                }
                if (partial)
                    throw new IOException($"部分目录未能还原，请核对模组目录和备份位置。{Backup}", error);
                throw;
            }
        }
    }
}
