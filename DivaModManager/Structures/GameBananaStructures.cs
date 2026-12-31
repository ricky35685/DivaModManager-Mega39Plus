using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Serialization;

namespace DivaModManager
{
    public class GameBananaItem
    {
        [JsonPropertyName("Game().name")]
        public string Game { get; set; }
        [JsonPropertyName("name")]
        public string Name { get; set; }
        [JsonPropertyName("views")]
        public int? Views { get; set; }
        [JsonPropertyName("downloads")]
        public int? Downloads { get; set; }
        [JsonPropertyName("likes")]
        public int? Likes { get; set; }
        [JsonPropertyName("Owner().name")]
        public string Owner { get; set; }
        [JsonPropertyName("description")]
        public string Description { get; set; }
        [JsonPropertyName("RootCategory().name")]
        public string RootCat { get; set; }
        [JsonPropertyName("Preview().sSubFeedImageUrl()")]
        public Uri SubFeedImage { get; set; }
        [JsonPropertyName("Preview().sStructuredDataFullsizeUrl()")]
        public Uri EmbedImage { get; set; }
        [JsonPropertyName("Updates().bSubmissionHasUpdates()")]
        public bool? HasUpdates { get; set; }

        [JsonPropertyName("Updates().aGetLatestUpdates()")]
        public GameBananaItemUpdate[] Updates { get; set; }
        [JsonPropertyName("Files().aFiles()")]
        public Dictionary<string, GameBananaItemFile> Files { get; set; }

    }
    public class GameBananaItemFile
    {
        [JsonPropertyName("_idRow")]
        public string Id { get; set; }
        [JsonPropertyName("_sFile")]
        public string FileName { get; set; }

        [JsonPropertyName("_nFilesize")]
        public long Filesize { get; set; }
        [JsonIgnore]
        public string ConvertedFileSize => StringConverters.FormatSize(Filesize);

        [JsonPropertyName("_sDownloadUrl")]
        public string DownloadUrl { get; set; }

        [JsonPropertyName("_sDescription")]
        public string Description { get; set; }
        [JsonPropertyName("_bContainsExe")]
        public bool ContainsExe { get; set; }
        [JsonPropertyName("_nDownloadCount")]
        public int Downloads { get; set; }
        [JsonIgnore]
        public string DownloadString => StringConverters.FormatNumber(Downloads);

        [JsonPropertyName("_tsDateAdded")]
        public long DateAddedLong { get; set; }

        [JsonIgnore]
        public DateTime DateAdded => ModDisplay.UnixDate(DateAddedLong) ?? default;

        [JsonIgnore]
        public string TimeSinceUpload => ModDisplay.RelativeDate(DateAdded, "上传", includeAction: false);
    }
    public class GameBananaGame
    {
        [JsonPropertyName("_sName")]
        public string Name { get; set; }
    }
    public class GameBananaAPIV4
    {
        [JsonPropertyName("_sName")]
        public string Title { get; set; }
        [JsonPropertyName("_aGame")]
        public GameBananaGame Game { get; set; }
        [JsonPropertyName("_sProfileUrl")]
        public Uri Link { get; set; }
        [JsonIgnore]
        public Uri Image => GameBananaImage.FirstImage(Media);
        [JsonPropertyName("_aPreviewMedia")]
        public List<GameBananaImage> Media { get; set; }
        [JsonPropertyName("_sDescription")]
        public string Description { get; set; }
        [JsonPropertyName("_aSubmitter")]
        public GameBananaMember Owner { get; set; }
        [JsonPropertyName("_aCategory")]
        public GameBananaCategory Category { get; set; }
        [JsonPropertyName("_aSuperCategory")]
        public GameBananaCategory RootCategory { get; set; }
        [JsonIgnore]
        public string CategoryName => StringConverters.FormatSingular(RootCategory?.Name, Category?.Name);
        [JsonIgnore]
        public string DisplayCategory => ModDisplay.Category(RootCategory?.Name, Category?.Name);
        [JsonPropertyName("_aFiles")]
        public List<GameBananaItemFile> Files { get; set; }
        [JsonPropertyName("_tsDateUpdated")]
        public long? DateUpdatedLong { get; set; }

        [JsonIgnore]
        public DateTime? DateUpdated => ModDisplay.UnixDate(DateUpdatedLong);
        [JsonPropertyName("_aAlternateFileSources")]
        public List<GameBananaAlternateFileSource> AlternateFileSources { get; set; }
        [JsonPropertyName("_bHasUpdates")]
        public bool? HasUpdates { get; set; }
        [JsonPropertyName("_aLatestUpdates")]
        public GameBananaItemUpdate[] Updates { get; set; }
    }
    public class GameBananaInstallerIntegration
    {
        [JsonPropertyName("_sDownloadUrl")]
        public string Download { get; set; }
    }
    public class GameBananaCategory
    {
        [JsonPropertyName("_idRow")]
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public int? ID { get; set; }
        [JsonPropertyName("_idParentCategoryRow")]
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public int? RootID { get; set; }
        [JsonPropertyName("_sModelName")]
        public string Model { get; set; }
        [JsonPropertyName("_sName")]
        public string Name { get; set; }
        [JsonPropertyName("_sIconUrl")]
        public Uri Icon { get; set; }
        [JsonIgnore]
        public bool HasIcon => SongPacks.PackSource.IsWebUrl(Icon);
        [JsonIgnore]
        public string DisplayName => ModDisplay.Category(Name);
    }
    public class GameBananaMember
    {
        [JsonPropertyName("_sName")]
        public string Name { get; set; }
        [JsonPropertyName("_sAvatarUrl")]
        public Uri Avatar { get; set; }
        [JsonPropertyName("_sUpicUrl")]
        public Uri Upic { get; set; }
        [JsonIgnore]
        public bool HasUpic => SongPacks.PackSource.IsWebUrl(Upic);
    }
    public class GameBananaItemUpdate
    {
        [JsonPropertyName("_sTitle")]
        public string Title { get; set; }
        [JsonPropertyName("_sVersion")]
        public string Version { get; set; }

        [JsonPropertyName("_aChangeLog")]
        public GameBananaItemUpdateChange[] Changes { get; set; }

        [JsonPropertyName("_sText")]
        public string Text { get; set; }

        [JsonPropertyName("_tsDateAdded")]
        public long DateAddedLong { get; set; }

        [JsonIgnore]
        public DateTime DateAdded => ModDisplay.UnixDate(DateAddedLong) ?? default;
    }
    public class GameBananaItemUpdateChange
    {
        [JsonPropertyName("cat")]
        public string Category { get; set; }

        [JsonIgnore]
        public string DisplayCategory => ModDisplay.ChangeCategory(Category);

        [JsonPropertyName("text")]
        public string Text { get; set; }
    }
    public class GameBananaRecord
    {
        [JsonPropertyName("_sName")]
        public string Title { get; set; }
        [JsonIgnore]
        public bool IsSpoiler => Title?.StartsWith("(SPOILER)", StringComparison.OrdinalIgnoreCase) == true;
        [JsonPropertyName("_sProfileUrl")]
        public Uri Link { get; set; }
        [JsonPropertyName("_aAlternateFileSources")]
        public List<GameBananaAlternateFileSource> AlternateFileSources { get; set; }
        [JsonIgnore]
        public bool HasAltLinks => AlternateFileSources?.Count > 0;
        [JsonIgnore]
        public bool IsSongPack => (RootCategory?.ID == SongPacks.SongPackRelease.CategoryId ||
            Category?.ID == SongPacks.SongPackRelease.CategoryId) &&
            SongPacks.SongPackRelease.TryGetId(Link?.ToString(), out _);
        [JsonIgnore]
        public Uri Image => GameBananaImage.FirstImage(Media);
        [JsonPropertyName("_aPreviewMedia")]
        public List<GameBananaImage> Media { get; set; }
        [JsonPropertyName("_sDescription")]
        public string Description { get; set; }
        [JsonIgnore]
        public bool HasDescription => Description?.Length > 40;
        [JsonIgnore]
        public List<GameBananaImage> DisplayImages => Media?.Where(item => item?.ImageUri != null).ToList() ?? new();
        [JsonPropertyName("_sText")]
        public string Text { get; set; }
        [JsonIgnore]
        public string ConvertedText => ModDisplay.PlainText(String.IsNullOrWhiteSpace(Text) ? Description : Text);
        [JsonPropertyName("_nViewCount")]
        public int Views { get; set; }
        [JsonPropertyName("_nLikeCount")]
        public int Likes { get; set; }
        [JsonPropertyName("_nDownloadCount")]
        public int Downloads { get; set; }
        [JsonIgnore]
        public string DownloadString => StringConverters.FormatNumber(Downloads);
        [JsonIgnore]
        public string ViewString => StringConverters.FormatNumber(Views);
        [JsonIgnore]
        public string LikeString => StringConverters.FormatNumber(Likes);
        [JsonPropertyName("_aSubmitter")]
        public GameBananaMember Owner { get; set; }
        [JsonPropertyName("_aFiles")]
        public List<GameBananaItemFile> AllFiles { get; set; }
        [JsonPropertyName("_aCategory")]
        public GameBananaCategory Category { get; set; }
        [JsonPropertyName("_aRootCategory")]
        public GameBananaCategory RootCategory { get; set; }
        [JsonIgnore]
        public string CategoryName => StringConverters.FormatSingular(RootCategory?.Name, Category?.Name);
        [JsonIgnore]
        public string DisplayCategory => ModDisplay.Category(RootCategory?.Name, Category?.Name);
        [JsonIgnore]
        public bool HasLongCategoryName => DisplayCategory.Length > 15;
        [JsonIgnore]
        public bool Compatible => AllFiles?.Count > 0;

        [JsonPropertyName("_tsDateUpdated")]
        public long DateUpdatedLong { get; set; }

        [JsonIgnore]
        public DateTime DateUpdated => ModDisplay.UnixDate(DateUpdatedLong) ?? default;
        [JsonPropertyName("_tsDateAdded")]
        public long DateAddedLong { get; set; }

        [JsonIgnore]
        public DateTime DateAdded => ModDisplay.UnixDate(DateAddedLong) ?? default;
        [JsonIgnore]
        public string DateAddedFormatted => ModDisplay.RelativeDate(DateAdded, "发布");
        [JsonIgnore]
        public bool HasUpdates => DateUpdatedLong > 0 && DateUpdated > DateAdded;
        [JsonIgnore]
        public string DateUpdatedAgo => ModDisplay.RelativeDate(DateUpdated, "更新");
        [JsonPropertyName("_bIsNsfw")]
        public bool IsNsfw { get; set; }
    }
    public class GameBananaModList
    {
        public ObservableCollection<GameBananaRecord> Records { get; set; }
        public double TotalPages { get; set; }
        public DateTime TimeFetched = DateTime.UtcNow;
        public bool IsValid => (DateTime.UtcNow - TimeFetched).TotalMinutes < 15;
    }
    public class GameBananaAlternateFileSource
    {
        [JsonPropertyName("url")]
        public Uri Url { get; set; }
        [JsonPropertyName("description")]
        public string Description { get; set; } = "Mirror";
        [JsonIgnore]
        public string DisplayDescription => String.IsNullOrWhiteSpace(Description) ||
            Description.Trim().Equals("Mirror", StringComparison.OrdinalIgnoreCase) ? "备用下载" : Description;
    }
    public class GameBananaImage
    {
        private static readonly Uri Fallback = new("https://images.gamebanana.com/static/img/DefaultEmbeddables/Sound.jpg");

        internal static Uri FirstImage(List<GameBananaImage> media)
        {
            if (media != null)
                foreach (var item in media)
                    if (item?.ImageUri is Uri image)
                        return image;
            return Fallback;
        }

        [JsonIgnore]
        public Uri ImageUri
        {
            get
            {
                if (File == null || !String.Equals(Type, "image", StringComparison.OrdinalIgnoreCase))
                    return null;
                if (File.IsAbsoluteUri)
                    return SongPacks.PackSource.IsWebUrl(File) ? File : null;
                if (!SongPacks.PackSource.IsWebUrl(Base) || String.IsNullOrWhiteSpace(File.OriginalString))
                    return null;
                return Uri.TryCreate(Base.AbsoluteUri.TrimEnd('/') + "/" + File.OriginalString.TrimStart('/'),
                    UriKind.Absolute, out var uri) ? uri : null;
            }
        }

        [JsonPropertyName("_sType")]
        public string Type { get; set; }
        [JsonPropertyName("_sUrl")]
        public Uri Audio { get; set; }
        [JsonPropertyName("_sBaseUrl")]
        public Uri Base { get; set; }
        [JsonPropertyName("_sFile")]
        public Uri File { get; set; }
        [JsonPropertyName("_sCaption")]
        public string Caption { get; set; }
    }
}
