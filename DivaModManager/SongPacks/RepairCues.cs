using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using DivaModManager.Audio;
using DivaModManager.SongPacks;

namespace DivaModManager.SongPacks
{
    internal sealed record RepairCue(int PvId, string Database, string Before, string After, string Detail)
    {
        // The editable values are derived again on confirmation. They are never
        // taken from the labels in the window or from a previous install.
        internal string NewStart { get; init; }
        internal string NewLength { get; init; }
        internal string SourceStamp { get; init; }
    }

    internal static class RepairCues
    {
        internal const string StartKey = "sabi.start_time";
        internal const string LengthKey = "sabi.play_time";

        // Limit comment handling to the two numeric fields. A literal # or //
        // remains significant in names, file paths and other PV data.
        internal static string CueValue(string raw)
        {
            for (var i = 1; i < raw.Length; i++)
                if (raw[i] is '#' or ';' || raw[i] == '/' && i + 1 < raw.Length && raw[i + 1] == '/')
                    return raw[..i].TrimEnd();
            return raw;
        }

        internal static IReadOnlyList<RepairCue> Options(LibraryPack pack, CancellationToken token) =>
            Inspect(pack, null, token).Choices;

        internal static IReadOnlyList<ModConfiguration.Change> Prepare(
            LibraryPack pack, IReadOnlyList<RepairCue> selected, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (selected == null || selected.Count == 0)
                return Array.Empty<ModConfiguration.Change>();
            if (selected.Any(c => c == null || String.IsNullOrWhiteSpace(c.Database)))
                throw new InvalidDataException("请选择要调整的选歌片段。");
            var plan = Inspect(pack, selected, token);
            if (selected.Count != plan.Choices.Count || !plan.Choices.ToHashSet().SetEquals(selected))
                throw new InvalidDataException("曲目、数据库或音频已经变化。请重新检查后再调整选歌片段。");
            return plan.Changes;
        }

        private static (List<RepairCue> Choices, List<ModConfiguration.Change> Changes) Inspect(
            LibraryPack pack, IReadOnlyList<RepairCue> selected, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var choices = new List<RepairCue>();
            var changes = new List<ModConfiguration.Change>();
            var wanted = selected?.Select(c => (c.Database, c.PvId)).ToHashSet();
            var rows = pack.Songs.Where(s => s.Entry.DatabaseHash.Length > 0 && !s.AudioFailure &&
                (wanted == null || wanted.Contains((s.Entry.DatabasePath, s.Entry.PvId))) &&
                (!String.IsNullOrEmpty(s.Entry.PreviewStart) || !String.IsNullOrEmpty(s.Entry.PreviewLength)));
            foreach (var group in rows.GroupBy(s => s.Entry.DatabasePath, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                var options = new List<RepairCue>();
                foreach (var matches in group.GroupBy(s => s.Entry.PvId))
                {
                    token.ThrowIfCancellationRequested();
                    if (matches.Count() != 1)
                        continue;
                    try
                    {
                        var option = Propose(pack, matches.First(), token);
                        if (option != null)
                            options.Add(option);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        // Never hide a corrupt or unavailable track by changing its cue.
                    }
                }
                if (options.Count == 0)
                    continue;
                try
                {
                    var change = SongEditService.PrepareCueDatabase(group.First().Entry, options, selected != null, token);
                    choices.AddRange(options);
                    if (change != null)
                        changes.Add(change);
                }
                catch (Exception ex) when (selected == null && ModLoader.IsConfigError(ex))
                {
                    // A stale or unreadable database cannot be edited in this scan.
                }
            }
            token.ThrowIfCancellationRequested();
            return (choices, changes);
        }

        private static RepairCue Propose(LibraryPack pack, LibrarySong song, CancellationToken token)
        {
            var e = song.Entry;
            if (!String.Equals(e.ModRoot, pack.Root, StringComparison.OrdinalIgnoreCase) || e.IsMetadataFragment ||
                e.IsOrphanResourceEntry || e.IsSongPatch || e.HasStockExtension || !e.AudioExists ||
                e.AlternateAudioReferences.Count != e.AlternateAudioPaths.Count || song.Audio.Count == 0)
                return null;

            var validStart = SongFileChecks.ParseSeconds(e.PreviewStart, out var start);
            var validLength = SongFileChecks.ParseSeconds(e.PreviewLength, out var length);
            if (validStart && validLength && start == 0 && length == 0)
                return null;
            if (!validStart)
                // A timestamp such as 00:00.9999 must never become 1.000
                // when normalized on a one-second recording.
                start = FloorMilliseconds(ReadExplicitTime(e.PreviewStart, 0));
            if (!validLength)
                length = ReadExplicitTime(e.PreviewLength, 10);

            // A shared cue must fit every declared version. Do not adjust the
            // owning database to an incomplete set or another mod's override.
            var paths = e.AlternateAudioPaths.Append(e.AudioPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!paths.SetEquals(song.Audio.Select(f => f.Path)))
                return null;
            var stamp = new List<string> { e.DatabaseHash };
            var limit = Double.MaxValue;
            string shortest = null;
            var sample = new float[4096];
            foreach (var file in song.Audio)
            {
                token.ThrowIfCancellationRequested();
                if (file.Archive != null || !String.Equals(file.Root, pack.Root, StringComparison.OrdinalIgnoreCase))
                    return null;
                SongEditService.ValidatePathUnderRoot(pack.Root, file.Path);
                if (SongFileChecks.InspectHeader(file.Path) != null)
                    return null;
                var info = new FileInfo(file.Path);
                stamp.Add(FormattableString.Invariant($"{file.Path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}"));
                using var decoder = new PreviewDecoder(file, token);
                if (decoder.Duration.TotalSeconds < limit)
                {
                    limit = decoder.Duration.TotalSeconds;
                    shortest = Path.GetFileName(file.Path);
                }
                if (decoder.Read(sample, 0, sample.Length) <= 0)
                    return null;
                if (start > 0 && start < decoder.Duration.TotalSeconds)
                {
                    decoder.Seek(TimeSpan.FromSeconds(start));
                    if (decoder.Read(sample, 0, sample.Length) <= 0)
                        return null;
                }
            }

            // Match the tolerance of the deep check. Keep a valid start exactly
            // as written and shorten only the end. Never invent absent fields.
            var move = !validStart || start >= limit;
            if (start >= limit)
                start = 0;
            var shorten = !validLength || length > 0 && start + length > limit + 0.25;
            if (!move && !shorten)
                return null;
            if (shorten)
            {
                length = FloorMilliseconds(Math.Min(length, limit - start));
                if (length < 0.001)
                    return null;
            }
            var newStart = move ? Seconds(start) : null;
            var newLength = shorten ? Seconds(length) : null;
            string Label(string origin, string duration) =>
                String.Join("，", new[] { move ? $"起点 {origin}" : null, shorten ? $"时长 {duration}" : null }
                    .Where(part => part != null));
            var reason = move ? "调整试听起点" : "保留作者的试听起点";
            return new RepairCue(e.PvId, e.DatabasePath, Label(e.PreviewStart, e.PreviewLength),
                Label(newStart, newLength), $"{reason}，按秒填写。最短音轨 {shortest} 长 {Seconds(limit)} 秒。")
            {
                NewStart = newStart, NewLength = newLength, SourceStamp = String.Join("\n", stamp)
            };
        }

        private static double FloorMilliseconds(double value) => Math.Floor(value * 1000 + 1e-7) / 1000;
        private static string Seconds(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

        // Retain an unambiguous author timestamp even when it was expressed
        // as mm:ss.fff or with a trailing s instead of plain seconds.
        private static double ReadExplicitTime(string value, double fallback)
        {
            if (value.Length > 1 && value.EndsWith("s", StringComparison.OrdinalIgnoreCase) &&
                SongFileChecks.ParseSeconds(value[..^1], out var seconds))
                return seconds;
            var pair = value.Split(':');
            if (pair.Length == 2 && Int32.TryParse(pair[0], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) &&
                minutes < 1440 && Double.TryParse(pair[1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out seconds) &&
                seconds >= 0 && seconds < 60)
                return minutes * 60 + seconds;
            return fallback;
        }
    }
}

namespace DivaModManager
{
    // Use the same strict BOM/encoding and mixed line-ending handling as the
    // existing metadata editor, but only return a reversible in-memory change.
    public sealed partial class SongEditService
    {
        internal static ModConfiguration.Change PrepareCueDatabase(SongEntry entry, List<RepairCue> options,
            bool prepare, CancellationToken token)
        {
            var path = entry.DatabasePath;
            ValidateSongPath(entry, path);
            if (Path.GetFileName(path).ToLowerInvariant() is not ("mod_pv_db.txt" or "mod_nc_pv_db.txt") ||
                !PathEquals(Path.GetDirectoryName(path), Path.Combine(entry.ContentRoot, "rom")))
                throw new InvalidDataException("选歌片段只能在曲包自身的歌曲数据库中调整。");
            var document = TextDocument.Load(path);
            if (!String.Equals(ComputeSha256(document.OriginalBytes), entry.DatabaseHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("歌曲数据库已变化，请重新检查后再调整。");

            var lines = SplitLines(document.Text);
            var fields = new Dictionary<(int Pv, string Key), (TextLine Line, Mega39PvField Field)>();
            var ambiguous = new HashSet<int>();
            foreach (var line in lines)
            {
                token.ThrowIfCancellationRequested();
                if (!Mega39PvDatabaseSyntax.TryParse(line.Content, out var field))
                    continue;
                var key = field.Key.ToLowerInvariant();
                if (key is not (RepairCues.StartKey or RepairCues.LengthKey))
                    continue;
                if (!fields.TryAdd((field.PvId, key), (line, field)) ||
                    field.Value.StartsWith('#') || field.Value.StartsWith(';') || field.Value.StartsWith("//", StringComparison.Ordinal))
                    ambiguous.Add(field.PvId);
            }
            options.RemoveAll(c => ambiguous.Contains(c.PvId));
            if (!prepare || options.Count == 0)
                return null;
            foreach (var cue in options)
            {
                Replace(cue.PvId, RepairCues.StartKey, cue.NewStart);
                Replace(cue.PvId, RepairCues.LengthKey, cue.NewLength);
            }
            return new ModConfiguration.Change(path, document.OriginalBytes, document.Encode(JoinLines(lines)));

            void Replace(int id, string key, string replacement)
            {
                if (replacement == null)
                    return;
                if (!fields.TryGetValue((id, key), out var item))
                    throw new InvalidDataException($"PV {id} 缺少对应的选歌片段字段。");
                var field = item.Field;
                var previous = RepairCues.CueValue(field.Value);
                item.Line.Content = field.ReplaceValue(item.Line.Content, replacement + field.Value[previous.Length..]);
            }
        }
    }
}
