using DivaModManager.SongPacks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Syntax;

namespace DivaModManager
{
    // Both local imports and downloads are staged on the same volume as Mods.
    // Only the private workspace is disposable. Never extract into the active folder.
    internal sealed class ModTransferInstaller : IDisposable
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        internal static readonly object CommitGate = new();
        private static readonly HashSet<string> ProgramExtensions = new(Names)
        {
            ".dll", ".asi", ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".vbs", ".vbe",
            ".js", ".jse", ".lnk", ".msi", ".msp", ".scr", ".hta", ".reg", ".url", ".wsh", ".wsf",
            ".pif", ".cpl", ".ocx", ".sys", ".jar", ".py", ".pyw", ".sh", ".lua", ".ahk"
        };
        internal static bool IsProgram(string file) => ProgramExtensions.Contains(Path.GetExtension(file));
        internal (string Folder, string Name)? SinglePackage => packages.Count == 1 ? packages[0] : null;
        private readonly string mods;
        private readonly string parent;
        private readonly string workspace;
        private readonly List<(string Folder, string Name)> packages = new();
        private bool loadsCode;

        private ModTransferInstaller(string modsFolder)
        {
            mods = ModsPath(modsFolder);
            parent = Path.GetDirectoryName(mods);
            workspace = Path.Combine(parent, ".dmm-mod-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workspace);
        }

        internal static string ModsPath(string folder)
        {
            if (!Directory.Exists(folder))
                throw new DirectoryNotFoundException("未找到模组目录，请先设置游戏路径。");
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (Path.GetDirectoryName(path) == null)
                throw new InvalidDataException("请使用独立的模组目录。");
            RejectLink(path);
            return path;
        }

        internal static string[] Install(string archive, string modsFolder, string suggestedName,
            Metadata metadata = null, CancellationToken token = default)
        {
            using var stage = Prepare([archive], modsFolder, suggestedName, token);
            return stage.InstallNew(metadata, token);
        }

        internal static string[] Install(IEnumerable<string> sources, string modsFolder, CancellationToken token = default)
        {
            using var stage = Prepare(sources, modsFolder, null, token);
            return stage.InstallNew(null, token);
        }

        internal static ModTransferInstaller Prepare(IEnumerable<string> sources, string modsFolder,
            string suggestedName, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var stage = new ModTransferInstaller(modsFolder);
            try
            {
                foreach (var source in sources.Distinct(Names))
                {
                    token.ThrowIfCancellationRequested();
                    stage.Stage(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)), suggestedName, token);
                }
                if (stage.packages.Count == 0)
                    throw new InvalidDataException("请选择包含模组的目录或压缩包。");
                return stage;
            }
            catch
            {
                stage.Dispose();
                throw;
            }
        }

        private void Stage(string source, string suggested, CancellationToken token)
        {
            var root = Path.Combine(workspace, packages.Count.ToString());
            var folder = Directory.Exists(source);
            RejectLink(source);
            if (folder)
            {
                if (Path.GetDirectoryName(source) == null || ContainsPath(source, mods) || ContainsPath(mods, source))
                    throw new InvalidDataException("请从当前模组目录以外的独立目录导入。");
                CopyTree(source, root, token);
            }
            else
            {
                var extension = Path.GetExtension(source).ToLowerInvariant();
                if (extension is not (".zip" or ".7z" or ".rar"))
                    throw new InvalidDataException("请选择 ZIP、7z 或 RAR 压缩包。");
                Span<byte> header = stackalloc byte[8];
                using (var input = File.OpenRead(source))
                    input.ReadExactly(header);
                if (PackArchive.Extension(header) != extension)
                    throw new InvalidDataException("文件格式与扩展名不一致，请核对下载内容。");
                Directory.CreateDirectory(root);
                SongEditService.ExtractArchiveSafely(source, root, token);
            }

            // A nested config may belong to a selectable component of its parent.
            // Only install independent top-level package roots.
            var before = packages.Count;
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.TryPop(out var path))
            {
                token.ThrowIfCancellationRequested();
                var config = Path.Combine(path, "config.toml");
                if (File.Exists(config))
                {
                    var model = ValidateConfig(path);
                    if (model.TryGetValue("dll", out var dll) && dll is TomlArray { Count: > 0 })
                        loadsCode = true;
                    var name = path == root
                        ? (folder ? Path.GetFileName(source) :
                            LocalSongPack.Value(model, "name") ?? suggested ?? Path.GetFileNameWithoutExtension(source))
                        : Path.GetFileName(path);
                    packages.Add((path, FolderName(name)));
                    continue;
                }
                foreach (var child in Directory.EnumerateDirectories(path).OrderByDescending(name => name, Names))
                    if (!Names.Equals(Path.GetFileName(child), "__MACOSX"))
                        pending.Push(child);
            }
            if (packages.Count == before)
                throw new InvalidDataException($"「{suggested ?? Path.GetFileName(source)}」中未找到含 config.toml 的模组目录。");
        }

        private static string FolderName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var clean = new string(name.Where(ch => !invalid.Contains(ch) && !Char.IsControl(ch)).Take(160).ToArray())
                .Trim().TrimEnd('.', ' ');
            var first = clean.Split('.')[0].Trim().ToUpperInvariant();
            if (first is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$" ||
                first.Length == 4 && (first.StartsWith("COM") || first.StartsWith("LPT")) && Char.IsDigit(first[3]))
                clean = "_" + clean;
            return String.IsNullOrEmpty(clean) ? "新模组" : clean;
        }

        private static bool ContainsPath(string root, string path) => Names.Equals(root, path) ||
            path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        private static void RejectLink(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("目录或文件包含符号链接、联接点，已停止安装。");
        }

        private void CopyTree(string source, string target, CancellationToken token)
        {
            var buffer = new byte[64 * 1024];
            var pending = new Stack<(string Source, string Target)>();
            pending.Push((source, target));
            while (pending.TryPop(out var next))
            {
                token.ThrowIfCancellationRequested();
                RejectLink(next.Source);
                Directory.CreateDirectory(next.Target);
                foreach (var entry in new DirectoryInfo(next.Source).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    RejectLink(entry.FullName);
                    if (Names.Equals(entry.Name, Path.GetFileName(workspace)))
                        throw new IOException("导入目录与暂存目录重叠，请先将模组移至其他位置。");
                    var destination = Path.Combine(next.Target, entry.Name);
                    if (entry is DirectoryInfo)
                    {
                        pending.Push((entry.FullName, destination));
                        continue;
                    }
                    using (var input = File.OpenRead(entry.FullName))
                    using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        StreamExtensions.CopyExact(input, output, input.Length, buffer, token);
                    File.SetLastWriteTimeUtc(destination, entry.LastWriteTimeUtc);
                }
            }
        }

        private static TomlTable ValidateConfig(string root) => ValidateConfig(root, out _);

        internal static TomlTable ValidateConfig(string root, out ModConfiguration settings)
        {
            var file = Path.Combine(root, "config.toml");
            if (new FileInfo(file).Length > 16 * 1024 * 1024)
                throw new InvalidDataException("模组配置文件过大，无法安全读取。");
            settings = new ModConfiguration(file);
            _ = settings.Enabled;
            var config = Toml.ToModel(File.ReadAllText(file));
            foreach (var key in new[] { "include", "dll" })
            {
                if (!config.TryGetValue(key, out var value))
                    continue;
                if (value is not TomlArray paths)
                    throw new InvalidDataException($"模组配置中的 {key} 必须是路径数组。");
                foreach (var raw in paths)
                {
                    if (raw is not string path || String.IsNullOrWhiteSpace(path) ||
                        Path.IsPathRooted(path) || path.Contains(':') || !ContainsPath(root, Path.GetFullPath(path, root)))
                        throw new InvalidDataException($"模组配置中的 {key} 含有无效路径或指向了模组目录之外。");
                }
            }
            return config;
        }

        internal bool ContainsPrograms(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (loadsCode)
                return true;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var package in packages)
            {
                token.ThrowIfCancellationRequested();
                foreach (var path in Directory.EnumerateFiles(package.Folder, "*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (IsProgram(path))
                        return true;
                }
            }
            return false;
        }

        private static void WriteMetadata(string folder, byte[] previous, Metadata metadata)
        {
            if (metadata == null)
                return;
            var path = Path.Combine(folder, "mod.json");
            ModConfiguration.WriteAtomic(path, ModTransferMetadata.Merge(previous, metadata));
        }

        internal string[] InstallNew(Metadata metadata, CancellationToken token)
        {
            foreach (var package in packages)
            {
                token.ThrowIfCancellationRequested();
                WriteMetadata(package.Folder, null, metadata);
            }

            var installed = new List<(string Original, string Target)>();
            lock (CommitGate)
            {
                RejectLink(mods);
                token.ThrowIfCancellationRequested();
                try
                {
                    foreach (var (folder, name) in packages)
                    {
                        token.ThrowIfCancellationRequested();
                        var destination = Path.Combine(mods, name);
                        for (var i = 2; Path.Exists(destination); i++)
                        {
                            token.ThrowIfCancellationRequested();
                            destination = Path.Combine(mods, $"{name} ({i})");
                        }
                        SongEditService.ValidatePathUnderRoot(mods, Path.Combine(destination, "config.toml"));
                        SongEditService.MovePackageDirectory(folder, destination, token);
                        installed.Add((folder, destination));
                    }
                    token.ThrowIfCancellationRequested();
                }
                catch (Exception ex)
                {
                    var remaining = new List<string>();
                    foreach (var item in installed.AsEnumerable().Reverse())
                    {
                        try { SongEditService.MovePackageDirectory(item.Target, item.Original); }
                        catch (Exception rollback) when (ModLoader.IsConfigError(rollback)) { remaining.Add(item.Target); }
                    }
                    if (remaining.Count > 0)
                        throw new IOException($"安装未完成，请核对未能撤回的目录。{String.Join("、", remaining)}", ex);
                    throw;
                }
                foreach (var item in installed)
                {
                    var note = ModLoader.RegisterInstall(item.Target);
                    if (note.Length > 0)
                        Global.logger?.WriteLine(Path.GetFileName(item.Target) + note, LoggerType.Warning);
                }
            }
            return installed.Select(item => item.Target).ToArray();
        }

        internal string Replace(string target, byte[] expected, Metadata metadata, CancellationToken token)
        {
            var result = ReplaceChecked(target, expected, metadata, null, token);
            if (!result.Success)
                throw new IOException(result.Message);
            return result.BackupPath;
        }

        internal SongEditResult ReplaceChecked(string target, byte[] expected, Metadata metadata,
            string expectedConfigStamp, CancellationToken token, Action beforeCommit = null)
        {
            token.ThrowIfCancellationRequested();
            var incomingPage = ModTransferPage.From(metadata);
            if (incomingPage == null || expected == null || ModTransferPage.From(ModTransferMetadata.Read(expected)) != incomingPage)
                throw new InvalidDataException("下载来源与当前模组的发布页不一致，请重新核对。");
            target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
            if (!Names.Equals(Path.GetDirectoryName(target), mods))
                throw new InvalidDataException("所选模组不在当前模组目录内。");
            var name = Path.GetFileName(target);
            var candidates = packages.Where(package => packages.Count == 1 || Names.Equals(package.Name, name)).ToArray();
            if (candidates.Length != 1)
                throw new InvalidDataException("压缩包包含多个模组，无法确定要替换的目录。请选用单独的完整包。");

            var staging = candidates[0].Folder;
            var sidecar = Path.Combine(target, "mod.json");
            var oldFile = Path.Combine(target, "config.toml");
            SongEditService.ValidatePathUnderRoot(mods, sidecar);
            SongEditService.ValidatePathUnderRoot(mods, oldFile);
            var old = new ModConfiguration(oldFile);
            if (expectedConfigStamp != null && expectedConfigStamp != old.ContentStamp)
                throw new IOException("模组配置已变更，请重新检查更新。");
            var incoming = Path.Combine(staging, "config.toml");
            new ModConfiguration(incoming).SetEnabled(old.Enabled)?.Apply();
            CopySettings(oldFile, incoming);
            ValidateConfig(staging);
            foreach (var image in Directory.EnumerateFiles(target, "preview.*"))
            {
                token.ThrowIfCancellationRequested();
                if (Path.GetExtension(image).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp"))
                    continue;
                RejectLink(image);
                var destination = Path.Combine(staging, Path.GetFileName(image));
                if (!File.Exists(destination))
                    File.Copy(image, destination);
            }
            WriteMetadata(staging, expected, metadata);

            var backup = Path.Combine(parent, ".DivaModManager-Backups", "Mods",
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..10], name);
            lock (CommitGate)
            {
                token.ThrowIfCancellationRequested();
                SongEditService.ValidatePathUnderRoot(parent, Path.Combine(backup, "config.toml"));
                if (ContainsPath(mods, backup))
                    throw new InvalidDataException("备份目录不能位于模组目录内。");
                SongEditService.ValidatePathUnderRoot(mods, sidecar);
                if (new FileInfo(sidecar).Length != expected.Length ||
                    !File.ReadAllBytes(sidecar).AsSpan().SequenceEqual(expected) ||
                    old.ContentStamp != new ModConfiguration(oldFile).ContentStamp)
                    throw new IOException("模组资料或配置已变更，请重新检查更新。");
                beforeCommit?.Invoke();
                var result = SongEditService.CommitPack(staging, target, backup, token);
                return result.Success ? result :
                    SongEditResult.Failed(result.Message.Replace("旧曲包", "旧模组"), result.BackupPath);
            }
        }

        // Keep compatible user options in the author's new TOML. Structural
        // fields (include, dll) must follow the layout of the new package.
        private static void CopySettings(string oldFile, string incoming)
        {
            var previous = Toml.ToModel(File.ReadAllText(oldFile));
            var text = File.ReadAllText(incoming);
            var updated = Toml.ToModel(text);
            var document = Toml.Parse(text);
            var next = text;
            object Lookup(TomlTable section, KeySyntax key)
            {
                object current = section;
                foreach (var part in key.DotKeys.Select(p => p.Key).Prepend(key.Key))
                {
                    var name = part is BareKeySyntax bare ? bare.Key.Text : ((StringValueSyntax)part).Value;
                    if (current is not TomlTable table || !table.TryGetValue(name, out current))
                        return null;
                }
                return current;
            }

            // Work backwards so offsets remain valid. Array-of-table entries
            // have no stable key, so keep the new release's content for those.
            void Merge(TomlTable oldTable, TomlTable newTable, IEnumerable<KeyValueSyntax> pairs)
            {
                foreach (var pair in pairs.Reverse())
                {
                    var key = pair.Key.ToString().Trim().Trim('\'', '"');
                    if (oldTable == previous && key.ToLowerInvariant() is "name" or "author" or "date" or
                        "description" or "version" or "enabled" or "include" or "dll")
                        continue;
                    var value = Lookup(oldTable, pair.Key);
                    var current = Lookup(newTable, pair.Key);
                    if (value is null or TomlTable or TomlTableArray || value.GetType() != current?.GetType() || Equals(current, value))
                        continue;
                    var literal = Toml.FromModel(new TomlTable { ["option"] = value });
                    var span = pair.Value.Span;
                    next = next[..span.Start.Offset] + literal[(literal.IndexOf('=') + 1)..].Trim() + next[(span.End.Offset + 1)..];
                }
            }

            foreach (var section in document.Tables.OfType<TableSyntax>().Reverse())
                if (Lookup(previous, section.Name) is TomlTable oldTable && Lookup(updated, section.Name) is TomlTable newTable)
                    Merge(oldTable, newTable, section.Items);
            Merge(previous, updated, document.KeyValues);
            if (next != text)
            {
                var bom = File.ReadAllBytes(incoming).AsSpan().StartsWith(Encoding.UTF8.Preamble);
                File.WriteAllText(incoming, next, new UTF8Encoding(bom));
            }
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(workspace) && Names.Equals(Path.GetDirectoryName(workspace), parent) &&
                    Path.GetFileName(workspace).StartsWith(".dmm-mod-", StringComparison.Ordinal))
                {
                    RejectLink(workspace);
                    Directory.Delete(workspace, true);
                }
            }
            catch (Exception ex) when (ModLoader.IsConfigError(ex))
            {
                Global.logger?.WriteLine($"暂存目录未能清理，请关闭占用文件的程序后检查 {workspace}。", LoggerType.Warning);
            }
        }
    }
}
