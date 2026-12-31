using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using DivaModManager.SongPacks;

namespace DivaModManager.Batch
{
    internal static class BatchGuard
    {
        internal static void CheckGameStopped(string mods)
        {
            var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(mods));
            if (parent == null || !File.Exists(Path.Combine(parent.FullName, "DivaMegaMix.exe")))
                return;
            var games = Process.GetProcessesByName("DivaMegaMix");
            try
            {
                if (games.Length > 0)
                    throw new IOException("游戏正在运行，请退出游戏后再试。");
            }
            finally
            {
                foreach (var game in games)
                    game.Dispose();
            }
        }

        internal static bool IsFolderName(string name) =>
            !String.IsNullOrWhiteSpace(name) && name != "." && name != ".." &&
            name.TrimEnd('.', ' ') == name && name.IndexOfAny(Path.GetInvalidFileNameChars()) == -1;

        internal static void CheckTarget(string mods, string folder, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!IsFolderName(folder))
                throw new InvalidDataException("模组目录名无效，请刷新列表。");
            var path = Path.Combine(mods, folder);
            RepairTarget.Guard(mods, path);
            if (!Directory.Exists(path))
                throw new DirectoryNotFoundException("模组目录已移走，请刷新列表。");
            if (RepairJournal.Interrupted(mods, token).Any(r =>
                String.Equals(r.Record.Folder, folder, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("上次修复尚未结束，请在曲包管理中先处理「中断恢复」。");
        }
    }
}
