using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.SongPacks;

namespace DivaModManager.Batch
{
    // Resolve public metadata only. The caller must still check the actual
    // download name, inspect the staged package and verify the installed target.
    internal sealed record BatchPackSource(PackSource Source, PackDownloadLink Link, string Reason)
    {
        private const string Ambiguous = "有多个文件或版本，无法确定唯一的完整包，请手动选择。";
        private const string Inconsistent = "下载来源的文件信息不一致，请核对原发布页。";
        private const string Partial = "文件疑似补丁、分卷、旧版或下载说明，请手动核对完整包。";
        private static readonly Regex PartialName = new(
            @"(?:^|[^a-z])(?:updates?|upgrade|fix(?:es)?|patch(?:er)?|part[ ._-]*\d+|split|add[ _-]?on|" +
            @"optional|only|read[ _-]?me|placeholder|instructions?|install[ _-]?guide|changelog|outdated|" +
            @"(?:old|previous)[ _-]?(?:version|release)s?)(?:$|[^a-z])|" +
            @"\d[ _.-]*(?:to|->|=>|→|至|到)[ _.-]*v?\d|hot[ _-]?fix|" +
            @"增量|升级包|修复包|修正|补丁|分卷|分割|仅含|旧版|舊版|差分|パッチ|アップデート|追加分",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        private static readonly Regex Edition = new(
            @"(?:^|[^a-z])(?:lite|vocaloid[ _-]*only|(?:no|without)[ _-]*(?:pv|video|movie)s?)(?:$|[^a-z])|" +
            @"精简版|精簡版|无[ _-]*PV|無[ _-]*PV",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        private static readonly Regex VersionHint = new(
            @"(?:^|[^\p{L}\p{Nd}])(?:v(?:er(?:sion)?)?[\s._-]*(?<v>\d{1,6}(?:[._]\d{1,6}){0,3})|" +
            @"(?<v>\d{1,6}(?:\.\d{1,6}){1,3}))(?![\p{L}\p{Nd}]|\.\d|\s*(?:[KMGT]i?B|Bytes?)\b)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

        internal static bool EligibleFile(string name)
        {
            if (!RepairSources.IsRepairArchive(name))
                return false;
            string normalized;
            try { normalized = DecodeName(name); }
            catch (ArgumentException) { return false; }
            if (!RepairSources.IsRepairArchive(normalized) || normalized != normalized.Trim() ||
                normalized.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                normalized.Any(c => Char.GetUnicodeCategory(c) == UnicodeCategory.Format))
                return false;
            var stem = Path.GetFileNameWithoutExtension(normalized).Trim();
            // PackArchive uses the provider as the display name when Drive
            // did not supply a filename. Such a name cannot confirm a full file.
            var key = Key(stem);
            return stem.Any(Char.IsLetterOrDigit) && key is not ("GOOGLEDRIVE" or "GAMEBANANA" or "DIVA云盘") &&
                !key.StartsWith("DOWNLOADFROM", StringComparison.Ordinal) &&
                !PartialName.IsMatch(stem) && !Edition.IsMatch(stem) && VersionHint.Matches(stem).Count <= 1;
        }

        internal static bool EligibleFile(string name, string version) =>
            EligibleFile(name) && MatchesVersion(DecodeName(name), version);

        // A Drive confirmation usually shows "filename.zip (size)". A grant
        // applies to that file, not to whatever a later redirect might name.
        internal static string FileFromWarning(string text)
        {
            var display = text?.Trim();
            var size = display?.LastIndexOf('(') ?? -1;
            return size > 0 && display.EndsWith(')') ? display[..size].TrimEnd() : display;
        }

        private static string DecodeName(string name) =>
            WebUtility.HtmlDecode(Uri.UnescapeDataString(name)).Normalize(NormalizationForm.FormKC);

        private static string Key(string name) => new(name.Where(c => !Char.IsWhiteSpace(c) &&
            c is not ('-' or '_')).Select(Char.ToUpperInvariant).ToArray());

        internal bool MatchesDownload(string fileName, string version) =>
            Link != null && Source != null && EligibleFile(fileName, version) &&
            (Source.FileName == null || Key(DecodeName(Source.FileName)) == Key(DecodeName(fileName)));

        private static BatchPackSource Review(string reason) => new(null, null, reason);

        internal static async Task<BatchPackSource> ResolveAsync(SongPackRow row, PackDownloadClient client,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (row?.Local == null || !PackPage.IsRemote(row.Id) || row.Release?.Id != row.Id ||
                row.Unavailable || row.Preference.Ignored || row.Local.PageId != 0 && !row.MatchesPage(row.Local.PageId) ||
                !String.IsNullOrWhiteSpace(row.Preference.LinkedFolder) &&
                !String.Equals(row.Preference.LinkedFolder, row.Local.Folder, StringComparison.OrdinalIgnoreCase))
                return Review("未找到与这个目录唯一关联的可用发布页，请核对关联。");
            var page = row.Release;
            if (DriveLink.LooksPartial(page.Title) || DriveLink.LooksPartial(row.Local.Name) ||
                DriveLink.LooksPartial(row.Local.Folder))
                return Review("当前发布页或安装目录疑似补丁，请核对基础曲包。");
            if (row.Receipt?.Revision.Updated > page.Updated ||
                SongPackRow.CompareVersions(row.Local.Version, page.Version) > 0 ||
                SongPackRow.CompareVersions(row.VersionText, page.Version) > 0)
                return Review("发布页版本早于本地记录，请核对是否要降级。");

            // A saved link can supply a missing share key for a published
            // item. It cannot prove that an unrelated link is still current.
            var saved = DriveLink.Parse(row.Preference.CustomUrl);
            var candidates = new List<BatchPackSource>();
            var excluded = new HashSet<string>(StringComparer.Ordinal);
            string reason = null;
            foreach (var source in page.Sources)
            {
                token.ThrowIfCancellationRequested();
                if (!source.OnSite && !source.IsDrive)
                    continue;
                var link = PackDownloadLink.From(source, page);
                // DMA may supply a display name for a Drive folder. Only the
                // selected child is an archive with its own size and name.
                var folder = link?.Drive?.IsFolder == true;
                var name = folder ? null : source.FileName ?? link?.FileName;
                var label = source.DisplayLabel.Split("  ·  ")[0];
                if (name == null && link?.Drive is { IsFolder: false } && RepairSources.IsRepairArchive(label))
                    name = label;
                var key = (link?.Drive ?? DriveLink.Parse(source.Url))?.Id ?? source.Url;
                if (link != null && (folder || source.Size is not < 4096) &&
                    (Edition.IsMatch(source.DisplayLabel) || source.FileName != null && Edition.IsMatch(source.FileName)))
                    return Review("发布页列有不同内容的版本，请手动核对所需版本。");
                if (!folder && source.Size > PackArchive.MaximumBytes)
                    return Review("压缩包超过下载上限，请手动检查来源。");
                if (link == null && source.OnSite && !source.IsSmallFile &&
                    !DriveLink.LooksPartial(source.Label) && EligibleFile(name ?? label))
                    return Review(Inconsistent);
                var invalidName = folder
                    ? source.FileName != null && (DriveLink.LooksPartial(source.FileName) || PartialName.IsMatch(source.FileName))
                    : name != null ? !EligibleFile(name) : LooksLikeOtherFile(label);
                if (link == null || invalidName || PartialName.IsMatch(source.DisplayLabel) ||
                    !folder && (source.IsSmallFile || source.Size is < 4096))
                {
                    excluded.Add(key);
                    reason ??= link == null && !source.IsSmallFile && !DriveLink.LooksPartial(label) ?
                        "下载链接与发布页不符或无法直接下载，请手动核对来源。" : Partial;
                    continue;
                }
                if (source.OlderThan(page))
                {
                    excluded.Add(key);
                    reason = "此来源的日期早于发布页，无法确认是当前完整包。";
                    continue;
                }
                if (page.Updated > 0 && source.SourceUpdated > page.Updated ||
                    !String.IsNullOrWhiteSpace(source.SourceVersion) &&
                    !LocalSongPack.SameVersion(source.SourceVersion, page.Version) ||
                    label != name && !label.Contains("://") && !MatchesVersion(label, page.Version) ||
                    name != null && !MatchesVersion(DecodeName(name), page.Version))
                    return Review("文件版本与发布页不一致，请手动核对版本。");
                candidates.Add(new BatchPackSource(source with { FileName = name, Size = folder ? null : source.Size }, link, null));
            }

            if (candidates.Count == 0)
                return Review(reason ?? "发布页没有可确认的站内完整包或公开 Google Drive 链接。");
            var merged = Combine(candidates, saved, excluded);
            if (merged == null)
                return Review(Inconsistent);
            var folders = merged.Where(c => c.Link.Drive?.IsFolder == true).ToArray();
            if (folders.Length > 1)
                return Review(Ambiguous);
            if (folders.Length == 1)
            {
                var folder = folders[0];
                var file = await ResolveFolderAsync(folder, page, client, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (file.Link == null)
                    return file;
                merged.Remove(folder);
                merged.Add(file);
                merged = Combine(merged, saved, excluded);
                if (merged == null)
                    return Review(Inconsistent);
            }
            if (saved != null && !folders.Concat(merged).Any(c => c.Link.Drive?.Id == saved.Id))
                return Review("保存的网盘链接与当前发布来源不同，请手动核对。");
            return merged.Count == 1 ? merged[0] : ChooseMirror(row, merged);
        }

        private static bool LooksLikeOtherFile(string label)
        {
            // An unlabelled Drive file can be checked after the transfer. A
            // caption naming a video, document or split archive is not one.
            var extension = Path.GetExtension(label).TrimStart('.');
            return extension.Length is > 0 and <= 12 && extension.All(Char.IsAsciiLetterOrDigit) &&
                (extension.Any(Char.IsAsciiLetter) || extension.Length == 3);
        }

        private static bool MatchesVersion(string text, string version)
        {
            if (String.IsNullOrWhiteSpace(version))
                return true;
            if (RepairSources.IsRepairArchive(text))
                text = Path.GetFileNameWithoutExtension(text);
            foreach (Match match in VersionHint.Matches(text))
            {
                var hint = match.Groups["v"].Value.Replace('_', '.');
                if (!LocalSongPack.SameVersion(version, hint) && SongPackRow.CompareVersions(version, hint) != 0)
                    return false;
            }
            return true;
        }

        private static List<BatchPackSource> Combine(IEnumerable<BatchPackSource> candidates, DriveLink saved,
            HashSet<string> excluded)
        {
            // Group by case-sensitive item ID before choosing any spelling of
            // the URL. A generic duplicate must never hide a patch warning.
            var result = new List<BatchPackSource>();
            foreach (var group in candidates.GroupBy(c => c.Link.Drive?.Id ?? c.Source.Url, StringComparer.Ordinal))
            {
                var first = group.OrderByDescending(c => c.Source.FileName != null).ThenByDescending(c => c.Source.Size).First();
                if (excluded.Contains(group.Key) ||
                    group.Select(c => c.Source.FileName).Where(n => n != null).Select(n => Key(DecodeName(n))).Distinct().Count() > 1 ||
                    group.Select(c => c.Source.Size).Where(s => s.HasValue).Distinct().Count() > 1)
                    return null;
                if (first.Link.Drive is DriveLink drive)
                {
                    var aliases = group.Select(c => c.Link.Drive).ToList();
                    if (saved?.Id == drive.Id)
                        aliases.Add(saved);
                    var keys = aliases.Select(a => a.ResourceKey).Where(k => k != null).Distinct(StringComparer.Ordinal).ToArray();
                    if (aliases.Any(a => a.IsFolder != drive.IsFolder) || keys.Length > 1)
                        return null;
                    if (keys.Length == 1 && drive.ResourceKey == null)
                    {
                        var keyed = drive with { ResourceKey = keys[0] };
                        first = new BatchPackSource(first.Source with { Url = keyed.RequestUri.AbsoluteUri },
                            new PackDownloadLink(keyed), null);
                    }
                }
                result.Add(first);
            }
            return result;
        }

        private static async Task<BatchPackSource> ResolveFolderAsync(BatchPackSource parent, SongPackRelease page,
            PackDownloadClient client, CancellationToken token)
        {
            if (client == null)
                return Review("请手动打开 Google Drive 文件夹核对完整包。");
            IReadOnlyList<DriveEntry> entries;
            try { entries = await client.ListAsync(parent.Link.Drive, token).ConfigureAwait(false); }
            catch (Exception ex) when (!token.IsCancellationRequested && !PackDownloadClient.CanRetry(ex) &&
                ex is InvalidDataException or IOException or HttpRequestException or OperationCanceledException)
            {
                return Review("无法读取 Google Drive 公开文件夹，请检查分享权限、配额和网络。");
            }
            token.ThrowIfCancellationRequested();
            if (entries.Any(e => e.Link.IsFolder))
                return Review("Google Drive 含子目录，无法确认唯一的完整包，请手动选择。");
            if (entries.Any(e => Edition.IsMatch(e.Name)))
                return Review(Ambiguous);
            var files = entries.Where(e => EligibleFile(e.Name)).Take(2).ToArray();
            if (files.Length == 0)
                return Review("Google Drive 文件夹中没有可确认的完整压缩包。");
            if (files.Length != 1)
                return Review(Ambiguous);
            var entry = files[0];
            if (entry.Link.Id == parent.Link.Drive.Id || !MatchesVersion(DecodeName(entry.Name), page.Version))
                return Review(Inconsistent);
            // Drive also displays month/day without a year. Never guess that
            // year, or infer freshness from listing order or a missing date.
            if (page.Updated is > 0 and <= 253402300799L && DateOnly.TryParseExact(entry.Modified, "MMM d, yyyy",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var modified) &&
                DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(page.Updated).UtcDateTime).DayNumber - modified.DayNumber > 1)
                return Review("Google Drive 文件修改日期早于发布公告，请核对是否为旧版本。");
            var source = parent.Source with
            {
                Label = entry.Name, Url = entry.Link.RequestUri.AbsoluteUri, OnSite = false, FileName = entry.Name, Size = null
            };
            return new BatchPackSource(source, new PackDownloadLink(entry.Link), null);
        }

        private static BatchPackSource ChooseMirror(SongPackRow row, List<BatchPackSource> files)
        {
            // A domain alone is not an edition selector. Only a receipt for
            // this exact release and provider + filename can pin a mirror.
            if (files.Select(f => f.Link.Provider).Distinct().Count() != files.Count)
                return Review(Ambiguous);
            if (row.Receipt is { } receipt && receipt.Revision == PackRevision.From(row.Release) &&
                LocalSongPack.SameVersion(receipt.ConfigVersion, row.Release.Version))
            {
                var recorded = files.FirstOrDefault(f => f.Source.FileName != null &&
                    String.Equals(receipt.Source, $"{f.Link.Provider}  ·  {f.Source.FileName}", StringComparison.OrdinalIgnoreCase));
                if (recorded != null)
                    return recorded;
            }

            // Both sites must be explicitly paired and report the very same
            // archive name and byte count before the installed page wins.
            if (files.Count == 2 && row.Release.MirrorId != 0 && files.All(f => f.Link.Drive == null) &&
                files[0].Source.Size > 0 && files[0].Source.Size == files[1].Source.Size &&
                String.Equals(files[0].Source.FileName, files[1].Source.FileName, StringComparison.OrdinalIgnoreCase))
                return files.Single(f => f.Link.IsDiva == ((row.Local.PageId == 0 ? row.Id : row.Local.PageId) < 0));
            return Review(Ambiguous);
        }
    }
}
