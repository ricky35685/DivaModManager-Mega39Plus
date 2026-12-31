using System;
using System.Collections.Generic;
using System.Linq;

namespace DivaModManager.SongPacks
{
    internal enum PackView { New, Updates, Pending, Following, Installed, Recent, Diva, All, Ignored }

    internal sealed class SongPackRow
    {
        internal SongPackRow(int id, SongPackRelease release, PackPreference preference,
            LocalSongPack[] locals, long discoverFrom, bool unavailable)
        {
            Id = id;
            Release = release;
            Preference = preference;
            Locals = locals;
            Unavailable = unavailable;
            var receipt = preference.History.FirstOrDefault();
            if (Local != null && !Local.ManifestOnly && receipt != null &&
                Local.Folder.Equals(receipt.Folder, StringComparison.OrdinalIgnoreCase) &&
                String.Equals(Local.Version, receipt.ConfigVersion, StringComparison.OrdinalIgnoreCase))
                Receipt = receipt;
            IsNew = release != null && release.Published > 0 && release.Published >= discoverFrom && !preference.Seen &&
                !Installed && !preference.Ignored && !unavailable;
            Skipped = release?.MatchesStamp(preference.Skipped) == true;
            UpdateAvailable = !unavailable && !preference.Ignored && !Skipped && HasNewRelease();
        }

        public int Id { get; }
        public SongPackRelease Release { get; }
        public PackPreference Preference { get; }
        public LocalSongPack[] Locals { get; }
        public LocalSongPack Local => Locals.Length == 1 ? Locals[0] : null;
        public InstalledPack Receipt { get; }
        public bool Installed => Locals.Length > 0;
        public bool Following => Preference.FollowedAt != null;
        public bool IsNew { get; }
        public bool UpdateAvailable { get; }
        public bool Skipped { get; }
        public bool Unavailable { get; }
        public bool HasDrive => Release?.Sources.Any(source => source.IsDrive) == true || DriveLink.Parse(Preference.CustomUrl) != null;
        public string Title => Release?.Title ?? Locals.FirstOrDefault()?.Name ?? PackPage.Label(Id);
        public bool MatchesPage(int key) => key != 0 && (key == Id || Release?.MirrorId == key);
        public string Author => Release?.Author ?? Locals.FirstOrDefault()?.Author ?? "未知作者";
        public string Key => Id != 0 ? Id.ToString() : "local:" + Local?.Folder;
        public string VersionText => !Installed ? "未安装" : Locals.Length > 1 ? $"{Locals.Length} 个目录" :
            Receipt?.Revision.Label ?? Local?.Version ?? "未填版本";
        public string RemoteText => Release?.VersionLabel ?? "暂无记录";
        public string LocalDetails => field ??= String.Join("\n", Locals.Select(local => local.Folder +
            (local.Version == null ? "" : $"  ·  配置版本 {local.Version}")));
        public string PublishedText => SongPackRelease.FormatDate(Release?.Published ?? 0);
        public string UpdatedText => SongPackRelease.FormatDate(Release?.Updated ?? 0);
        public bool NeedsReview => Installed && (Locals.Length > 1 || Id == 0 || Local?.ManifestOnly == true || Receipt == null &&
            !UpdateAvailable && !LocalSongPack.SameVersion(Local?.Version, Release?.Version));

        internal bool NewerVersion => UpdateAvailable && Local != null &&
            CompareVersions(VersionText, Release.Version) is < 0;
        internal bool DateOnlyReminder => UpdateAvailable && !NewerVersion && Receipt == null &&
            Local?.LegacyDate > 0 && Local.LegacyDate < Release.Updated &&
            (Preference.ObservedAt == null || !ChangedSince(Preference.ObservedAt)) &&
            (!Following || !ChangedSince(Preference.FollowedAt));

        internal string UpdateReason => !UpdateAvailable ? "" :
            NewerVersion ? $"发布版本 {RemoteText} 高于本地版本 {VersionText}。" :
            DateOnlyReminder ? "发布页日期晚于旧版元数据。旧版的跳过和获取信息也会改变该日期，请核对实际已装版本。" :
            Installed && LocalSongPack.SameVersion(VersionText, Release.Version)
                ? "版本号相同，发布公告或下载文件已有变化。请查看更新说明。" :
            !Installed ? "关注后发布公告或下载文件已有变化。" :
            "上次记录后发布公告或下载文件已有变化，请核对作者说明。";

        public string Status =>
            Preference.Ignored ? "已忽略" : Local?.ManifestOnly == true ? "仅剩记录" :
            Id == 0 ? "未关联" : Unavailable ? "来源不可用" :
            Release == null ? "待联网" : Preference.Pending != null ? "待导入" :
            Skipped ? "已跳过本次" : Locals.Length > 1 ? "多个目录" :
            NewerVersion ? "有新版" : DateOnlyReminder ? "日期待核对" :
            UpdateAvailable ? "公告有变动" : NeedsReview ? "待核对" :
            Installed ? (Receipt == null ? "版本号相同" : "已安装") :
            Following ? "已关注" : IsNew ? "新发布" : Release.DivaChanged ? "云盘有变动" :
            Release.HasUpdate ? "有更新公告" : Preference.Seen ? "已读" : Release.Published == 0 ? "已收录" : "历史发布";

        private bool HasNewRelease()
        {
            if (Release == null || Locals.Length > 1)
                return false;
            if (Receipt != null)
                return ChangedSince(Receipt.Revision, Receipt.Recorded.ToUnixTimeSeconds());
            if (Local != null)
            {
                // lastupdate was also written by Skip and Fetch Metadata. An older date is
                // evidence of a later post, but a recent date never proves installation.
                if (Local.LegacyDate > 0 && Release.Updated > Local.LegacyDate)
                    return true;
                if (CompareVersions(Local.Version, Release.Version) is < 0)
                    return true;
                if (Preference.ObservedAt != null && ChangedSince(Preference.ObservedAt))
                    return true;
            }
            return Following && ChangedSince(Preference.FollowedAt);
        }

        private bool ChangedSince(PackRevision revision, long recorded = 0)
        {
            if (Release.Updated < revision.Updated || Release.MatchesStamp(revision.Stamp))
                return false;
            // Discovering a second mirror for a previously installed revision is not an update.
            return Release.OriginalStamp == null || Release.OriginalStamp != revision.Stamp ||
                Release.Updated > Math.Max(recorded, revision.Updated);
        }

        internal static int? CompareVersions(string local, string remote)
        {
            static Version Parse(string value)
            {
                var text = value?.Trim().TrimStart('v', 'V');
                if (String.IsNullOrEmpty(text) || !Version.TryParse(text.Contains('.') ? text : text + ".0", out var parsed))
                    return null;
                return new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build), Math.Max(0, parsed.Revision));
            }
            var left = Parse(local);
            var right = Parse(remote);
            return left != null && right != null ? left.CompareTo(right) : null;
        }

        internal bool InView(PackView view)
        {
            if (Preference.Ignored)
                return view == PackView.Ignored;
            return view switch
            {
                PackView.New => IsNew,
                PackView.Updates => UpdateAvailable,
                PackView.Pending => Preference.Pending != null,
                PackView.Following => Following,
                PackView.Installed => Installed,
                PackView.Recent => Release?.HasUpdate == true && !Unavailable,
                PackView.Diva => (Release == null ? Id < 0 : Release.DivaTime > 0) && !Unavailable,
                PackView.All => Release != null || Installed || Following || Preference.Pending != null,
                _ => false
            };
        }

        internal bool Matches(string search) => Matches(new PackQuery(search));

        internal bool Matches(PackQuery query)
        {
            if (query.Empty)
                return true;
            var search = query.Text;
            return MatchesPage(query.PageId) ||
                Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                Author.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                Status.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                Installed && LocalDetails.Contains(search, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static class SongPackLibrary
    {
        internal static IReadOnlyList<SongPackRow> Build(
            PackCatalog catalog, PackPreferences preferences, IReadOnlyList<LocalSongPack> locals)
        {
            var rows = new List<SongPackRow>();
            var merged = PackMirrors.Combine(catalog, preferences, locals);
            var aliases = merged.Values.Where(release => release.MirrorId != 0)
                .ToDictionary(release => release.MirrorId, release => release.Id);
            int Resolve(int key) => aliases.TryGetValue(key, out var primary) ? primary : key;
            var links = preferences.Items.Where(pair => !String.IsNullOrWhiteSpace(pair.Value.LinkedFolder))
                .ToLookup(pair => pair.Value.LinkedFolder, pair => pair.Key, StringComparer.OrdinalIgnoreCase);
            var grouped = locals.ToLookup(local =>
            {
                if (local.PageId != 0)
                    return Resolve(local.PageId);
                var matches = links[local.Folder].ToArray();
                return matches.Length == 1 ? matches[0] : 0;
            });
            foreach (var id in merged.Keys.Union(preferences.Items.Keys).Union(grouped.Select(g => g.Key)).Where(PackPage.IsRemote))
            {
                merged.TryGetValue(id, out var release);
                rows.Add(new SongPackRow(id, release, preferences.Get(id), grouped[id].ToArray(),
                    preferences.DiscoverFrom, catalog.Unavailable.Contains(id) &&
                        (release?.MirrorId is null or 0 || catalog.Unavailable.Contains(release.MirrorId))));
            }
            rows.AddRange(grouped[0].Select(local => new SongPackRow(
                0, null, new PackPreference(), new[] { local }, preferences.DiscoverFrom, false)));
            return rows;
        }

        internal static IEnumerable<int> TrackedIds(IEnumerable<SongPackRow> rows) =>
            rows.Where(row => row.Id != 0 && !row.Preference.Ignored &&
                (row.Installed || row.Following || row.Preference.Pending != null))
                .SelectMany(row => new[] { row.Id, row.Release?.MirrorId ?? 0 }).Where(PackPage.IsRemote);

        internal static IEnumerable<SongPackRow> Filter(IEnumerable<SongPackRow> rows, PackView view, string search)
        {
            var query = new PackQuery(search);
            var result = rows.Where(row => row.InView(view) && row.Matches(query));
            return view switch
            {
                PackView.New or PackView.All => result.OrderByDescending(row =>
                    row.Release?.Published > 0 ? row.Release.Published : row.Release?.Updated),
                PackView.Pending => result.OrderByDescending(row => row.Preference.Pending.Opened),
                PackView.Diva => result.OrderByDescending(row => row.Release?.DivaTime),
                PackView.Installed or PackView.Following => result.OrderByDescending(row => row.UpdateAvailable)
                    .ThenByDescending(row => row.NeedsReview).ThenBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase),
                _ => result.OrderByDescending(row => row.Release?.Updated)
            };
        }
    }
}
