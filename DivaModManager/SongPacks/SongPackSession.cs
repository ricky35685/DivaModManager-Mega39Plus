using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager.SongPacks
{
    // Shared by the startup check and the window. Only metadata is refreshed in the background.
    internal sealed class SongPackSession
    {
        private readonly SongPackClient client;
        private readonly SongPackStore store;
        private IReadOnlyList<LocalSongPack> locals = Array.Empty<LocalSongPack>();
        private Task refresh;
        private CancellationTokenSource refreshCancellation;

        internal SongPackSession(string modsFolder, SongPackStore store, SongPackClient client = null)
        {
            ModsFolder = modsFolder;
            this.store = store;
            this.client = client ?? new SongPackClient();
            Preferences = store.ReadPreferences();
            Catalog = store.ReadCatalog();
            Rebuild();
        }

        internal string ModsFolder { get; }
        internal PackPreferences Preferences { get; private set; }
        internal PackCatalog Catalog { get; private set; }
        internal IReadOnlyList<SongPackRow> Rows { get; private set; }
        internal string Progress { get; private set; }
        internal string Warning { get; private set; }
        internal bool Refreshing => refresh != null && !refresh.IsCompleted;
        internal event Action Changed;
        internal event Action ProgressChanged;

        internal void Enable()
        {
            if (!store.IsEnabled)
                store.Save(Preferences);
        }

        internal async Task ScanAsync(CancellationToken token)
        {
            locals = await Task.Run(() => LocalSongPack.Scan(ModsFolder, token), token);
            Rebuild(trackLocal: true);
        }

        internal void Change(int id, Func<PackPreference, PackPreference> update) => Change(new[] { id }, update);

        internal void Change(IEnumerable<int> ids, Func<PackPreference, PackPreference> update)
        {
            var next = Preferences.Change(ids, update);
            store.Save(next);
            Preferences = next;
            Rebuild();
        }

        internal void Link(int id, LocalSongPack local)
        {
            if (id <= 0 || !Catalog.Releases.ContainsKey(id) ||
                (local != null && (local.PageId != 0 || !Rows.Any(r => r.Id == 0 && r.Local == local))))
                throw new InvalidOperationException("该目录已经关联发布页，请先核对。");
            if (local != null && Rows.Any(r => r.Id == id && r.Installed))
                throw new InvalidOperationException("这个发布页已有本地目录，请先解除关联。");
            Change(id, preference => preference with
            {
                LinkedFolder = local?.Folder, Seen = true,
                ObservedAt = local == null ? null : PackRevision.From(Catalog.Releases[id])
            });
        }

        internal void RenameFolder(string before, string after)
        {
            if (String.IsNullOrWhiteSpace(after) || String.Equals(before, after, StringComparison.Ordinal))
                return;
            var matches = Preferences.Items.Where(pair =>
                String.Equals(pair.Value.LinkedFolder, before, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToArray();
            if (matches.Length == 0)
                return;
            locals = locals.Select(local => local.Folder.Equals(before, StringComparison.OrdinalIgnoreCase)
                ? local with { Folder = after } : local).ToArray();
            Change(matches, p => p with
            {
                LinkedFolder = after,
                History = p.History.Select((entry, index) => index == 0 &&
                    String.Equals(entry.Folder, before, StringComparison.OrdinalIgnoreCase)
                        ? entry with { Folder = after } : entry).ToArray()
            });
        }

        internal Task RefreshAsync(bool full = false, bool scan = true)
        {
            if (Refreshing)
                return refresh;
            refreshCancellation?.Dispose();
            refreshCancellation = new CancellationTokenSource();
            refresh = RefreshCoreAsync(full, scan, refreshCancellation.Token);
            return refresh;
        }

        internal void CancelRefresh() => refreshCancellation?.Cancel();

        private async Task RefreshCoreAsync(bool full, bool scan, CancellationToken token)
        {
            var started = DateTimeOffset.UtcNow;
            Warning = null;
            try
            {
                if (scan)
                    await ScanAsync(token);
                var since = Catalog.LastRefresh?.AddDays(-1).ToUnixTimeSeconds() ?? Preferences.DiscoverFrom;
                var progress = new Progress<string>(message =>
                {
                    if (!token.IsCancellationRequested && Refreshing)
                    {
                        Progress = message;
                        ProgressChanged?.Invoke();
                    }
                });
                var result = await client.SyncAsync(SongPackLibrary.TrackedIds(Rows), Catalog.Releases,
                    since, full, progress, token);
                var next = Catalog.Merge(result, started);
                await Task.Run(() => store.Save(next), token);
                Catalog = next;
                Warning = result.Error;
                Rebuild(trackLocal: true);
            }
            finally
            {
                Progress = null;
                ProgressChanged?.Invoke();
            }
        }

        internal async Task LookupAsync(int id, CancellationToken token)
        {
            if (Refreshing)
                await refresh.WaitAsync(token);
            var release = await client.LookupAsync(id, token);
            if (release == null)
                throw new InvalidDataException("未找到公开的 MEGA39+ Custom Songs 曲包，请核对 GameBanana 地址或编号。");
            var next = Catalog.Merge(new PackSyncResult(new[] { release }, Array.Empty<int>(), null, false),
                DateTimeOffset.UtcNow);
            await Task.Run(() => store.Save(next), token);
            Catalog = next;
            Rebuild();
        }

        private void Rebuild(bool trackLocal = false)
        {
            Rows = SongPackLibrary.Build(Catalog, Preferences, locals);
            if (trackLocal)
            {
                // Manual installs often have no version or update time. Remember what we saw
                // so a subsequent post is detectable, without claiming that it was installed.
                var added = Rows.Where(row => row.Local != null && row.Release != null && row.Receipt == null &&
                    row.Preference.ObservedAt == null && !row.Unavailable && !row.Preference.Ignored).ToArray();
                if (added.Length > 0)
                {
                    var next = Preferences with { Items = new Dictionary<int, PackPreference>(Preferences.Items) };
                    foreach (var row in added)
                        next.Items[row.Id] = row.Preference with { ObservedAt = PackRevision.From(row.Release), Seen = true };
                    store.Save(next);
                    Preferences = next;
                    Rows = SongPackLibrary.Build(Catalog, Preferences, locals);
                }
            }
            Changed?.Invoke();
        }
    }
}
