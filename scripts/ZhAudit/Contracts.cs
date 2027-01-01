using System.Text.RegularExpressions;
namespace ZhAudit;

// Non-visual identifiers and compatibility strings are kept in a separate table.
// Scope them to use-sites so that a new label reusing a protocol key is still audited.
internal static class Contracts
{
    private static readonly HashSet<string> DifficultyKeys = new(StringComparer.Ordinal)
    {
        "easy", "normal", "hard", "extreme", "encore",
        "ex_easy", "ex_normal", "ex_hard", "ex_extreme", "ex_encore"
    };
    private static bool IsFieldList(string value) =>
        Regex.IsMatch(value, @"^(?:_[A-Za-z0-9]+,)*_[A-Za-z0-9]+,?$");

    private static bool IsSiteMetadata(string file, string context, string owner, string value)
    {
        if (file is "FeedGenerator.cs" or "DMAFeedGenerator.cs" or "SongPacks/DivaPackClient.cs"
            && context is "Var:url" or "Var:query" or "Var:prefix" or "Call:ModFeedData.ReadAsync"
            && Regex.IsMatch(value, @"^[a-zA-Z0-9_{}?*:.\[\]&]+=[a-zA-Z0-9_{}?*:.\[\]&=]+$")) return true;
        switch (file)
        {
            case "ModTransferMetadata.cs":
                return owner == "Banana" && context == "Var:title" && value == "Custom Song"
                    || owner == "TryParsePage" && context == "Set:type" && value is "DMA" or "Mod"
                    || owner == "BananaTypes" && Regex.IsMatch(value, @"(?i)^(?:mod|sound|tool|wip|script|gui|map|skin|texture|gamefile|spray|thread|request|model|prefab|effect|sprite|tutorial|stamp)s?$");
            case "ModTransferCatalog.cs":
                return context == "Var:Fields" && IsFieldList(value) || value == "divamodmanager:";
            case "UI/ModEditorMetadata.cs":
                return context == "Var:url" && IsFieldList(value);
            case "SongPacks/SongPackClient.cs":
                return context == "Set:Category" && value == "Custom Songs"
                    || context is "Var:Properties" or "Call:Text" or "Call:Flag" or "Call:Number" or "Call:Rows"
                        or "Call:Time" or "Call:Field" or "Var:order" && IsFieldList(value)
                    || context == "Call:Text" && value is "description" or "text" or "url";
            case "SongPacks/DivaPackClient.cs":
                return context == "Set:Category" && value == "Song"
                    || context == "Call:Text" && value is "display_name" or "name" or "post_type" or "text" or "version"
                    || context == "Call:Flag" && value is "explicit" or "private"
                    || context == "Call:Elements" && value is "authors" or "dependencies" or "file_names" or "file_sizes" or "files";
            case "FeedGenerator.cs":
                return owner == "Model" && context == "Return" && value is "Mod" or "Sound" or "Wip"
                    || context == "Var:Properties" && IsFieldList(value);
            case "DMAFeedGenerator.cs":
                return context == "Var:type" && value == "UI" || context == "Call:CountAsync" && value == "{}/count?{}"
                    || context == "Return" && value == "query="
                    || context == "Var:order" && value is "download_count:desc" or "like_count:desc" or "time:desc";
        }
        return false;
    }
    static readonly HashSet<string> FeedKeys = Inspector.Sites.Where(x => x.Path == "ModDisplay.cs" && x.Owner == "BuildCategories" && x.Context == "Call:Add")
        .Where(x => Regex.IsMatch(x.Code, @"Add\s*\(\s*""[^""]+"",\s*""[^""]*[\u3400-\u9fff]") && !Regex.IsMatch(x.Text, @"[\u3400-\u9fff]"))
        .Select(x => Site.Clean(x.Text)).SelectMany(key => new[] { key, key.TrimEnd('s'), key.EndsWith("es", StringComparison.Ordinal) ? key[..^2] : key })
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> ClassifierKeys = Inspector.Sites
        .Where(x => x.Path == "ModDisplay.cs" && x.Origin == "cs" &&
            (x.Context == "Index:Key" || x.Context.StartsWith("Compare:", StringComparison.Ordinal) || x.Context == "Var:definitions"))
        .Select(x => Site.Clean(x.Text)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> EvidenceMappings = Inspector.Sites
        .Where(x => x.Path == "ModDisplay.cs" && x.Origin == "cs" && x.Owner == "Evidence" &&
            (x.Context.StartsWith("Compare:", StringComparison.Ordinal) || x.Context == "Var:definitions"))
        .Select(x => Site.Clean(x.Text)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    static bool MappedEvidence(string value)
    {
        string key = value.Split(": ")[0].Trim();
        return EvidenceMappings.Contains(key)
            || key == "configured plugin DLL{}" && EvidenceMappings.Contains("configured plugin DLL") && EvidenceMappings.Contains("configured plugin DLLs")
            || key == "{} New Classics song definition{}" && EvidenceMappings.Contains("New Classics song definition");
    }

    public static string? Reason(Site s)
    {
        string v = Site.Clean(s.Text), f = s.Path, c = s.Context, m = s.Owner;
        if (s.Origin != "cs") return null;
        if (IsSiteMetadata(f, c, m, v)) return "站点接口字段、分类键和协议名";
        if (f == "Audio/CloudSongCatalog.cs")
        {
            if (m == "Apple" && c == "Var:Apple" || m == "Deezer" && c == "Var:Deezer" ||
                m == "SearchAsync" && c == "Var:key" && v == "netease:" ||
                m == "SearchOtherPlatformsAsync" && c == "Declare" && v is "apple" or "deezer" ||
                m == "SearchPlatformAsync" && c == "Call:Items" && v is "results" or "data" ||
                m == "ReadApplePreview" && c == "Call:StringField" && v is "artistName" or "artworkUrl100" or "trackViewUrl" ||
                m == "ReadDeezerPreview" && c == "Call:StringField" && v is "link" or "cover_medium")
                return "音乐平台接口字段或内部键";
            if (c == "Call:Items" && (m == "SearchAsync" && v == "songs" ||
                m == "Read" && v is "artists" or "ar" or "alias" or "alia" or "transNames" or "tns")) return "网易云音乐曲目字段";
            if (m == "ArtistKeys" && c == "Call:Regex.Split") return "歌手署名分隔正则";
            if (m == "VoiceNames" && c == "Call:.Select" && v is "Hatsune Miku" or "KAITO" or "MEIKO" or "GUMI"
                or "IA" or "重音Teto" or "flower" or "V flower") return "歌手署名匹配词";
        }
        if (f == "Audio/VocalSongNames.cs" && (m == "ResolveAsync" && c == "Call:Items" && v == "items" ||
            m == "Resolve" && (c == "Call:Items" && v is "names" or "artists" ||
                c == "Call:Field" && v is "songType" or "value" or "defaultName" or "name" or "categories")))
            return "曲目别名和作者原始字段";
        if (f == "SongPacks/DivaPackClient.cs" && m == "ImageUrl" && c == "Declare" &&
            v is "image" or "image_url" or "thumbnail" or "thumbnail_url" or "cover" or "cover_url" or "icon")
            return "Diva 云盘封面字段";
        if (f == "Audio/CloudSongPlayer.cs" && (m == "Installed" && c == "Call:.GetValue" && v == "URL Protocol" ||
            m == "Command" && (c == "Call:JsonSerializer.SerializeToUtf8Bytes" && v is "song" or "play" ||
                c == "Return" && v == "orpheus://"))) return "网易云音乐桌面客户端协议";
        if (f == "SongPacks/PublishedSong.cs")
        {
            if (c == "Call:Pattern" && m is "Heading" or "PvLine" or "Named" or "Numbered" or "PlainRow" or "TableRow"
                or "TableCells" or "Bullet" or "Translation" or "Renamed" or "Annotation" or "SongCredit" or "Port"
                or "Rating" or "Bundle" or "Credit" or "NonSong" or "Spaces" or "Featuring") return "发布页曲目提取正则";
            if (m == "TrackListText" && c == "Call:Replace" && v == "PV_$1 - $2" ||
                m == "From" && (c == "Set:stem" && v == "Remix" || c == "Call:title.Split" && v == "by"))
                return "曲目行格式和署名分隔符";
        }
        if (f == "Batch/BatchLocalRepair.cs" && m == "CheckLayout")
        {
            if (c == "Var:hints" && v is "optional" or "disabled" or "dlc" or "restore" or "cut song" or
                "alternative" or "requires" or "dependenc" or "conflict") return "用于识别作者可选内容或依赖说明的关键词";
            if (c is "Declare" or "Var:field" && v is "name" or "version" or "author") return "曲包配置字段名";
        }

        if (f == "ModClassifier.cs")
        {
            if (c is "Call:AddUnique" or "Call:AddFlagEvidence" or "Call:ModClassification.Unknown" && MappedEvidence(v))
                return "分类判据已有中文映射";
            if ((c.StartsWith("Var:") || m is "BuildFormatVariant" or "GetChartFormatName") && (ClassifierKeys.Contains(v) || FeedKeys.Contains(v)))
                return "分类键已有中文映射";
            if (c == "Interpolation" && v == "s" && MappedEvidence("configured plugin DLL{}")) return "兼容分类证据的复数原始键";
            if (m == "GetChartFormatName" && v is "F" or "F 2nd/X" or "Future Tone") return "游戏作品名";
            if (c == "Call:DateTime.TryParseExact" && v == "yyMMddHH") return "时间格式";
            if (c == "Var:NewClassicsDifficultyNames" && DifficultyKeys.Contains(v)) return "谱面原始难度键";
        }
        if (f == "ModDisplay.cs" && c == "Var:definitions" && v == "New Classics song definition") return "解析旧分类判据前缀";
        if (f == "ModDisplay.cs" && m == "BuildCategories" && c == "Call:Add" && FeedKeys.Contains(v)) return "分类原始键及父类";
        if (f == "ModConfiguration.cs" && c == "Call:RootValue" && v == "version") return "原始配置字段";
        if (f == "LoaderSetupFiles.cs" && c == "Var:configured" && v == "mods"
            || f == "ModConfiguration.cs" && (c == "Call:Prepare" && v is "enabled" or "true" or "false"
                || c == "Call:SetPaths" && v is "include" or "priority")
            || f == "ModTransferInstaller.cs" && c == "Declare" && v == "include") return "加载器配置键或字段值";
        if (f == "UI/MainWindow.Details.cs" && m == "ReadDetails" && c == "Call:Value" && v is "date" or "description") return "本地模组资料字段";
        if (f == "Structures/SongStructures.cs" && m == "FormatLabels" && Regex.IsMatch(s.Code, @"\(\s*""[^""]*[\u3400-\u9fff][^""]*"",\s*""" + Regex.Escape(v) + @"""\s*\)"))
            return "中文显示值的旧搜索别名";
        if (f == "Structures/GameBananaStructures.cs" && m == "Description" && v == "Mirror" &&
           Inspector.Sites.Any(x => x.Path == f && x.Owner == "DisplayDescription" && x.Text == "备用下载") &&
           Inspector.Sites.Any(x => x.Path == "UI/AltLinkWindow.xaml" && x.Origin == "binding" && x.Text == "DisplayDescription") &&
           !Inspector.Sites.Any(x => x.Path == "UI/AltLinkWindow.xaml" && x.Origin == "binding" && x.Text == "Description"))
            return "镜像默认值由中文显示属性转换";
        if (f == "Structures/SongStructures.cs" && m == "KnownNames" && c == "Call:Array.AsReadOnly" && DifficultyKeys.Contains(v)) return "谱面原始难度键";
        if (f == "UI/SongManagerWindow.xaml.cs" && m is "BuildDifficultyFilterOptions" or "DifficultyOrder" && c is "Var:knownOrder" or "New:HashSet<string>" && DifficultyKeys.Contains(v)) return "谱面原始排序键";
        if (f == "SongCatalogService.cs" && (
            c == "Declare" && v is "script" or "script_nc" or "rom_steam/" or "rom_ps4/" or "rom_steam_region/" or "rom_steam_region_dlc/" ||
            c == "Call:Mega39PvDatabaseSyntax.IsIndexedFieldActive" && v == "another_song.0.name" ||
            c == "Call:ResolveAssetReference" && v == "chart" ||
            c is "Call:ReadNewClassicsDifficultyArray" or "Set:normalizedName" or "Call:normalizedName.Substring" && v is "ex_" or "extra_" ||
            c == "Call:IsStockReferencedMedia" && v is "movie" or "sound/song" ||
            c == "Var:keys" && Regex.IsMatch(v, @"^songinfo(?:_en)?\.(?:lyrics|music|arranger|pv_editor)$"))) return "曲库配置键";
        if (f == "SongCatalogService.Library.cs" && c == "Call:group.GroupBy" && v == "ARCADE") return "玩法原始键";
        if (f == "SongArtworkService.cs" && (c == "Var:prefix" && v == "SPR_SEL_PVTMB_"
            || c == "Call:expectedNames.Add" && v is "SPR_SEL_PV{}_SONG_BG{}" or "SPR_SEL_PV{}_SONG_JK{}"
            || c == "Var:marker" && v is "_SONG_BG" or "_SONG_JK" or "SONG_BG" or "SONG_JK")) return "资源标识";
        if (f == "SongEditService.cs" && (c == "Var:folderName" && v == "{}-{}-{}-pv{}-{}"
            || c == "Call:CreateBackupDirectory" && v is "artwork" or "artwork-image" or "metadata" or "delete"
            || c == "Call:WriteManifest" && v is "DeleteSong" or "UpdateMetadata" or "ReplaceArtwork" or "ReplaceArtworkImage"))
            return "备份目录名或恢复清单中的操作标识";
        if (f == "AutoUpdater.cs" && c == "Call:Metadata" && v is "DmmUpdateOwner" or "DmmUpdateRepository") return "程序集特性";
        if (f == "ManagerActivation.cs" && c == "New:Mutex" && v == @"Local\") return "系统互斥名称";
        if (c is "New:FontFamily" or "New:System.Windows.Media.FontFamily" && v == "Microsoft YaHei UI") return "字体名";
        if (v == "https:{}") return "网址协议";
        if (f == "UI/MainWindow.xaml.cs" && c == "Var:DefaultLoadout" && v == "Default" &&
           Inspector.Sites.Any(x => x.Path == "UI/MainWindow.xaml" && x.Context == "Setter.Text" && x.Text == "默认方案")) return "保留已有加载方案内部名称";
        if (f == "RegistryConfig.cs" && v is "\"{}\" -download \"%1\"" or "URL Protocol" or "URL:divamodmanager"
            or @"Software\Classes\DivaModManager" or @"shell\open\command") return "一键安装注册表键";
        if (f == "Setup.cs" && v is "console" or "blueskythlikesclouds" or "InstallLocation") return "加载器配置键或下载目录";
        if (f == "StringConverters.cs" && c == "Var:SizeUnits" && Regex.IsMatch(v, "^[KMGTPE]B$")) return "国际文件大小单位";
        if (f == "StringConverters.cs" && c == "Call:Replace" && v == "UI") return "原始站点类别缩写";
        if (f == "UI/SongManagerWindow.Library.cs" && c == "Call:.FindName" && v == "PART_ScrollViewer") return "WPF 模板部件";
        if (f == "Util.cs" && c == "Call:CultureInfo.GetCultureInfo" && v == "zh-CN") return "语言标记";
        if (c == "Call:LocalSongPack.Value" && v is "author" or "name" or "version"
            || c == "Call:metadata.Remove" && v is "id" or "skippedupdate"
            || c == "Call:response.Headers.TryGetValues" && v is "X-GbApi-Metadata_nRecordCount" or "X-Goog-Hash"
            || c == "Call:DateOnly.TryParseExact" && v == "MMM d, yyyy") return "元数据键或解析格式";
        if (f == "UI/ModEditorFiles.cs" && m == "NewConfig" && c == "Call:Add" && v is "author" or "date" or "description" or "version") return "配置字段";
        if (c.StartsWith("Set:") && c.EndsWith(".Tag") && v == "Playing") return "播放高亮内部标记";
        if (c.StartsWith("Var:") && Regex.IsMatch(v, @"^\{\}\{\}(?:Downloads|temp)(?:\{\})*$")) return "工作目录";
        if (f.StartsWith("SongPacks/"))
        {
            if (f is "SongPacks/DrivePage.cs" or "SongPacks/PackPvIndex.cs" && c.EndsWith(".GetAttributeValue")
                && v is "href" or "get" or "method" or "action" or "type" or "name" or "value") return "网页属性或表单方法";
            if (f == "SongPacks/RepairAssets.cs" && c == "Var:prefix" && v == "SPR_SEL_PV") return "资源标识";
            if (f == "SongPacks/LocalSongPack.cs" && c == "Call:Value" && v is "author" or "name" or "version") return "本地包元数据字段";
            if (f == "SongPacks/DrivePage.cs" && c == "Declare" && v is "confirm" or "uuid" or "at") return "下载确认表单字段";
            if (f == "SongPacks/PackLinkMatcher.cs" && c == "Set:key" && v == "PACK") return "关联匹配键";
            if (f == "SongPacks/PackLinkEvidence.cs" && m == "AuthorNames" && c.EndsWith(".Split") && v == "and") return "署名分隔符";
            if (f == "SongPacks/PackLinkEvidence.cs" && m == "Credits" && c == "Declare" && v == "TEAM") return "工作室署名匹配后缀";
            if (f == "SongPacks/PackPvIndex.cs" && c == "Call:row.Elements" && v == "td") return "网页表格元素";
            if (f == "SongPacks/TrackSheetClient.cs" && m == "ReadAsync" && c == "Var:query" &&
                v == "/gviz/tq?tqx=out:csv&headers=0&range=A1:L1001") return "公开曲目表查询路径";
            if (f == "SongPacks/RepairAssets.cs" && c == "New:Asset" && v is "main" or "art" or "video" or "chart:{}:{}:{}" or "voice:{}") return "修复记录关联键";
            if (f == "SongPacks/RepairJournal.cs" && c == "Call:FormattableString.Invariant" && v == "F {}|{}|{}|{}") return "恢复清单指纹记录格式";
            if (f == "SongPacks/SongPackInstaller.cs" && m == "WritePackMetadata" && v is "Custom Song" or "Song") return "元数据原始分类";
            if (f == "SongPacks/SongPackLibrary.cs" && v == "local:") return "本地曲包标识前缀";
        }
        if (f.StartsWith("UI/SongPackWindow.") && ((c == "Call:Navigate" && v == "local:") || c == "New:PackOption" && v is "back" or "custom")) return "导航和内部返回值";
        return null;
    }
}
