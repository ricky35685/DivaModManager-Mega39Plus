using System.Text.RegularExpressions;
namespace ZhAudit;

internal sealed record Outcome(string Level, string Rule, string Remain = "");
internal static class Rules
{
    private static Regex Common(string pattern) => new(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Han = Common(@"[\p{IsCJKUnifiedIdeographs}\p{IsCJKUnifiedIdeographsExtensionA}]");
    private static readonly Regex Alphabet = Common(@"[A-Za-z]");
    private static readonly Regex OtherLanguages = Common(@"[ぁ-ヿ가-힣Ａ-Ｚａ-ｚа-яА-Я]|下載|檔案|儲存|編輯|驗證|資訊|錯誤|選項|設定|開啟|關閉|預覽|試聽|連結|檢查");
    private static bool ForeignFormat(string value)
    {
        string rest = CommonFormats.Replace(value, " ");
        foreach (Match word in Regex.Matches(rest, @"[A-Za-z]{2,}"))
            if (!Regex.IsMatch(word.Value, @"^[yYMdDhHfFmMsStTzZkKg]+$")) return true;
        return false;
    }
    private static readonly Regex FormatMarks = Common(@"\{\}|\{\d+(?:,-?\d+)?(?::[^}]*)?\}|(?<!\w)#[0-9A-Fa-f]{6,8}\b|(?<![a-zA-Z0-9_])v[\d.]+(?![a-zA-Z0-9_])");
    private static readonly Regex Brands = Common(@"(?<![A-Za-z0-9_])(?:Project DIVA Mega Mix\+|Hatsune Miku(?: —|:)? Project DIVA Mega Mix\+|MEGA39(?:\+)?|MM\+|Diva Mod Archive|DivaModArchive|DivaModManager|DivaModLoader|Google Drive|Google Docs|GameBanana|GB|DMA|DMM|DML|Diva(?=\s*云盘)|New Classics|Eden Project(?: Team| - Core)?|Eden Core|Eden|EDEN|SEGA|F 2nd/X|Future Tone|ExPatch|Patch PV DB|MegaMixThumbnailManager|(?:MegaMix )?Thumbnail Manager|Steam|Discord|Ko-fi|Ko-Fi|GitHub|Windows|Microsoft|7-Zip|SharpCompress|NVorbis|\.NET|HTTP(?:S)?|DirectX|DivaMegaMix|DIVA|MEGA39|Ctrl|Alt|Shift|Enter|Esc|F[1-9]\d?|Tab|Home|End|Space|Del|Backspace)(?![a-zA-Z\d_])");
    private static readonly Regex CommonFormats = Common(@"(?<![a-zA-Z0-9_])(?:PVID|PV|ID|DLC|3D|2D|DLL|dll|ZIP|zip|7[zZ]|rar|RAR|TOML|JSON|D3D|CSS|HTML|Ogg|OGG|oga|ogg|Vorbis|WAV|wav|PCM|BC\dH?|HDR|PNG|png|BMP|bmp|JPG|jpg|JPEG|jpeg|gif|GIF|MP4|mp4|USM|usm|txt|TXT|bak|dsc|DSC|DB|FARC|farc|FArC|YCbCr|NUL|X64|x64|x86|UTF-?8|[KMGT]i?B|BGM|TCP|DNS|SSL|TLS)(?![a-zA-Z0-9_])");
    private static readonly Regex DataKeys = Common(@"(?<![A-Za-z\d_])(?:meta\.json|config\.toml|Config\.json|mod\.json|nc_db\.toml|mod_(?:nc_)?pv_db\.txt|mod_spr_db\.bin|DivaMegaMix\.exe|DivaModManager\.exe|7z\.dll|sabi\.(?:start_time|play_time)|song_file_name|script_file_name|song_name(?:_en)?|spr_sel_pv|SPR_SEL_PVTMB_|PV_LV_\d+_\d+|pv_|rom)(?![A-Za-z\d_])");
    private static readonly Regex ConfigurationFields = Common(@"(?<![A-Za-z\d_])(?:Mods|mods|enabled|include|priority|true|false|style|songs|length|id|level|difficulty)(?![A-Za-z\d_])");
    private static readonly Regex Uri = Common(@"(?i)^(?:https?|steam|game|dmm|file|pack)://|(?i)^www\.|^[?&](?:_[A-Za-z]|[A-Za-z]{2,}=)");
    private static readonly Regex Filename = Common(@"(?i)^[\w/.*{}\\? \-\[\]]*\.(?:config|log|txt|json|toml|bak|tmp|dll|bin|ini|exe|zip|7z|rar|farc|mp4|usm|dsc|wav|ogg|png|jpg|ico|jpeg|bmp|pdb|cpk|db|xml|dat|css|sln|cs|xaml|gz|tar|dll|part)$");
    private static readonly Regex DisplayContext = Common(@"(?i)(?:\.(?:Write(?:Line)?|Append(?:Text|Line)?|Report|Show|AddText|SetStatus(?:Message)?|Status|Failed|Succeeded|CreateEntryMessage)$)|(?:^New:.*(?:Exception|Box|Dialog|Window|Notification|Run|Paragraph|TextBlock|TextBox|Choice))|(?:^Set:(?:.*\.)?(?:Text|ToolTip|Title|Header|Filter|Content|Label|Message|Placeholder|Description|Details|Status|Option(?:Sub)?Text|Caption|Error|Reason|Warning|HeaderText|Hint|Action|VisibilityText|Suffix|Prefix))|(?:^Var:(?:title|label|warning|status|reason|error|prompt|defaultText|caption|message|detail|description|progressText|buttonText)$)|(?:^Call:(?:SetStatus|Status|Error|Message|Warn|Show|Report|Fail|Explain|Notify|BuildDetails|NewRow|AddMessage|AppendLine|Progress|Prompt|Confirm)$)");
    private static readonly Regex NonDisplay = Common(
        @"^Attribute:(?:JsonPropertyName|InternalsVisibleTo|GeneratedRegex)$|^Index:|^Compare:" +
        @"|^Call:(?:Path\.|Directory\.|Registry\.|Encoding\.|System\.Text\.Encoding\.|Regex\.(?:Match|IsMatch)$)" +
        @"|^New:(?:Uri|FileInfo|FileStream|ProcessStartInfo|Regex|ProductHeaderValue|LocalPackageResolver|DirectoryInfo)$" +
        @"|^Set:(?:Verb|Arguments|RequestUri|WorkingDirectory|HttpMethod|FileName|MachineName|AutoUpgradeEnabled)$" +
        @"|^Call:(?:.*\.)?(?:Compare|Contains|Equals|EqualsExtension|EqualsPath|StartsWith|EndsWith|IndexOf|LastIndexOf|" +
        @"ContainsKey|TryGetValue|TryGetProperty|GetProperty|Descendants|HasClass|FindResource|TryFindResource|TryCreate|" +
        @"GetHeader|ParseAdd|OpenSubKey|HasAnyField|GetProcessesByName|CreateEntry|GetManifestResourceStream|GetFiles|GetDirectories)$");
    private static readonly Regex StandardFormat = Common(@"^(?:[DdfFnNxX]\d{0,2}|[yYMdDhHfFmMsStTzZkKg年月日:/ .-]+)$");
    private static readonly Regex ApiValue = Common(@"^(?:_[a-zA-Z]\w*|[a-zA-Z_]\w*_[a-zA-Z]\w*|\.?[a-zA-Z0-9_]+(?:\.\w+)+|[a-zA-Z0-9_]+(?:/[a-zA-Z0-9_]+)*/?)$");
    private static readonly Regex EnglishTokens = Common(@"[a-zA-Z][A-Za-z0-9_-]*");
    private static readonly Regex LabelLike = Common(@"^(?:[A-Z][a-z]+|[A-Z]{2,}|[a-z]+)(?:[ ,-]+[a-zA-Z]+)*[.?!:]?$");
    private static readonly Regex ViewProperty = Common(@"(?i)(?:Display|Label|Text|Title|Content|DateAddedFormatted|Ago|Provider|Tooltip|Description|Summary|Header|Subtitle|Message|Caption|Hint|Badge|Tip|Warning|Name|Reason|Format.+|Level|Status|Legend|Option|Error|Size|Author|Count|Progress|Report|Visibility|Action)$");
    private static readonly Regex InlineTechnicals = Common(@"(?<![a-zA-Z0-9_])(?:[A-Za-z_\d.-]+\.(?:txt|ini|toml|dll|exe|json|bin|zip|rar|7z|farc|jpg|png|log|bak|ogg|wav|mp4|usm|dsc|tmp)|(?:Ctrl|Shift|Alt)\+(?:Ctrl\+|Shift\+|Alt\+)?[A-Z0-9]|0x(?:\{\}|[a-fA-F0-9]+)|rom/2d|v\{\}|2d|[PKMGT]i?B|zh-CN|spr_sel_pv<ID>\.farc)(?![a-zA-Z0-9_])");
    private static readonly Regex UiCompared = Common(@"\.(?:Header|Content|Text|ToolTip|SelectedItem|SelectedValue|Title)(?:\.ToString\(\))?\s*(?:[!=]=|\.Equals\()");
    private static readonly Regex ModelKeys = Common(@"\b(?:PrimaryCategory|DetectedCategories|CategoryName|PostType|FormatVariant|Confidence|cat|Evidence|FormatSearchText)$");

    private static bool UnmappedValueType(string expression)
    {
        var name = expression.Replace(".ToString", "").Split('.').Last();
        return Inspector.MemberTypes.TryGetValue(name, out var types) && types.All(type => type is "bool" or "Boolean" || Inspector.EnumTypes.Contains(type));
    }

    public static Outcome Classify(Site site)
    {
        var value = Site.Clean(site.Text);
        var owner = site.Owner;
        var file = site.Path;
        var ctx = site.Context;
        switch (site.Origin)
        {
            case "parse": return new("fail", "语法解析失败");
            case "format": return ForeignFormat(value) ? new("review", "格式串内含英文") : new("skip", "插值数字或时间格式");
            case "fallback": return new("review", "提示和自动化文本可能仍显示原始键");
            case "loadout-source": return new("skip", "加载方案编辑入口已登记");
            case "loadout-edit":
                if (Regex.IsMatch(value, @"^name(?:\s*\?\?.*)?$") && Inspector.Sites.Any(x => x.Origin == "loadout-source" && x.Text != "null" && !x.Text.Contains("LoadoutTitle(")))
                    return new("review", "重命名输入框可能显示默认方案的旧键");
                return new("skip", "加载方案已通过显示转换");
            case "system": return new("review", "系统消息框按钮依赖系统语言");
            case "enum":
                return site.Resolved == "ModDisplay.Label"
                    ? new("skip", "列表选项已逐个调用 ModDisplay.Label")
                    : new("review", "枚举需核对显示转换");
            case "items":
                if (Regex.Matches(site.Resolved, @"\b\w+\b").Any(m => m.Value == "bool" || Inspector.EnumTypes.Contains(m.Value)))
                    return new("review", "列表直接绑定枚举或布尔值");
                return new("skip", "动态列表源已登记");
            case "direct": return new("review", "控件直接显示枚举、布尔值或系统异常");
            case "model":
                if (file == "UI/PackLinkWindow.xaml.cs" && value == "Match.Evidence" && site.Resolved == "PackLinkSuggestion" ||
                    site.Resolved is "ModDisplay.Label" or "ModDisplay.Variant" or "ModDisplay.Category" or "ModDisplay.Evidence"
                        or "count" || ctx is "Call:String.IsNullOrWhiteSpace" or "Call:String.IsNullOrEmpty")
                    return new("skip", "存储值、分类判据映射或条件");
                return new("review", "视图直接使用源分类或枚举");
            case "dynamic":
            case "stringify":
                if (file == "SongArtworkService.cs" && value == "texture.Format") return new("skip", "纹理格式原始技术名");
                if (site.Resolved.StartsWith("exception:")) return new("review", "可能直接格式化系统异常");
                if (file == "ModDisplay.cs" && owner == "Label" && ctx == "Call:Category" && value == "value.ToString")
                    return new("skip", "枚举原始名称交由分类映射");
                if ((site.Resolved.StartsWith("enum:") || site.Resolved == "bool" || site.Resolved == "" && UnmappedValueType(value))
                    && (DisplayContext.IsMatch(ctx) || file.StartsWith("UI/") || Inspector.Bindings.Contains(owner) || ViewProperty.IsMatch(owner)))
                    return new("review", "可能直接格式化枚举或布尔值");
                return new("skip", "动态表达式已登记");
            case "culture": return new("review", "系统日期格式");
            case "binding":
                if (ctx is "DataTrigger.Binding" or "Condition.Binding" or "MultiDataTrigger.Binding" or "DataGridCheckBoxColumn.Binding" || ctx.EndsWith(".SelectedValue")) return new("skip", "非文本触发器、勾选或选择值");
                if (UnmappedValueType(value) && site.Resolved != "converter") return new("review", "绑定可能直接显示枚举或布尔值");
                if (ModelKeys.IsMatch(value) && !(value == "Evidence" && file == "UI/PackLinkWindow.xaml")) return new("review", "绑定可能直接显示分类");
                return new("skip", "绑定路径已登记");
            case "exception":
                if (file == "Logger.cs" && site.Resolved.Contains("string Message)")) return new("skip", "日志记录字段");
                if (file == "UserErrorMessage.cs" && (owner == "From" && ctx == "Var:message"
                    || owner == "NetworkMessage" && ctx is "Call:IsChineseUserMessage" or "Call:error.Message.Trim"))
                    return new("skip", "经过中文异常筛选");
                if (site.Resolved is "SongEditResult" or "SongArtworkPreview" or "BatchResult"
                    || ctx.EndsWith(".Contains") || ctx.EndsWith(".StartsWith") || ctx is "Call:Regex.IsMatch" or "Call:Regex.Match")
                    return new("skip", "异常条件或本地结果模型");
                if (file == "ModClassifier.cs" && Inspector.Sites.Any(s => s.Path == file && s.Line == site.Line && Contracts.Reason(s) == "分类判据已有中文映射"))
                    return new("skip", "分类判据的外部异常已有映射");
                return new("review", "潜在系统异常透传");
        }
        if (OtherLanguages.IsMatch(value) && (site.Origin == "xaml" || DisplayContext.IsMatch(ctx)))
            return new("review", "可能未转换为简体中文");
        foreach (Match custom in Regex.Matches(value, @"\{\d+(?:,-?\d+)?:([^}]+)\}"))
            if (ForeignFormat(custom.Groups[1].Value)) return new("review", "格式串内含英文");
        if (!Alphabet.IsMatch(value)) return new("skip", "无拉丁字母");
        if (site.Origin == "cs" && UiCompared.IsMatch(site.Code) && !Han.IsMatch(value) && !Uri.IsMatch(value)) return new("review", "按既有英文界面文本分支");
        if (Contracts.Reason(site) is string reason) return new("skip", reason);
        if (site.Origin == "xaml" && Regex.IsMatch(value, @"^M[\d .\-MLZCQAHV,]+Z$")) return new("skip", "矢量图形");
        if (site.Origin == "cs" && NonDisplay.IsMatch(ctx)) return new("skip", "协议、比较、元数据键或文件操作");
        if (site.Origin == "cs" && ctx.StartsWith("Call:") && ctx.EndsWith(".ToString") && StandardFormat.IsMatch(value))
            return new("skip", "数字或时间格式");
        if (site.Origin == "cs" && ApiValue.IsMatch(value) && ctx is "Call:GetTomlString" or "Call:SetPvValue"
            or "Call:GetFirstValue" or "Call:HasPathPrefix" or "Call:IsStockPvReference" or "Call:SongCatalogService.IsGameStockMediaReference")
            return new("skip", "数据库字段或标准目录");
        if (!value.Contains(' ') && (Uri.IsMatch(value) || Filename.IsMatch(value))) return new("skip", "网址或文件路径");
        if (Regex.IsMatch(value, @"^[A-Za-z]:\\[^:]+\\[^\\]+$") && ctx is "Var:DefaultGamePath" or "Var:defaultPath") return new("skip", "默认程序路径");
        var display = site.Origin == "xaml" || DisplayContext.IsMatch(ctx) || ctx is "Attribute:Display" or "Attribute:Description" or "Attribute:DisplayName" ||
            ctx is "New:BatchResult" or "Call:BatchResult.Done" or "Call:BatchResult.Fail" or "Call:BatchResult.Skip" or "Call:BatchResult.Review" ||
            ctx is "Call:TransferFailure" or "Call:PackDownloadClient.TransferFailure" ||
            file == "UI/MainWindow.Mods.cs" && ctx == "Return" ||
            file.StartsWith("UI/") && ctx is "Call:Field" or "Call:Show" or "Call:Alert" ||
            ctx is "Call:para.Inlines.Add" or "Set:desiredName" or "New:ObservableCollection<String>" or "Call:song.Add" or "Call:track.Add" ||
            ctx.StartsWith("Call:new string[]") || ctx.EndsWith(".Inlines.Add") || ctx.EndsWith(".AppendText") ||
            ctx == "Declare" && Inspector.Bindings.Contains(owner) ||
            (ctx == "Return" || ctx == "Arrow" || ctx.StartsWith("Var:")) && (Inspector.Bindings.Contains(owner) || ViewProperty.IsMatch(owner));
        if (display && !ctx.EndsWith(".InputGestureText") && !ctx.EndsWith(".AcceleratorKey") && value is "Home" or "End" or "Space" or "Tab" or "Enter" or "Backspace" or "Del")
            return new("fail", "正文中出现未翻译的键名或导航标签", value);
        string rest = Regex.Replace(value, @"\*\.[\w*]{1,7}(?=[ ;|)]|$)", " ");
        rest = Regex.Replace(rest, @"(?:https?|steam|game|pack)://[^\s，。；]+", " ");
        rest = Regex.Replace(rest, @"\bGoogle(?=\s*云端硬盘)|(?<![A-Za-z])SHA-?(?:1|256|384|512)|\.DivaModManager-Backups(?:[\\/]\w+)*", " ");
        rest = FormatMarks.Replace(InlineTechnicals.Replace(rest, " "), " ");
        if (!Alphabet.IsMatch(rest)) return new("skip", "格式、颜色或版本号");
        rest = Brands.Replace(rest, " ");
        rest = CommonFormats.Replace(rest, " ");
        rest = DataKeys.Replace(rest, " ");
        if (Han.IsMatch(value) && site.Origin == "cs") rest = ConfigurationFields.Replace(rest, " ");
        if (!Alphabet.IsMatch(rest)) return new("skip", "产品名、单位或技术标识");
        var left = string.Join(' ', EnglishTokens.Matches(rest).Select(m => m.Value));
        if (!display && !value.Contains(' ') && Regex.IsMatch(value, @"^\.[a-zA-Z0-9]{1,8}$"))
            return new("skip", "文件扩展名");
        if (file == "ModClassifier.cs") return new("review", "分类判据需在显示层映射", left);
        if (Han.IsMatch(value) && (ctx is "Call:Add" or "Call:AddUnique" || ctx.Contains("Report"))) display = true;
        if (display) return new("fail", Han.IsMatch(value) ? "显示文案中夹有英文" : "可见英文", left);
        if (!Han.IsMatch(value) && (Regex.IsMatch(left, @"\b[A-Za-z]{2,}\s+[A-Za-z]{2,}\b") || LabelLike.IsMatch(value) && value.Length > 2 && char.IsUpper(value[0])))
            return new("review", "英文文本流向待核对", left);
        return new("review", "可能的动态值", left);
    }
}
