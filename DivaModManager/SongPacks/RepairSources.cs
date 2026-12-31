using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace DivaModManager.SongPacks
{
    internal sealed record RepairSource(SongPackRelease Release, PackSource Source, string Evidence, bool Linked)
    {
        public string Title
        {
            get
            {
                var label = Source.FileName ?? Source.DisplayLabel.Split("  ·  ")[0];
                if (String.Equals(label, Source.Provider, StringComparison.OrdinalIgnoreCase) ||
                    label.Contains("://") || label.Contains("resourcekey=", StringComparison.OrdinalIgnoreCase))
                    label = "";
                var folder = DriveLink.Parse(Source.Url)?.IsFolder == true;
                var kind = folder ? "文件夹" : Source.IsDrive && label.Length == 0 ? "公开文件" : null;
                var size = Source.Size is > 0 ? StringConverters.FormatSize(Source.Size.Value) : null;
                return Join(Source.Provider, kind, label, size);
            }
        }

        public string Detail
        {
            get
            {
                var mirror = Source.OnSite && (Source.IsDiva != (Release.Id < 0));
                var page = mirror ? Release.MirrorId : Release.Id;
                var older = Source.OlderThan(Release);
                var version = Source.SourceVersion ?? (older ? SongPackRelease.FormatDate(Source.SourceUpdated) : Release.VersionLabel);
                return Join(Release.Title, version, PackPage.Label(page), older ? "此来源较早" : null) +
                    "\n" + Join(Linked ? "已关联" : "未关联，请核对", Evidence);
            }
        }

        private static string Join(params string[] parts) => String.Join("  ·  ", parts
            .Where(s => !String.IsNullOrWhiteSpace(s)).Select(s => s.Replace('\r', ' ').Replace('\n', ' ').Trim()));
    }

    // Candidate discovery is read-only. Neither an exact title nor a PV
    // overlap proves that the downloaded archive belongs to this installation.
    internal static class RepairSources
    {
        private static readonly StringComparer Folders = StringComparer.OrdinalIgnoreCase;
        private static readonly Regex Instructions = new(
            @"(?:^|[^a-z])(?:read[ _-]?me|manual[ _-]+download|download[ _-]+links?|" +
            @"use[ _-]+(?:google[ _-]+)?drive[ _-]+link|instructions?|fix[ _-]+only)(?:$|[^a-z])|" +
            @"\.part[0-9]+\.(?:rar|zip|7z)\b|下载说明|下载链接|下載說明|下載連結",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));

        // A link caption ("Google Drive download link") is not a filename.
        // Apply the instructions filter only to actual archive names.
        internal static bool IsRepairArchive(string fileName) =>
            !String.IsNullOrWhiteSpace(fileName) && fileName.Length <= 512 &&
            (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)) &&
            !DriveLink.LooksPartial(fileName) && !Instructions.IsMatch(fileName);

        private static bool Eligible(PackSource source, SongPackRelease release)
        {
            if (source.Size is < 4096 or > PackArchive.MaximumBytes)
                return false;
            var link = PackDownloadLink.From(source, release);
            if (link == null)
                return false;
            if (link.Drive?.IsFolder == true)
                return true;
            if (link.FileName != null || source.FileName != null)
                return IsRepairArchive(link.FileName ?? source.FileName);
            var label = source.DisplayLabel.Split("  ·  ")[0];
            return System.IO.Path.GetExtension(label).ToLowerInvariant() switch
            {
                ".zip" or ".rar" or ".7z" => IsRepairArchive(label),
                ".001" or ".txt" or ".pdf" or ".exe" or ".lnk" => false,
                _ => true
            };
        }

        internal static IReadOnlyList<RepairSource> Find(LibraryPack target, IReadOnlyList<SongPackRow> rows,
            PackPvIndex index, CancellationToken token, int page = 0)
        {
            token.ThrowIfCancellationRequested();
            var owners = rows.Where(r => r.Locals.Any(l => Folders.Equals(l.Folder, target.Folder))).ToArray();
            if (owners.Length != 1 || owners[0].Local == null)
                return Array.Empty<RepairSource>();

            var row = owners[0];
            var linked = PackPage.IsRemote(row.Id);
            var ids = target.Songs.Select(s => s.Entry).Where(s => s.PvId > 0 &&
                !s.IsMega39PlusOfficialPvId && !s.IsOrphanResourceEntry && !s.IsSongPatch &&
                !String.IsNullOrWhiteSpace(s.SongName) && !String.IsNullOrWhiteSpace(s.AudioReference))
                .Select(s => s.PvId).Distinct().ToArray();
            var evidence = "";
            if (linked)
            {
                if (page != 0 && !row.MatchesPage(page))
                    throw new System.IO.InvalidDataException("此目录已关联其他发布页。请在曲包动态中核对关联。");
                // Never fall back to a similarly named page for an ignored,
                // unavailable, moved or multiply linked installation.
                if (row.Release == null || row.Unavailable || row.Preference.Ignored ||
                    row.Local.PageId != 0 && !row.MatchesPage(row.Local.PageId) ||
                    !String.IsNullOrWhiteSpace(row.Preference.LinkedFolder) &&
                        !Folders.Equals(row.Preference.LinkedFolder, target.Folder) ||
                    rows.Any(r => r.Id != row.Id && Folders.Equals(r.Preference.LinkedFolder, target.Folder)))
                    return Array.Empty<RepairSource>();
                var key = row.Id < 0 ? row.Id : row.Release.MirrorId;
                if (ids.Length > 0 && key < 0 && index != null && index.ByPost.TryGetValue(key, out var registered) && registered.Length > 0)
                    evidence = $"PV 重合 {ids.Intersect(registered).Count()} / {ids.Length}";
            }
            else if (page != 0)
            {
                var chosen = rows.FirstOrDefault(r => r.MatchesPage(page));
                if (chosen?.Release == null || chosen.Unavailable)
                    throw new System.IO.InvalidDataException("未找到可用的曲包发布页。");
                if (chosen.Installed || !String.IsNullOrWhiteSpace(chosen.Preference.LinkedFolder))
                    throw new System.IO.InvalidDataException("这个发布页已经关联到其他目录，请核对已安装的版本。");
                if (chosen.Preference.Ignored)
                    throw new System.IO.InvalidDataException("这个发布页已忽略。如需重新关联，请先在曲包动态中取消忽略。");
                row = chosen;
                evidence = "手动指定发布页，需检查完整包";
            }
            else
            {
                var localIds = new Dictionary<string, int[]>(Folders) { [target.Folder] = ids };
                var match = PackLinkMatcher.Find(rows, index, localIds).FirstOrDefault(m =>
                    Folders.Equals(m.Local.Folder, target.Folder) && m.Unique &&
                    (m.Recommended || m.LocalCount > 0 && m.Overlap * 2 >= m.LocalCount));
                if (match == null)
                    return Array.Empty<RepairSource>();
                row = rows.First(r => r.Id == match.Release.Id);
                evidence = String.Join("  ·  ", new[] { match.Reason, match.Evidence }.Where(s => s.Length > 0));
            }

            token.ThrowIfCancellationRequested();
            var release = row.Release;
            var pinned = DriveLink.Parse(row.Preference.CustomUrl);
            var sources = release.Sources.AsEnumerable();
            if (pinned != null)
                sources = sources.Append(new PackSource("我的网盘链接", row.Preference.CustomUrl));

            // A saved Drive URL may be a different spelling of a published
            // patch. Keep the publisher's restrictions and the user's share key.
            var results = new List<RepairSource>();
            foreach (var group in sources.GroupBy(s => DriveLink.Parse(s.Url)?.Id ?? s.Url, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (group.Any(s => !Eligible(s, release)))
                    continue;
                var source = group.OrderByDescending(s => s.Size.HasValue).ThenByDescending(s => s.FileName != null).First();
                var drive = DriveLink.Parse(source.Url);
                if (drive != null)
                {
                    if (group.Any(s => DriveLink.Parse(s.Url)?.IsFolder != drive.IsFolder))
                        continue;
                    if (pinned?.Id == drive.Id && pinned.ResourceKey != null)
                        source = source with { Url = row.Preference.CustomUrl };
                }
                results.Add(new RepairSource(release, source, evidence, linked));
            }
            return results.OrderByDescending(r => pinned != null && DriveLink.Parse(r.Source.Url)?.Id == pinned.Id)
                .ThenBy(r => r.Source.OlderThan(release)).ThenByDescending(r => r.Source.OnSite)
                .ThenByDescending(r => r.Source.Size).ToArray();
        }
    }
}
