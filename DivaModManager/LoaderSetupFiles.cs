using SharpCompress.Archives;
using SharpCompress.Readers;
using System;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Threading;
using Tomlyn;
using Tomlyn.Model;

namespace DivaModManager
{
    // Keep an immutable snapshot while the user reviews the release and downloads it.
    // No path from a release archive is ever used as a destination.
    internal sealed class LoaderSetupFiles
    {
        private const string LibraryName = "dinput8.dll";
        private const string ConfigName = "config.toml";
        private const int MaxLibraryBytes = 64 * 1024 * 1024;
        private const int MaxConfigBytes = 4 * 1024 * 1024;
        private readonly string gameFolder;
        private readonly string libraryPath;
        private readonly string configPath;
        private readonly byte[] originalLibrary;
        private readonly byte[] originalConfig;

        internal bool HasLibrary => originalLibrary != null;
        internal bool HasUsableLibrary { get; }
        internal bool HasConfig => originalConfig != null;

        internal LoaderSetupFiles(string launcher)
        {
            if (!IsLauncher(launcher, "DivaMegaMix.exe"))
                throw new InvalidDataException("找不到游戏程序，请重新选择 Steam 游戏目录中的 DivaMegaMix.exe。");
            gameFolder = Path.GetDirectoryName(Path.GetFullPath(launcher));
            if (gameFolder.StartsWith(@"\\", StringComparison.Ordinal) ||
                File.GetAttributes(gameFolder).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("请从本地游戏目录设置加载器，不能使用网络目录或链接。");

            libraryPath = Path.Combine(gameFolder, LibraryName);
            configPath = Path.Combine(gameFolder, ConfigName);
            originalConfig = ReadLocal(configPath, MaxConfigBytes);
            if (HasConfig)
                ResolveModsFolder(originalConfig);
            originalLibrary = ReadLocal(libraryPath, MaxLibraryBytes);
            HasUsableLibrary = HasLibrary && IsWindowsLibrary(originalLibrary);
        }

        internal static bool IsLauncher(string path, string executable) =>
            !String.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
            !path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith("//", StringComparison.Ordinal) &&
            Path.GetFileName(path).Equals(executable, StringComparison.OrdinalIgnoreCase) && File.Exists(path);

        private static byte[] ReadLocal(string path, int maximum)
        {
            var file = new FileInfo(path);
            if (!file.Exists)
                return null;
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > maximum)
                throw new InvalidDataException($"文件 {file.Name} 是链接或大小异常，未改动原文件。");
            return File.ReadAllBytes(path);
        }

        private string ResolveModsFolder(byte[] bytes)
        {
            var data = bytes.AsSpan();
            if (data.StartsWith(Encoding.UTF8.Preamble))
                data = data[Encoding.UTF8.Preamble.Length..];
            var source = new UTF8Encoding(false, true).GetString(data);
            if (String.IsNullOrWhiteSpace(source) || !Toml.TryToModel(source, out TomlTable values, out _))
                throw new InvalidDataException("加载器的 config.toml 为空或格式有误，原文件已保留。请修复后重试。");

            // DivaModLoader uses "mods" when the key is absent. Avoid serializing
            // the table again, which would erase comments and alter custom fields.
            var configured = values.TryGetValue("mods", out var raw) ? raw as string : "mods";
            if (String.IsNullOrWhiteSpace(configured) || configured.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidDataException("加载器 config.toml 的 mods 必须是本地模组目录名。");
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured, gameFolder));
            var name = Path.GetFileName(folder);
            if (!String.Equals(Path.GetDirectoryName(folder), gameFolder, StringComparison.OrdinalIgnoreCase) ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' '))
                throw new InvalidDataException("加载器的 mods 须直接位于游戏目录下。暂不支持嵌套或外部目录，原配置已保留。");
            if (File.Exists(folder) || Directory.Exists(folder) &&
                File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("模组路径是文件或链接，请在 config.toml 指定有效的本地目录。");
            return folder;
        }

        internal string UseExisting()
        {
            if (!HasUsableLibrary || !HasConfig)
                throw new InvalidDataException("加载器缺少有效的 Windows x64 文件或配置，请重新设置。");
            var folder = ResolveModsFolder(originalConfig);
            Directory.CreateDirectory(folder);
            return folder;
        }

        internal string Install(string archivePath, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var (library, template) = ReadArchive(archivePath, token);
            var config = originalConfig ?? template ??
                throw new InvalidDataException("加载器压缩包缺少 config.toml，无法完成首次安装。");
            if (!File.Exists(Path.Combine(gameFolder, "DivaMegaMix.exe")) ||
                File.GetAttributes(gameFolder).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("下载时游戏目录已改变，请重新设置。");
            var folder = ResolveModsFolder(config);
            if (HasConfig && !originalConfig.AsSpan().SequenceEqual(ReadLocal(configPath, MaxConfigBytes)))
                throw new IOException("下载时加载器配置已改变，请重新检查。");
            if (HasLibrary && !originalLibrary.AsSpan().SequenceEqual(ReadLocal(libraryPath, MaxLibraryBytes)))
                throw new IOException("下载时 dinput8.dll 已改变，请重新检查。");

            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(folder);
            if (!HasConfig)
                ModConfiguration.WriteAtomic(configPath, config, createOnly: true);
            try
            {
                // Do not interrupt the commit between the two files. An existing
                // loader is replaced only if it still matches the captured copy.
                ModConfiguration.WriteAtomic(libraryPath, library, originalLibrary, createOnly: !HasLibrary);
                return folder;
            }
            catch
            {
                if (!HasConfig && config.AsSpan().SequenceEqual(ReadLocal(configPath, MaxConfigBytes)))
                    File.Delete(configPath);
                throw;
            }
        }

        private static (byte[] Library, byte[] Config) ReadArchive(string path, CancellationToken token)
        {
            byte[] library = null, config = null;
            using var archive = ArchiveFactory.OpenArchive(path, ReaderOptions.ForFilePath);
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.IsDirectory)
                    continue;
                var name = entry.Key?.Replace('\\', '/');
                if (name?.StartsWith("./", StringComparison.Ordinal) == true)
                    name = name[2..];
                var isLibrary = String.Equals(name, LibraryName, StringComparison.OrdinalIgnoreCase);
                if (!isLibrary && !String.Equals(name, ConfigName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (ZipExtractor.IsUnsupportedEntry(entry) || entry.Size <= 0 ||
                    entry.Size > (isLibrary ? MaxLibraryBytes : MaxConfigBytes) ||
                    (isLibrary ? library : config) != null)
                    throw new InvalidDataException($"加载器压缩包的 {name} 无效或重复，请核对发布文件。");
                var bytes = new byte[(int)entry.Size];
                using var input = entry.OpenEntryStream();
                input.ReadExactly(bytes);
                if (isLibrary)
                    library = bytes;
                else
                    config = bytes;
            }
            if (library == null)
                throw new InvalidDataException("加载器压缩包缺少 dinput8.dll，请核对发布文件。");
            if (!IsWindowsLibrary(library))
                throw new InvalidDataException("加载器文件损坏或不是 Windows x64 动态链接库。");
            return (library, config);
        }

        private static bool IsWindowsLibrary(byte[] library)
        {
            try
            {
                using var binary = new PEReader(new MemoryStream(library, writable: false));
                var header = binary.PEHeaders.CoffHeader;
                return binary.PEHeaders.PEHeader?.Magic == PEMagic.PE32Plus &&
                    header.Machine == Machine.Amd64 && header.Characteristics.HasFlag(Characteristics.Dll);
            }
            catch (BadImageFormatException)
            {
                return false;
            }
        }
    }
}
