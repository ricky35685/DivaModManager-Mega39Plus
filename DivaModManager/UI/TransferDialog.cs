using System;
using System.Collections.Generic;
using System.IO;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    internal sealed record TransferFile(string FileName, Uri FileUrl, string Info = null,
        string Description = null, bool ContainsExe = false);

    internal static partial class TransferDialog
    {
        private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

        // Keep the file name paired with its original source index, even if earlier URLs were invalid.
        internal static IReadOnlyList<TransferFile> FilesFor(DivaModArchivePost post)
        {
            var result = new List<TransferFile>();
            if (post?.Files == null) return result;
            for (var index = 0; index < post.Files.Count; index++)
            {
                if (!PackSource.TryParse(post.Files[index]?.OriginalString, out var url)) continue;
                var name = index < post.FileNames?.Count ? post.FileNames[index] : null;
                var file = FileLabel(name, url, index);
                if (file != null)
                {
                    var label = $"文件 {index + 1}";
                    result.Add(new TransferFile(file, url, file == label ? url.IdnHost : $"{label}  ·  {url.IdnHost}"));
                }
            }
            return result;
        }

        internal static IReadOnlyList<TransferFile> FilesFor(IEnumerable<GameBananaItemFile> files)
        {
            var result = new List<TransferFile>();
            if (files == null) return result;
            var index = -1;
            foreach (var item in files)
            {
                index++;
                if (!PackSource.TryParse(item?.DownloadUrl, out var url)) continue;
                var file = FileLabel(item.FileName, url, index);
                if (file == null) continue;
                var size = item.Filesize > 0 ? item.ConvertedFileSize : "大小未知";
                var uploaded = item.DateAddedLong > 0 && item.DateAdded != default
                    ? $"  ·  {item.DateAdded.ToLocalTime():yyyy-MM-dd} 上传"
                    : string.Empty;
                result.Add(new TransferFile(file, url,
                    $"{size}{uploaded}  ·  下载 {StringConverters.FormatNumber(Math.Max(0, item.Downloads))} 次",
                    ModDisplay.PlainText(item.Description), item.ContainsExe));
            }
            return result;
        }

        private static string FileLabel(string name, Uri url, int index)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                name = Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath));
                if (string.IsNullOrWhiteSpace(name) || !Path.HasExtension(name))
                    name = $"文件 {index + 1}";
            }

            return name is "." or ".." || name.IndexOfAny(InvalidNameChars) >= 0 || name.EndsWith('.') ||
                name.EndsWith(' ') ? null : name;
        }
    }
}
