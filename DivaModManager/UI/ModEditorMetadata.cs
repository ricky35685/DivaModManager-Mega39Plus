using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager.UI
{
    internal sealed class ModEditorMetadata
    {
        private readonly string mods;
        private readonly string name;
        private readonly DateTime folderCreated;
        private readonly byte[] original;
        private readonly byte[] updated;
        internal Uri PreviousPage { get; }
        internal Uri Page { get; }

        private ModEditorMetadata(string root, string folder, DateTime created, byte[] bytes, Metadata previous, Metadata metadata)
        {
            mods = root;
            name = folder;
            folderCreated = created;
            original = bytes;
            Page = metadata.homepage;
            Uri oldPage = previous?.homepage;
            if (ModTransferMetadata.TryParsePage(oldPage?.ToString(), out var type, out var id))
                oldPage = ModTransferMetadata.Page(type, id);
            else if (previous?.id is > 0)
                oldPage = ModTransferMetadata.Page("DMA", previous.id.Value);

            // Reading a page never establishes an installed version. Keep markers only for the same source.
            var samePage = oldPage == Page;
            PreviousPage = samePage ? null : oldPage;
            metadata.lastupdate = samePage ? previous.lastupdate : null;
            metadata.skippedupdate = samePage ? previous.skippedupdate : null;
            updated = ModTransferMetadata.Merge(bytes, metadata);
        }

        internal static async Task<ModEditorMetadata> FetchAsync(string mods, string name, string input,
            HttpClient client, CancellationToken token)
        {
            if (!ModTransferMetadata.TryParsePage(input, out var type, out var id))
                throw new InvalidDataException("请输入 GameBanana 或 Diva 云盘的发布页地址或编号。");
            var path = ModEditorFiles.ModFile(mods, name, "mod.json");
            var folder = new DirectoryInfo(Path.GetDirectoryName(path));
            if (!folder.Exists)
                throw new DirectoryNotFoundException("模组目录已移动，请刷新列表后重试。");
            var created = folder.CreationTimeUtc;
            var original = File.Exists(path) ? await File.ReadAllBytesAsync(path, token).ConfigureAwait(false) : null;
            Metadata previous;
            try { previous = original == null ? null : ModTransferMetadata.Read(original); }
            catch (JsonException ex)
            {
                throw new InvalidDataException("现有 mod.json 格式有误。请先备份并修复或移走该文件。", ex);
            }

            var url = type == "DMA" ? $"https://divamodarchive.com/api/v1/posts/{id}" :
                $"https://gamebanana.com/apiv6/{type}/{id}?_csvProperties=_aSubmitter,_sDescription,_aPreviewMedia," +
                "_sProfileUrl,_aSuperCategory,_aCategory";
            var response = await client.GetByteArrayAsync(url, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Metadata metadata;
            try
            {
                metadata = type == "DMA"
                    ? ModTransferMetadata.From(JsonSerializer.Deserialize<DivaModArchivePost>(response) ?? throw new JsonException())
                    : ModTransferMetadata.From(JsonSerializer.Deserialize<GameBananaAPIV4>(response) ?? throw new JsonException());
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("发布站返回的资料格式有误，请核对地址或稍后重试。", ex);
            }
            if (metadata.homepage != ModTransferMetadata.Page(type, id))
                throw new InvalidDataException("返回的发布页与输入不符，未更改本地资料。");
            return new ModEditorMetadata(mods, name, created, original, previous, metadata);
        }

        internal void Save(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var path = ModEditorFiles.ModFile(mods, name, "mod.json");
            if (Directory.GetCreationTimeUtc(Path.GetDirectoryName(path)) != folderCreated)
                throw new IOException("模组目录已被移走或替换，请刷新后重试。");
            ModConfiguration.WriteAtomic(path, updated, original, createOnly: original == null);
        }
    }
}
