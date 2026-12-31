using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace DivaModManager
{
    /// <summary>Chinese presentation only. The API, mod.json and classifier keep their original values.</summary>
    public static class ModDisplay
    {
        private static readonly FrozenDictionary<string, string> Categories = BuildCategories();

        private static FrozenDictionary<string, string> BuildCategories()
        {
            var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void Add(string name, string label, string parent = null)
            {
                labels[name] = label;
                // Some old mod.json records combined parent/child labels or removed English suffixes.
                labels[StringConverters.FormatSingular(null, name)] = label;
                labels[StringConverters.FormatSingular(name, name)] = label;
                if (parent != null)
                    labels[StringConverters.FormatSingular(parent, name)] = $"{labels[parent]} · {label}";
            }

            Add("All", "全部");
            Add("Any", "全部");
            Add("None", "无");
            Add("- - -", "无子分类");
            Add("Unknown", "未分类");
            Add("Mods", "模组");
            Add("WiPs", "制作中");
            Add("Sounds", "音频");

            // GameBanana game 16522, Diva Mod Archive and local classification labels.
            Add("Songs", "歌曲");
            Add("Custom Songs", "自定义歌曲");
            Add("Additional Difficulties", "追加难度", "Custom Songs");
            Add("Additional Difficulty", "追加难度");
            Add("3D Music Videos", "3D 音乐视频", "Custom Songs");
            Add("Edit Ports", "编辑模式移植", "Custom Songs");
            Add("Customization", "自定义外观");
            Add("Reskins", "换肤", "Customization");
            Add("Accessories", "配饰", "Customization");
            Add("Accessory", "配饰");
            Add("Modules", "服装", "Customization");
            Add("Module", "服装");
            Add("Skin Packs", "皮肤包");
            Add("Restorations & Fixes", "还原与修复");
            Add("Sound Replacement", "音频替换");
            Add("Translations", "翻译");
            Add("Patches", "补丁");
            Add("Covers", "翻唱");
            Add("User Interface", "游戏界面");
            Add("UI", "游戏界面");
            Add("Background Music", "背景音乐");
            Add("Effects", "特效");
            Add("Sound Effects", "音效");
            Add("Stages", "舞台");
            Add("Textures", "材质");
            Add("Costumes", "服装");
            Add("Maps", "地图");
            Add("Tools", "工具");
            Add("Models", "模型");
            Add("Animations", "动画");
            Add("SEGA Jingle", "SEGA 开场音效");
            Add("Plugins", "插件");
            Add("Other", "其他");
            Add("Other/Misc", "其他");
            Add("Misc", "其他");
            return labels.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        }

        public static string Category(string value)
        {
            if (String.IsNullOrWhiteSpace(value))
                return "未分类";
            return Categories.TryGetValue(value.Trim(), out var display) ? display : value;
        }

        internal static string PlainText(string text)
        {
            try
            {
                return SongPacks.PackSource.PlainText(text?.Replace("<li>", "• ", StringComparison.OrdinalIgnoreCase),
                    Int32.MaxValue);
            }
            catch (RegexMatchTimeoutException)
            {
                return "无法显示这段说明，请查看作者发布页。";
            }
        }

        // Keep the same wall-clock value and DateTimeKind as existing mod.json timestamps.
        internal static DateTime? UnixDate(long? seconds) => seconds is >= -62135596800 and <= 253402300799
            ? DateTime.SpecifyKind(DateTimeOffset.FromUnixTimeSeconds(seconds.Value).UtcDateTime, DateTimeKind.Unspecified)
            : null;

        internal static string RelativeDate(DateTime date, string action, bool includeAction = true)
        {
            if (date <= DateTime.UnixEpoch)
                return action + "时间未知";
            var utc = date.Kind == DateTimeKind.Local ? date.ToUniversalTime() : date;
            return StringConverters.FormatTimeAgo(DateTime.UtcNow - utc) + (includeAction ? action : "");
        }

        internal static string Category(string root, string subcategory)
        {
            if (String.IsNullOrWhiteSpace(root))
                return Category(subcategory);

            var parent = Category(root);
            var child = Category(subcategory);
            return String.IsNullOrWhiteSpace(subcategory) || parent == child
                ? parent : $"{parent} · {child}";
        }

        public static string Label(Enum value) => value switch
        {
            GameFilter.MMP => "MEGA39+",
            FeedFilter.Featured => "精选",
            FeedFilter.Recent or DMAFeedSort.Latest => "最近更新",
            FeedFilter.Popular or DMAFeedSort.Downloads => "下载最多",
            FeedFilter.None => "默认排序",
            DMAFeedSort.Likes => "点赞最多",
            DMAFeedFilter.None => "全部",
            TypeFilter or DMAFeedFilter => Category(value.ToString()),
            ModClassificationConfidence.High => "高",
            ModClassificationConfidence.Medium => "中",
            ModClassificationConfidence.Low => "低",
            ModClassificationConfidence.None => "未判定",
            _ => "未知"
        };

        internal static string ChangeCategory(string value) => value?.Trim().ToLowerInvariant() switch
        {
            "bugfix" or "bug fix" or "fix" => "修复",
            "overhaul" => "全面改版",
            "addition" => "新增",
            "feature" => "新功能",
            "tweak" => "微调",
            "improvement" => "改进",
            "optimization" => "优化",
            "adjustment" => "调整",
            "suggestion" => "建议",
            "ammendment" or "amendment" => "修订",
            "removal" => "移除",
            "refactor" => "重构",
            "update" => "更新",
            "other" or "misc" or "" or null => "其他",
            _ => value
        };

        internal static string Variant(string value) => (value ?? "")
            .Replace("Legacy", "传统谱面")
            .Replace("New Classics", "新经典谱面")
            .Replace("Console", "主机")
            .Replace("Arcade", "街机")
            .Replace("Mixed", "混合")
            .Replace(" chart", " 谱面")
            .Replace(", ", "、")
            .Replace(" (", "（")
            .Replace(")", "）");

        internal static string Evidence(string value)
        {
            const string definitions = " New Classics song definition";
            if (String.IsNullOrWhiteSpace(value))
                return "";

            int split = value.IndexOf(definitions, StringComparison.Ordinal);
            if (split > 0 && Int32.TryParse(value.AsSpan(0, split), out var count))
                return $"{count} 条新经典歌曲定义";

            int colon = value.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0)
            {
                string detail = value[(colon + 2)..];
                return value[..colon] switch
                {
                    "Invalid configured DLL path" => $"插件路径无效：{detail}",
                    "configured plugin DLL" or "configured plugin DLLs" => $"配置中已声明插件：{detail}",
                    "chart format" => $"谱面格式：{Variant(detail)}",
                    "File scan failed" => "无法扫描文件，请检查目录权限",
                    "config.toml parse warning" => "无法解析 config.toml，请检查配置语法",
                    "config.toml read warning" => "无法读取 config.toml",
                    "nc_db.toml parse warning" => "无法解析 nc_db.toml，请检查歌曲定义",
                    "nc_db.toml read warning" => "无法读取 nc_db.toml",
                    "meta.json parse warning" => "无法读取或解析 meta.json",
                    "DSC header read warning" => "无法读取 DSC 谱面文件头",
                    _ => value
                };
            }

            return value switch
            {
                "Mod folder is unavailable" => "模组目录不可用",
                "No reliable structural signature found" => "未找到可靠的文件结构特征",
                "DSC chart scripts" => "DSC 谱面脚本",
                "song audio" => "歌曲音频",
                "PV movie assets" => "PV 视频资源",
                "module database tables" => "服装数据表",
                "customization item database" => "配饰数据表",
                "meta.json module tag" => "meta.json 中的服装标签",
                "menu UI assets" => "菜单界面资源",
                "BGM replacement audio" => "背景音乐替换文件",
                "song audio without a PV database or chart" => "仅提供歌曲音频，缺少 PV 数据库和谱面",
                "localized text or subtitle assets" => "本地化文本或字幕资源",
                "game asset overrides without a reliable category signature" => "替换了游戏资源，无法确定具体分类",
                "nc_db.toml has no valid positive song IDs" => "nc_db.toml 中没有有效的正整数歌曲编号",
                _ => value
            };
        }
    }
}
