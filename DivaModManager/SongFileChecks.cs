using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.Audio;
using DivaModManager.SongPacks;
using static DivaModManager.SongConcern;

namespace DivaModManager
{
    // Quick scans sample headers and Ogg tails, without decoding audio.
    // Neither inspection starts an output device or loads a mod DLL.
    internal sealed class SongFileChecks
    {
        private readonly Dictionary<string, string> cache = new(StringComparer.OrdinalIgnoreCase);

        internal void Inspect(LibrarySong song)
        {
            var e = song.Entry;
            var inherited = e.IsSongPatch || e.HasStockExtension;
            var hasAudio = e.AudioExists || inherited;
            if (!hasAudio)
                song.Add(Selection, "主音频缺失",
                    String.IsNullOrWhiteSpace(e.AudioReference) ? "检查数据库的 song_file_name。" :
                    $"无法解析 {e.AudioReference}。核对完整包、路径和媒体补丁。", Locate(e.AudioPath, e.DatabasePath));
            if (e.AudioExists && (!inherited || File.Exists(e.AudioPath)))
                Check(song, e.AudioPath, "主音频");
            for (int i = 0; i < e.AlternateAudioPaths.Count; i++)
            {
                var path = e.AlternateAudioPaths[i];
                if (e.AlternateAudioAvailability.ElementAtOrDefault(i) && (!inherited || File.Exists(path)))
                    Check(song, path, "演唱版本");
                else if (!inherited)
                    song.Add(Selection, "可选演唱版本缺失",
                        $"核对 {e.AlternateAudioReferences.ElementAtOrDefault(i)} 和独立的翻唱补丁。可先试听主唱版本。", Locate(path, e.DatabasePath));
            }
            for (int i = 0; i < e.VideoReferences.Count; i++)
            {
                var path = e.VideoPaths.ElementAtOrDefault(i);
                if (e.VideoAvailability.ElementAtOrDefault(i) && (!inherited || File.Exists(path)))
                    Check(song, path, "视频");
                else if (!inherited)
                    song.Add(Selection, "指定的视频找不到", $"检查 {e.VideoReferences[i]}，确认下载了完整视频资源。", Locate(path, e.DatabasePath));
            }

            var available = e.Difficulties.Any(d => d.ScriptExists);
            if (!available && (!inherited || e.Format == SongFormat.AdditionalDifficulty))
                song.Add(Selection | Visibility, "没有可用谱面", "确认安装的是完整曲包，核对 difficulty 的有效长度和 DSC 路径。",
                    Locate(e.DatabasePath, e.NewClassicsDatabasePath));
            foreach (var d in e.Difficulties.Where(d => !d.IsAvailableFromGame && !d.UsesInheritedScript))
            {
                if (d.ScriptExists)
                    Check(song, d.ScriptPath, d.DisplayName + " 谱面");
                else if ((!inherited || d.IsDeclaredByNewClassicsDatabase) &&
                    (!String.IsNullOrWhiteSpace(d.ScriptReference) ||
                        d.HasDeclaredLegacyLength && !SongCatalogService.HasLocalChartForDifficulty(e, d)))
                    song.Add(Selection, "缺少 " + d.DisplayName + " 谱面",
                        "核对 script_file_name 和实际 DSC。其他难度仍可能可用。",
                        Locate(d.ScriptPath, d.IsDeclaredByNewClassicsDatabase ? e.NewClassicsDatabasePath : e.DatabasePath));
            }

            if (!ParseSeconds(e.PreviewStart, out _) || !ParseSeconds(e.PreviewLength, out _))
                song.Add(Selection, "选歌试听时间无效", "检查 sabi.start_time 和 sabi.play_time，时间应为非负秒数。", e.DatabasePath);
        }

        private static string Locate(string path, string fallback) =>
            !String.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) ? path : fallback ?? "";

        internal static bool ParseSeconds(string value, out double seconds)
        {
            seconds = 0;
            return String.IsNullOrWhiteSpace(value) ||
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) &&
                double.IsFinite(seconds) && seconds >= 0 && seconds < 86400;
        }

        private void Check(LibrarySong song, string path, string label)
        {
            if (String.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                return;
            if (!cache.TryGetValue(path, out var reason))
            {
                reason = InspectHeader(path);
                cache[path] = reason;
            }
            if (reason != null)
                song.Add(Selection, label + "需复核", reason, path);
        }

        internal static string InspectHeader(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
                if (stream.Length == 0)
                    return "文件为 0 字节。请重新获取完整包并检查解压结果。";
                Span<byte> data = stackalloc byte[128];
                var read = stream.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
                data = data[..read];
                switch (Path.GetExtension(path).ToLowerInvariant())
                {
                    case ".ogg":
                    case ".oga":
                        if (read < 28 || !data[..4].SequenceEqual("OggS"u8) || data[4] != 0)
                            return "Ogg 文件头不完整或格式与扩展名不符。请核对源文件。";
                        var begin = 27 + data[26];
                        if (begin + 7 <= read && (data[begin] != 1 || !data.Slice(begin + 1, 6).SequenceEqual("vorbis"u8)))
                            return "不是可识别的 Vorbis 音轨。请核对作者说明及实际编码。";
                        if (begin + 30 > stream.Length)
                            return "Vorbis 标识头不完整。请检查下载是否中断。";
                        if (HasEmptyOggTail(stream, data))
                            return "Ogg 末尾至少 64 KiB 全为零，可能是下载或解压不完整。请用深度检查核对页校验。";
                        break;
                    case ".wav":
                        if (read < 12 || !data[..4].SequenceEqual("RIFF"u8) ||
                            !data.Slice(8, 4).SequenceEqual("WAVE"u8) ||
                            BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4)) + 8L > stream.Length)
                            return "WAV 头或文件长度异常。请重新获取完整音频。";
                        break;
                    case ".dsc":
                        if (read < 8)
                            return "谱面太短，缺少可读取的指令。请检查 DSC 是否完整。";
                        var signature = BinaryPrimitives.ReadUInt32LittleEndian(data);
                        if (signature is not (0x12020220 or 0x43535650 or 0x25061313) && !ModClassifier.IsFutureToneSignature(signature))
                            return "谱面头与已知格式不符。核对游戏版本、所需玩法插件和原始文件。";
                        break;
                    case ".mp4":
                        if (read < 12 || Encoding.ASCII.GetString(data.Slice(4, 4)) is not ("ftyp" or "moov" or "free" or "mdat" or "wide"))
                            return "未识别到常见 MP4 文件头。请核对视频是否完整。";
                        break;
                    case ".usm":
                        if (read < 8 || !data[..4].SequenceEqual("CRID"u8))
                            return "未识别到 USM 文件头。请核对视频是否完整。";
                        break;
                }
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return "文件已移动或无法读取，请检查权限并刷新曲库。";
            }
        }

        private static bool HasEmptyOggTail(FileStream stream, Span<byte> sample)
        {
            // A complete Ogg page is at most 27 + 255 + 255*255 bytes.
            // Only read the larger tail if the short probe contains no data.
            const int limit = 65536;
            if (stream.Length < limit)
                return false;
            stream.Seek(-sample.Length, SeekOrigin.End);
            if (!ReadZeros(stream, sample, sample.Length))
                return false;
            stream.Seek(-limit, SeekOrigin.End);
            return ReadZeros(stream, stackalloc byte[4096], limit);

            static bool ReadZeros(Stream input, Span<byte> buffer, int count)
            {
                while (count > 0)
                {
                    var read = input.Read(buffer[..Math.Min(count, buffer.Length)]);
                    if (read == 0)
                        return false;
                    foreach (var b in buffer[..read])
                        if (b != 0)
                            return false;
                    count -= read;
                }
                return true;
            }
        }

        internal static void VerifyAudio(IReadOnlyList<LibrarySong> songs, CancellationToken token, IProgress<string> progress)
        {
            var candidates = songs.Where(s => s.Audio.Count > 0).ToArray();
            var completed = 0;
            var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 3 };
            progress?.Report($"正在静音检查选歌片段  0 / {candidates.Length}");
            // Each worker owns a different row, including all of its vocal
            // variants. Keep I/O and working set bounded on large libraries.
            Parallel.ForEach(candidates, options, () => new float[4096], (song, _, buffer) =>
            {
                token.ThrowIfCancellationRequested();
                var e = song.Entry;
                if (!ParseSeconds(e.PreviewStart, out var start))
                    start = 0;
                if (!ParseSeconds(e.PreviewLength, out var length))
                    length = 0;
                foreach (var file in song.Audio)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var reader = new PreviewDecoder(file, token);
                        if (start >= reader.Duration.TotalSeconds)
                        {
                            song.Add(Selection, "选歌试听起点超出音频",
                                $"{file.Label} 长 {reader.Duration.TotalSeconds:0.##} 秒，试听起点（sabi.start_time）为 {start:0.##} 秒。请核对数据库与音频版本。", e.DatabasePath);
                            // Check file integrity and decode its beginning too.
                        }
                        else if (length > 0 && start + length > reader.Duration.TotalSeconds + 0.25)
                            song.Add(Selection, "选歌片段超出音频结尾", $"核对 {file.Label} 的时长及试听片段长度（sabi.play_time）。", e.DatabasePath);
                        if (start > 0 && start < reader.Duration.TotalSeconds)
                            reader.Seek(TimeSpan.FromSeconds(start));
                        // A bounded sample at the menu cue catches data that has
                        // a valid-looking header but cannot actually be decoded.
                        var left = Math.Min(192000, reader.WaveFormat.SampleRate) * reader.WaveFormat.Channels;
                        var total = 0;
                        while (left > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            var n = reader.Read(buffer, 0, Math.Min(buffer.Length, left));
                            if (n == 0)
                                break;
                            total += n;
                            left -= n;
                        }
                        if (total == 0)
                            throw new InvalidDataException();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        var detail = ex is InvalidDataException ? UserErrorMessage.From(ex) : "核对文件完整性、编码和试听起点。";
                        song.Add(Selection, "选歌片段无法解码", $"无法读取 {file.Label}。{detail}", file.Path, audioFailure: true);
                    }
                }
                var count = Interlocked.Increment(ref completed);
                if (count % 10 == 0 || count == candidates.Length)
                    progress?.Report($"正在静音检查选歌片段  {count} / {candidates.Length}");
                return buffer;
            }, _ => { });
        }
    }
}
