using System;
using System.Globalization;
using System.IO;

namespace DivaModManager
{
    public static class StringConverters
    {
        private static readonly string[] SizeUnits = { "字节", "KB", "MB", "GB", "TB", "PB", "EB" };

        public static string FormatFileName(string filename) => Path.GetFileName(filename);

        // Download labels are also cached. Keep decimal units and stable decimal points across locales.
        public static string FormatSize(long bytes)
        {
            if (bytes < 0)
                return "大小未知";
            if (bytes < 1000)
                return $"{bytes} 字节";

            int unit = 0;
            decimal amount = bytes;
            while (amount >= 1000 && unit < SizeUnits.Length - 1)
            {
                amount /= 1000;
                unit++;
            }
            amount = Decimal.Round(amount, 1, MidpointRounding.AwayFromZero);
            if (amount == 1000 && unit < SizeUnits.Length - 1)
            {
                amount = 1;
                unit++;
            }
            return amount.ToString("F1", CultureInfo.InvariantCulture) + " " + SizeUnits[unit];
        }

        public static string FormatNumber(int number) => FormatNumber((long)number);

        public static string FormatNumber(long number)
        {
            if (number < 0)
                return "未知";
            if (number < 10_000)
                return number.ToString(CultureInfo.InvariantCulture);

            var (scale, suffix) = number switch
            {
                >= 1_000_000_000_000 => (1_000_000_000_000m, "万亿"),
                >= 100_000_000 => (100_000_000m, "亿"),
                _ => (10_000m, "万")
            };
            var compact = Decimal.Truncate(number / scale * 10) / 10;
            return compact.ToString("0.#", CultureInfo.InvariantCulture) + suffix;
        }

        public static string FormatTimeSpan(TimeSpan duration) => duration.TotalDays switch
        {
            >= 365 => $"{duration.Days / 365} 年",
            >= 30 => $"{duration.Days / 30} 个月",
            >= 7 => $"{duration.Days / 7} 周",
            >= 1 => $"{duration.Days} 天",
            _ when duration.Hours > 0 => $"{duration.Hours} 小时",
            _ when duration.Minutes > 0 => $"{duration.Minutes} 分钟",
            _ => "不足 1 分钟"
        };

        public static string FormatTimeAgo(TimeSpan elapsed) =>
            elapsed < TimeSpan.FromMinutes(1) ? "刚刚" : FormatTimeSpan(elapsed) + "前";

        // Historical mod.json values have English singularization rules. Display names use ModDisplay.
        public static string FormatSingular(string rootCat, string cat)
        {
            if (String.IsNullOrWhiteSpace(cat))
                cat = rootCat;
            if (String.IsNullOrWhiteSpace(cat))
                return String.Empty;
            if (String.IsNullOrWhiteSpace(rootCat))
                return cat.EndsWith("es", StringComparison.Ordinal) ? cat[..^2] : cat.TrimEnd('s');

            rootCat = rootCat.Replace("User Interface", "UI");
            if (cat == "Skin Packs")
                return cat[..^1];

            var root = rootCat.EndsWith("es", StringComparison.Ordinal)
                ? rootCat[..^2] : rootCat.EndsWith('s') ? rootCat[..^1] : rootCat;
            return cat == rootCat ? root : $"{cat} {root}";
        }
    }
}
