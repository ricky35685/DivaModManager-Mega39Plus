using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Web;
using HtmlAgilityPack;

namespace DivaModManager.SongPacks
{
    internal sealed record DriveEntry(DriveLink Link, string Name, string Modified)
    {
        public string ModifiedLabel
        {
            get
            {
                if (DateOnly.TryParseExact(Modified, "MMM d, yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
                    return date.ToString("yyyy年M月d日", CultureInfo.InvariantCulture);
                // Google omits the year on some folder views. Do not infer it.
                if (DateOnly.TryParseExact(Modified + ", 2000", "MMM d, yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out date))
                    return date.ToString("M月d日", CultureInfo.InvariantCulture);
                return Modified;
            }
        }
    }
    internal sealed record DriveConfirmation(Uri Address, string FileDescription);

    // Only static markup in Google's public folder view and download confirmation
    // is read. No scripts, embedded resources or third-party links are loaded.
    internal static class DrivePage
    {
        internal const string NoAccess = "Google Drive 要求登录或未开放下载权限。请核对分享设置，或使用浏览器打开。";
        internal const string Quota = "Google Drive 下载配额已用尽或访问过于频繁。请稍后再试或选择其他来源。";

        private static HtmlNode Parse(string html)
        {
            var document = new HtmlDocument { OptionMaxNestedChildNodes = 128 };
            document.LoadHtml(html);
            return document.DocumentNode;
        }

        private static string Text(HtmlNode node)
        {
            var text = WebUtility.HtmlDecode(node?.InnerText ?? String.Empty).Trim();
            return text.Length > 350 ? text[..350] + "…" : text;
        }

        internal static string Failure(string html)
        {
            bool Contains(string part) => html.Contains(part, StringComparison.OrdinalIgnoreCase);
            if (Contains("quota exceeded") || Contains("downloadQuotaExceeded") ||
                Contains("too many users") || Contains("too many requests") ||
                Contains("下载配额") || Contains("下载次数") || Contains("太多用户") || Contains("下載配額"))
                return Quota;
            if (Contains("accounts.google.com/ServiceLogin") || Contains("request access") ||
                Contains("you need access") || Contains("access denied") || Contains("需要访问权限") ||
                Contains("需要取得存取權") || Contains("id=\"identifierId\""))
                return NoAccess;
            if (Contains("infected with a virus") || Contains("malicious file") || Contains("违反") ||
                Contains("violat") && Contains("terms of service"))
                return "Google Drive 已阻止下载此文件。请核对来源。";
            return null;
        }

        internal static IReadOnlyList<DriveEntry> ReadFolder(string html)
        {
            var root = Parse(html);
            var entries = new List<DriveEntry>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var anchor in root.Descendants("a"))
            {
                var title = anchor.Descendants().FirstOrDefault(node => node.HasClass("flip-entry-title"));
                if (title == null)
                    continue;
                var name = Text(title);
                var link = DriveLink.Parse(WebUtility.HtmlDecode(anchor.GetAttributeValue("href", "")));
                if (link == null || String.IsNullOrWhiteSpace(name) ||
                    !link.IsFolder && (!IsArchive(name) || DriveLink.LooksPartial(name)) || !ids.Add(link.Id))
                    continue;
                var row = anchor.Ancestors().FirstOrDefault(node => node.HasClass("flip-entry"));
                var date = row?.Descendants().FirstOrDefault(node => node.HasClass("flip-entry-last-modified"));
                entries.Add(new DriveEntry(link, name, Text(date)));
            }
            if (entries.Count == 0 && Failure(html) is string reason)
                throw new InvalidDataException(reason);
            return entries;
        }

        private static bool IsArchive(string name) =>
            name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase);

        internal static DriveConfirmation ReadConfirmation(DriveLink file, string html)
        {
            if (Failure(html) is string reason)
                throw new InvalidDataException(reason);
            var root = Parse(html);
            var form = root.Descendants("form").FirstOrDefault(node => node.Id == "download-form");
            var action = form?.GetAttributeValue("action", "") ??
                root.Descendants("a").FirstOrDefault(node => node.Id == "uc-download-link")?.GetAttributeValue("href", "");
            if (String.IsNullOrEmpty(action) || !Uri.TryCreate(file.RequestUri, WebUtility.HtmlDecode(action), out var url) ||
                !IsConfirmationEndpoint(url) || (form != null && !String.Equals(form.GetAttributeValue("method", "get"),
                    "get", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Google Drive 未返回曲包文件。请检查分享权限、链接或下载配额。");

            var query = HttpUtility.ParseQueryString(url.Query);
            if (form != null)
            {
                foreach (var input in form.Descendants("input").Where(input =>
                    input.GetAttributeValue("type", "").Equals("hidden", StringComparison.OrdinalIgnoreCase)))
                {
                    var name = input.GetAttributeValue("name", "");
                    if (name is "id" or "export" or "confirm" or "uuid" or "at" or "resourcekey")
                        query.Add(name, WebUtility.HtmlDecode(input.GetAttributeValue("value", "")));
                }
            }
            if (query["id"] != file.Id || query["export"] != "download" ||
                String.IsNullOrWhiteSpace(query["confirm"]) || query["confirm"].Length > 512 ||
                query["resourcekey"] != null && file.ResourceKey != query["resourcekey"])
                throw new InvalidDataException("Google Drive 确认页与选中的文件不一致，已停止下载。");

            var address = file.RequestUri.AbsoluteUri;
            foreach (var key in new[] { "confirm", "uuid", "at" })
                if (query[key] is string value && value.Length <= 2048)
                    address += "&" + key + "=" + Uri.EscapeDataString(value);
            var description = root.Descendants().FirstOrDefault(node => node.HasClass("uc-name-size"));
            return new DriveConfirmation(new Uri(address), Text(description));
        }

        private static bool IsConfirmationEndpoint(Uri url) =>
            url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0 &&
            (url.IdnHost == "drive.usercontent.google.com" && url.AbsolutePath is "/download" or "/uc" ||
             url.IdnHost is "drive.google.com" or "docs.google.com" && url.AbsolutePath == "/uc");
    }
}
