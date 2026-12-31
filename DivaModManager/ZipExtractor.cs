using Onova.Services;
using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using SevenZipExtractor;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace DivaModManager
{
    public class ZipExtractor : IPackageExtractor
    {
        private static string NativeLibraryPath =>
            Path.Combine(AppContext.BaseDirectory, Environment.Is64BitProcess ? "x64" : "x86", "7z.dll");

        internal static ArchiveFile OpenSevenZip(string path) => new(path, NativeLibraryPath);

        internal static void VerifyNativeLibrary()
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            using (var entry = zip.CreateEntry("check").Open())
                entry.WriteByte(1);

            buffer.Position = 0;
            using var archive = new ArchiveFile(buffer, SevenZipFormat.Zip, NativeLibraryPath);
            using var extracted = new MemoryStream();
            archive.Entries[0].Extract(extracted);
            if (extracted.Length != 1 || extracted.GetBuffer()[0] != 1)
                throw new InvalidDataException("The bundled 7-Zip library could not extract the test archive.");
        }

        public Task ExtractPackageAsync(string sourceFilePath, string destDirPath,
            IProgress<double> progress = null, CancellationToken cancellationToken = default)
        {
            try
            {
                if (Path.GetExtension(sourceFilePath).Equals(".7z", StringComparison.InvariantCultureIgnoreCase))
                {
                    using (var archive = OpenSevenZip(sourceFilePath))
                    {
                        archive.Extract(destDirPath);
                    }
                }
                else
                {
                    using (Stream stream = File.OpenRead(sourceFilePath))
                    using (var reader = ReaderFactory.OpenReader(stream, ReaderOptions.ForExternalStream))
                    {
                        while (reader.MoveToNextEntry())
                        {
                            if (!reader.Entry.IsDirectory)
                            {
                                reader.WriteEntryToDirectory(destDirPath, new ExtractionOptions()
                                {
                                    ExtractFullPath = true,
                                    Overwrite = true
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                Global.logger.WriteLine($"解压程序更新失败：{exception.Message}", LoggerType.Error);
                throw;
            }
            finally
            {
                File.Delete(sourceFilePath);
            }

            return Task.CompletedTask;
        }

    }
}
