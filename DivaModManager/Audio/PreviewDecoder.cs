using System;
using System.IO;
using System.Threading;
using DivaModManager.SongPacks;
using NAudio.Wave;
using NVorbis;

namespace DivaModManager.Audio
{
    // Decode in small chunks on the audio thread. Keep seeks and reads mutually
    // exclusive; the UI reads a counter instead of touching the decoder.
    internal sealed class PreviewDecoder : ISampleProvider, IDisposable
    {
        private readonly object gate = new();
        private readonly Stream stream;
        private readonly VorbisReader vorbis;
        private readonly WaveFileReader wave;
        private readonly ISampleProvider samples;
        private readonly float[] fourChannelBuffer;
        private readonly long frames;
        private long position;

        internal PreviewDecoder(PreviewAudioFile file, CancellationToken token)
        {
            stream = file.Open(token);
            try
            {
                token.ThrowIfCancellationRequested();
                if (Path.GetExtension(file.Path).Equals(".wav", StringComparison.OrdinalIgnoreCase))
                {
                    wave = new WaveFileReader(stream);
                    samples = wave.ToSampleProvider();
                    WaveFormat = samples.WaveFormat;
                    frames = wave.Length / wave.WaveFormat.BlockAlign;
                }
                else
                {
                    VorbisContainer.Validate(stream, token);
                    vorbis = new VorbisReader(stream, false);
                    WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(vorbis.SampleRate, vorbis.Channels);
                    frames = vorbis.TotalFrames;
                }
                if (frames <= 0 || WaveFormat.Channels is not (1 or 2 or 4) || WaveFormat.SampleRate is < 8000 or > 192000 ||
                    frames > 24L * 3600 * WaveFormat.SampleRate)
                    throw new InvalidDataException("音频时长、采样率或声道数不受支持。");
                if (WaveFormat.Channels == 4)
                {
                    fourChannelBuffer = new float[8192];
                    WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(WaveFormat.SampleRate, 2);
                }
                Duration = TimeSpan.FromSeconds((double)frames / WaveFormat.SampleRate);
                token.ThrowIfCancellationRequested();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public WaveFormat WaveFormat { get; }
        internal TimeSpan Duration { get; }
        internal TimeSpan Position => TimeSpan.FromSeconds(
            (double)Math.Min(frames, Interlocked.Read(ref position)) / WaveFormat.SampleRate);

        public int Read(float[] buffer, int offset, int count)
        {
            lock (gate)
            {
                // Limit the device to complete frames up to the final granule.
                count = (int)Math.Min(count, Math.Max(0, frames - position) * WaveFormat.Channels);
                count -= count % WaveFormat.Channels;
                if (count == 0)
                    return 0;
                var read = fourChannelBuffer == null ? ReadSource(buffer, offset, count) : MixPairs(buffer, offset, count);
                Interlocked.Add(ref position, read / WaveFormat.Channels);
                return read;
            }
        }

        private int ReadSource(float[] buffer, int offset, int count) =>
            vorbis != null ? vorbis.ReadSamples(buffer, offset, count) : samples.Read(buffer, offset, count);

        // DIVA song stems can be two stereo pairs (vocals and backing).
        // Mix only in memory. All positions and requests are in output frames.
        private int MixPairs(float[] buffer, int offset, int count)
        {
            var input = fourChannelBuffer;
            var written = 0;
            while (written < count)
            {
                var n = ReadSource(input, 0, Math.Min(input.Length / 2, count - written) * 2);
                if (n == 0)
                    break;
                if (n % 4 != 0)
                    throw new InvalidDataException("四声道音频缺少完整采样帧。");
                for (int i = 0; i < n; i += 4)
                {
                    buffer[offset + written++] = 0.5f * (input[i] + input[i + 2]);
                    buffer[offset + written++] = 0.5f * (input[i + 1] + input[i + 3]);
                }
            }
            return written;
        }

        internal void Seek(TimeSpan time)
        {
            lock (gate)
            {
                var next = (long)(Math.Clamp(time.TotalSeconds, 0, Duration.TotalSeconds) * WaveFormat.SampleRate);
                next = Math.Min(next, frames - 1);
                if (vorbis != null)
                    vorbis.FramePosition = next;
                else
                    wave.Position = next * wave.WaveFormat.BlockAlign;
                Interlocked.Exchange(ref position, next);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                try
                {
                    vorbis?.Dispose();
                    wave?.Dispose();
                }
                finally { stream.Dispose(); }
            }
        }
    }
}
