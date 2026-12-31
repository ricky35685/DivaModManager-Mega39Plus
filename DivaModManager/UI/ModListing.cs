using System;
using System.Collections.Generic;
using System.Linq;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    internal sealed record ModPicture(Uri Image, string Caption);

    internal sealed class ModListing
    {
        public GameBananaRecord Banana { get; }
        public DivaModArchivePost Archive { get; }
        public string Name { get; }
        public string Author { get; }
        public string Category { get; }
        public string Updated { get; }
        public string Stats { get; }
        public string DateDetail { get; }
        public string Summary { get; }
        public string Description { get; }
        public Uri Page { get; }
        public string Warning { get; }
        public IReadOnlyList<ModPicture> Images { get; }
        public Uri Thumbnail => Warning == null ? Images.FirstOrDefault()?.Image : null;
        public string Placeholder => Warning ?? "暂无预览图";
        public int PackId { get; }
        public bool HasDownload { get; }
        public string ActionText => PackId != 0 ? "曲包动态" : HasDownload ? "下载并安装" : "发布页";
        public bool CanAct => PackId != 0 || HasDownload || DisplayLinks.IsWeb(Page);

        public ModListing(GameBananaRecord item)
        {
            Banana = item;
            Name = NameOrFallback(item.Title);
            Author = AuthorOrFallback(item.Owner?.Name);
            Category = item.DisplayCategory;
            Updated = item.HasUpdates ? item.DateUpdatedAgo : item.DateAddedFormatted;
            Stats = $"下载 {item.DownloadString}    喜欢 {item.LikeString}    浏览 {item.ViewString}";
            DateDetail = item.DateAdded > DateTime.UnixEpoch ? $"发布于 {item.DateAdded:yyyy-MM-dd}" : "发布时间未知";
            if (item.HasUpdates)
                DateDetail += $"    更新于 {item.DateUpdated:yyyy-MM-dd}";
            Description = item.ConvertedText;
            Summary = String.IsNullOrWhiteSpace(item.Description) ? Description : ModDisplay.PlainText(item.Description);
            Page = DisplayLinks.IsWeb(item.Link) ? item.Link : null;
            Warning = item.IsNsfw ? "敏感内容" : item.IsSpoiler ? "含剧透" : null;
            Images = item.DisplayImages.Select(i => new ModPicture(i.ImageUri, i.Caption)).ToArray();
            if (item.IsSongPack && SongPackRelease.TryGetId(Page?.ToString(), out int id))
                PackId = id;
            HasDownload = !item.IsSongPack && (item.Compatible || item.HasAltLinks);
        }

        public ModListing(DivaModArchivePost item)
        {
            Archive = item;
            Name = NameOrFallback(item.Name);
            Author = AuthorOrFallback(String.Join("、", (item.Authors ?? []).Select(a => a?.Name).Where(n => !String.IsNullOrWhiteSpace(n))));
            Category = item.DisplayCategory;
            Updated = item.DateUpdatedAgo;
            Stats = $"下载 {item.DownloadString}    喜欢 {item.LikeString}";
            DateDetail = item.Time > DateTime.UnixEpoch ? $"更新于 {item.Time:yyyy-MM-dd}" : "更新时间未知";
            Summary = Description = ModDisplay.PlainText(item.Text);
            Page = item.ID > 0 ? item.Link : null;
            Images = (item.Images ?? []).Where(DisplayLinks.IsWeb).Select(uri => new ModPicture(uri, null)).ToArray();
            PackId = item.IsSongPack ? -item.ID : 0;
            HasDownload = !item.IsSongPack && item.Files?.Any(DisplayLinks.IsWeb) == true;
        }

        private static string NameOrFallback(string value) => String.IsNullOrWhiteSpace(value) ? "未命名模组" : value;
        private static string AuthorOrFallback(string value) => String.IsNullOrWhiteSpace(value) ? "作者未注明" : value;
    }
}
