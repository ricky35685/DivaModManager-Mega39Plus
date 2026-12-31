using System;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace DivaModManager.SongPacks
{
    // Only the fields overwritten by PackPreference.Record belong here.
    // Keep them on the private installation receipt, never in repair.json.
    internal sealed record RepairRestore(bool Existed, bool Seen, bool Ignored, string LinkedFolder,
        PackRevision ObservedAt, string Skipped, PendingPack Pending, InstalledPack Displaced)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string AutoLinkReason { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string AutoLinkIdentity { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string UnlinkedFolder { get; init; }

        internal static RepairRestore Capture(PackPreference previous, bool existed)
        {
            // Preserve the visible history at the 20-entry limit without
            // nesting a chain of ever older undo snapshots.
            var last = previous.History.ElementAtOrDefault(PackPreference.HistoryLimit - 1);
            return new RepairRestore(existed, previous.Seen, previous.Ignored, previous.LinkedFolder,
                previous.ObservedAt, previous.Skipped, previous.Pending,
                last == null ? null : last with { BeforeRepair = null })
                { AutoLinkReason = previous.AutoLinkReason, AutoLinkIdentity = previous.AutoLinkIdentity,
                    UnlinkedFolder = previous.UnlinkedFolder };
        }

        internal RepairRestore KeepEdits(PackPreference before, PackPreference after)
        {
            var relinked = before.LinkedFolder != after.LinkedFolder;
            var followed = before.FollowedAt != after.FollowedAt && after.FollowedAt != null;
            var queued = before.Pending != after.Pending && after.Pending != null;
            return this with
            {
                Seen = before.Seen != after.Seen || relinked || followed || queued ? after.Seen : Seen,
                Ignored = before.Ignored != after.Ignored || followed || queued ? after.Ignored : Ignored,
                LinkedFolder = relinked ? after.LinkedFolder : LinkedFolder,
                AutoLinkReason = relinked || before.AutoLinkReason != after.AutoLinkReason ? after.AutoLinkReason : AutoLinkReason,
                AutoLinkIdentity = relinked || before.AutoLinkIdentity != after.AutoLinkIdentity ? after.AutoLinkIdentity : AutoLinkIdentity,
                UnlinkedFolder = relinked || before.UnlinkedFolder != after.UnlinkedFolder ? after.UnlinkedFolder : UnlinkedFolder,
                ObservedAt = relinked || before.ObservedAt != after.ObservedAt ? after.ObservedAt : ObservedAt,
                Skipped = before.Skipped != after.Skipped ? after.Skipped : Skipped,
                Pending = before.Pending != after.Pending ? after.Pending : Pending
            };
        }
    }

    internal static class RepairTracking
    {
        private const string Reinstall = "  ·  整包重装";
        private static bool Same(string a, string b) => String.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        // A partial repair, manual local file, unknown version or a failed
        // download must never turn into a receipt for a newer announcement.
        internal static PackRevision ConfirmedRevision(RepairComparison review)
        {
            var remote = review.Remote;
            if (remote == null)
                return null;
            var version = review.Incoming.Version;
            var current = LocalSongPack.SameVersion(version, remote.Release.Version) &&
                (String.IsNullOrWhiteSpace(remote.Source.SourceVersion) ||
                    LocalSongPack.SameVersion(version, remote.Source.SourceVersion)) &&
                !remote.Source.OlderThan(remote.Release);
            return current ? PackRevision.From(remote.Release) :
                new PackRevision(null, String.IsNullOrWhiteSpace(version) ? "版本未填" : version, 0);
        }

        internal static void Record(SongPackSession session, RepairComparison review, SongEditResult result)
        {
            if (result?.Success != true || review?.Remote == null || !review.CanReplace ||
                String.IsNullOrWhiteSpace(result.BackupPath) || Directory.Exists(review.Incoming.Root) ||
                !Same(result.InstalledModPath, review.Target.Root) ||
                !Same(Path.TrimEndingDirectorySeparator(Path.GetFullPath(session.ModsFolder)), review.Target.Mods))
                return;
            // Whole replacement consumes this review's isolated directory.
            // A copy of selected files or a result from a different review
            // cannot serve as confirmation of the selected release.
            var journal = RepairJournal.Latest(review.Target);
            if (journal?.Record.Whole != true || !Same(journal.Backup, result.BackupPath) ||
                session.Preferences.Items.Values.Any(p => p.History.Any(h => Same(h.Backup, journal.Backup))))
                return;
            var source = review.Remote;
            var id = source.Release.Id;
            var revision = ConfirmedRevision(review);
            var receipt = new InstalledPack(review.Target.Folder, review.Incoming.Version, revision,
                source.Source.Provider + Reinstall, DateTimeOffset.UtcNow, journal.Backup);
            var existed = session.Preferences.Items.ContainsKey(id);
            session.Change(id, p => p.Record(receipt with { BeforeRepair = RepairRestore.Capture(p, existed) }));
        }

        // Merge edits as they happen. A new pending download that the user
        // subsequently clears must not resurrect the old one on undo.
        internal static PackPreference PreserveUserChanges(PackPreference before, PackPreference after)
        {
            if (before.History != after.History || before.History.FirstOrDefault()?.BeforeRepair == null)
                return after;
            var history = after.History.ToArray();
            for (var i = 0; i < history.Length && history[i].BeforeRepair != null; i++)
                history[i] = history[i] with { BeforeRepair = history[i].BeforeRepair.KeepEdits(before, after) };
            return after with { History = history };
        }

        internal static void Undo(SongPackSession session, RepairJournal journal)
        {
            if (journal?.Record.Whole != true || !File.Exists(Path.Combine(journal.DirectoryPath, "undone.json")))
                return;
            var matches = session.Preferences.Items
                .SelectMany(pair => pair.Value.History.Select((entry, index) => (pair.Key, entry, index)))
                .Where(m => Same(m.entry.Backup, journal.Backup) && Same(m.entry.Folder, journal.Record.Folder) &&
                    (m.entry.BeforeRepair != null || m.entry.Source?.EndsWith(Reinstall, StringComparison.Ordinal) == true))
                .Take(2).ToArray();
            if (matches.Length != 1)
                return;
            var (id, receipt, position) = matches[0];
            session.Change(id, current =>
            {
                var history = current.History.Where((_, index) => index != position).ToList();
                // A later installation or manual confirmation owns the
                // current link. Legacy receipts have no settings to restore.
                if (position != 0 || receipt.BeforeRepair == null)
                    return current with { History = history.ToArray() };

                // Recompute the fields Record wrote to also respect edits
                // loaded from a different session or an older manager.
                var prior = receipt.BeforeRepair.KeepEdits(current.Record(receipt), current);
                if (prior.Displaced != null && history.Count == PackPreference.HistoryLimit - 1)
                    history.Add(prior.Displaced);
                var restored = current with
                {
                    Seen = prior.Seen, Ignored = prior.Ignored, LinkedFolder = prior.LinkedFolder,
                    AutoLinkReason = prior.AutoLinkReason, AutoLinkIdentity = prior.AutoLinkIdentity, UnlinkedFolder = prior.UnlinkedFolder,
                    ObservedAt = prior.ObservedAt, Skipped = prior.Skipped, Pending = prior.Pending,
                    History = history.ToArray()
                };
                if (!prior.Existed && history.Count == 0 && restored == new PackPreference { History = restored.History })
                    return null;
                return restored;
            });
        }
    }
}
