using System.Text;
using DivaModManager.Audio;
using DivaModManager.SongPacks;
using NAudio.Wave;
using Xunit;

namespace DivaModManager.Tests;

public sealed class PreviewPlayerTests
{
    private static string Sample => Path.Combine(AppContext.BaseDirectory, "Fixtures", "calibration.ogg");
    private static PreviewAudioFile Audio => new(Path.GetDirectoryName(Sample)!, Sample, "Pulse");

    [Fact]
    public void VorbisReadsARealPulseAndSeeksBackWithoutAnAudioDevice()
    {
        using var decoder = new PreviewDecoder(Audio, default);
        Assert.Equal(1, decoder.WaveFormat.Channels);
        Assert.Equal(8000, decoder.WaveFormat.SampleRate);
        Assert.Equal(TimeSpan.FromSeconds(1), decoder.Duration);
        var samples = new float[4000];
        Assert.Equal(samples.Length, decoder.Read(samples, 0, samples.Length));
        Assert.Contains(samples, value => Math.Abs(value) > 0.001);
        Assert.Equal(TimeSpan.FromSeconds(0.5), decoder.Position);
        decoder.Seek(TimeSpan.FromSeconds(0.2));
        Assert.Equal(TimeSpan.FromSeconds(0.2), decoder.Position);
        Array.Clear(samples);
        Assert.Equal(2000, decoder.Read(samples, 0, 2000));
        Assert.Contains(samples, value => Math.Abs(value) > 0.001);
        decoder.Seek(TimeSpan.FromSeconds(-3));
        Assert.Equal(TimeSpan.Zero, decoder.Position);
        decoder.Seek(TimeSpan.FromMinutes(5));
        Assert.InRange(decoder.Position.TotalSeconds, 0.99, 1);
    }

    [Fact]
    public void ShortFinalPageNeverRequestsSamplesBeyondTheEnd()
    {
        using var decoder = new PreviewDecoder(Audio, default);
        var buffer = new float[4096];
        foreach (int start in new[] { 6000, 7999, 7, 7990, 0 })
        {
            decoder.Seek(TimeSpan.FromSeconds(start / 8000.0));
            var count = 0;
            int read;
            while ((read = decoder.Read(buffer, 0, buffer.Length)) > 0)
                count += read;
            Assert.InRange(count, 8000 - start, 8001 - start);
            Assert.Equal(0, decoder.Read(buffer, 0, buffer.Length));
        }
    }

    [Fact]
    public void CorruptPageAndTruncatedHeaderAreRejectedBeforeDecoding()
    {
        var data = File.ReadAllBytes(Sample);
        using var truncated = new MemoryStream(data[..68]);
        Assert.Throws<InvalidDataException>(() => VorbisContainer.Validate(truncated, default));
        data[^2] ^= 1;
        using var damaged = new MemoryStream(data);
        Assert.Throws<InvalidDataException>(() => VorbisContainer.Validate(damaged, default));
    }

    [Fact]
    public void SeekingToATrimmedLastVorbisPageCanReadToTheEnd()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "trimmed-end.ogg");
        using var decoder = new PreviewDecoder(new PreviewAudioFile(Path.GetDirectoryName(path)!, path, "End"), default);
        Assert.Equal(TimeSpan.FromSeconds(116), decoder.Duration);
        decoder.Seek(TimeSpan.FromSeconds(5));
        decoder.Seek(decoder.Duration - TimeSpan.FromSeconds(0.3));
        var buffer = new float[8192];
        int count, total = 0;
        while ((count = decoder.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += count;
            Assert.InRange(total, 0, 26462);
        }
        Assert.InRange(total, 26438, 26462);
        decoder.Seek(TimeSpan.FromSeconds(2));
        Assert.Equal(8192, decoder.Read(buffer, 0, buffer.Length));
    }

    [Fact]
    public void PcmWaveAlsoSupportsSeekingAndReleasesItsInput()
    {
        using var temp = new PackWorkspace();
        var path = Path.Combine(temp.Root, "silent.WAV");
        using (var writer = new WaveFileWriter(path, new WaveFormat(44100, 16, 2)))
            writer.Write(new byte[44100 * 4], 0, 44100 * 4);
        using (var decoder = new PreviewDecoder(new PreviewAudioFile(temp.Root, path, "PCM"), default))
        {
            Assert.Equal(TimeSpan.FromSeconds(1), decoder.Duration);
            Assert.Equal(2, decoder.WaveFormat.Channels);
            decoder.Seek(TimeSpan.FromSeconds(0.5));
            Assert.Equal(4410, decoder.Read(new float[4410], 0, 4410));
            Assert.Equal(0.55, decoder.Position.TotalSeconds, 3);
        }
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void FourChannelsMixBothStereoPairsAndKeepFrameAccurateSeeks()
    {
        using var temp = new PackWorkspace();
        var path = Path.Combine(temp.Root, "pairs.wav");
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(8000, 4)))
        {
            for (int i = 0; i < 8000; i++)
            {
                writer.WriteSample(i < 4000 ? 0.25f : -0.25f);
                writer.WriteSample(-0.75f);
                writer.WriteSample(0.5f);
                writer.WriteSample(-0.25f);
            }
        }
        using var decoder = new PreviewDecoder(new PreviewAudioFile(temp.Root, path, "Pairs"), default);
        Assert.Equal(2, decoder.WaveFormat.Channels);
        Assert.Equal(TimeSpan.FromSeconds(1), decoder.Duration);
        var buffer = Enumerable.Repeat(9f, 16004).ToArray();
        Assert.Equal(8000, decoder.Read(buffer, 1, 8001));
        Assert.Equal(9f, buffer[0]);
        Assert.Equal(0.375f, buffer[1]);
        Assert.Equal(-0.5f, buffer[8000]);
        Assert.Equal(9f, buffer[8001]);
        Assert.Equal(0.5, decoder.Position.TotalSeconds, 5);
        decoder.Seek(TimeSpan.FromSeconds(0.75));
        Assert.Equal(4000, decoder.Read(buffer, 0, buffer.Length));
        Assert.Equal(0.125f, buffer[0]);
        Assert.Equal(-0.5f, buffer[1]);
        Assert.Equal(0, decoder.Read(buffer, 0, 2));
        decoder.Seek(TimeSpan.Zero);
        Assert.Equal(16000, decoder.Read(buffer, 0, buffer.Length));
        Assert.Equal(0.375f, buffer[0]);
        Assert.Equal(0.125f, buffer[8000]);
    }

    [Fact]
    public async Task PauseSeekGainSwitchAndNaturalEndReleaseThePreviousOutput()
    {
        var devices = new List<TestOutput>();
        var player = new PreviewPlayer(() =>
        {
            var device = new TestOutput();
            devices.Add(device);
            return device;
        });
        player.Volume = 2;
        Assert.Equal(1, player.Volume);
        await player.PlayAsync(Audio);
        var first = Assert.Single(devices);
        Assert.Equal(PlaybackState.Playing, player.State);
        Assert.Equal(TimeSpan.FromSeconds(1), player.Duration);
        player.Volume = 0;
        Assert.All(first.NextBlock(), value => Assert.Equal((byte)0, value));
        player.TogglePause();
        Assert.Equal(PlaybackState.Paused, player.State);
        player.Seek(TimeSpan.FromSeconds(0.2));
        player.Volume = 0.75f;
        player.TogglePause();
        Assert.Equal(PlaybackState.Playing, player.State);
        Assert.Contains(first.NextBlock(), value => value != 0);
        await player.PlayAsync(Audio);
        Assert.True(first.Disposed);
        Assert.Equal(2, devices.Count);
        var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Changed += () => { if (player.Duration == TimeSpan.Zero) ended.TrySetResult(true); };
        devices[1].Finish(null);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(devices[1].Disposed);
        Assert.Equal(PlaybackState.Stopped, player.State);
        await player.StopAsync();
    }

    [Fact]
    public async Task PlaysFromMenuCueAndRejectsInvalidOffsetsWithoutDevicePlayback()
    {
        var outputs = new List<TestOutput>();
        var player = new PreviewPlayer(() => { outputs.Add(new TestOutput()); return outputs.Last(); });
        Exception? failure = null;
        player.Failed += ex => failure = ex;
        await player.PlayAsync(Audio, TimeSpan.FromSeconds(0.75), true);
        Assert.Equal(TimeSpan.FromSeconds(0.75), player.Position);
        Assert.True(Assert.Single(outputs).WasPlayed);
        await player.PlayAsync(Audio, TimeSpan.FromSeconds(5), true);
        Assert.True(Assert.Single(outputs).Disposed);
        Assert.IsType<ArgumentOutOfRangeException>(failure);
        Assert.Equal(PlaybackState.Stopped, player.State);
        await player.PlayAsync(Audio, TimeSpan.FromSeconds(4));
        Assert.Equal(TimeSpan.Zero, player.Position);
        Assert.Equal(PlaybackState.Playing, player.State);
        await player.StopAsync();
    }

    [Fact]
    public async Task CancellingAFileBeingOpenedNeverStartsSoundAndReleasesTheDevice()
    {
        using var proceed = new ManualResetEventSlim();
        var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new TestOutput();
        var player = new PreviewPlayer(() =>
        {
            arrived.TrySetResult(true);
            proceed.Wait(TimeSpan.FromSeconds(5));
            return device;
        });
        var play = player.PlayAsync(Audio);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(player.Loading);
        var stop = player.StopAsync();
        proceed.Set();
        await Task.WhenAll(play, stop);
        Assert.True(device.Disposed);
        Assert.False(device.WasPlayed);
        Assert.False(player.Loading);
        Assert.Equal(PlaybackState.Stopped, player.State);
    }

    [Theory]
    [InlineData("bad.ogg")]
    [InlineData("invalid.wav")]
    [InlineData("renamed.exe")]
    public async Task InvalidAudioDoesNotOpenTheDeviceOrHoldTheFile(string name)
    {
        using var temp = new PackWorkspace();
        var file = Path.Combine(temp.Root, name);
        File.WriteAllText(file, "not audio", Encoding.UTF8);
        var attempts = 0;
        var player = new PreviewPlayer(() => { attempts++; return new TestOutput(); });
        Exception? failure = null;
        player.Failed += ex => failure = ex;
        await player.PlayAsync(new PreviewAudioFile(temp.Root, file, "Test"));
        Assert.NotNull(failure);
        Assert.Equal(0, attempts);
        Assert.False(player.Loading);
        Assert.Equal(PlaybackState.Stopped, player.State);
        using var exclusive = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task DeviceLostOrDeviceUnavailableReportsAnErrorAndAllowsRetry()
    {
        var result = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = true;
        var device = new TestOutput();
        var player = new PreviewPlayer(() => fail ? throw new IOException("no device") : device);
        player.Failed += error => result.TrySetResult(error);
        await player.PlayAsync(Audio);
        Assert.Equal("no device", (await result.Task.WaitAsync(TimeSpan.FromSeconds(3))).Message);
        result = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        fail = false;
        await player.PlayAsync(Audio);
        device.Finish(new IOException("disconnected"));
        Assert.Equal("disconnected", (await result.Task.WaitAsync(TimeSpan.FromSeconds(3))).Message);
        Assert.True(device.Disposed);
        Assert.Equal(PlaybackState.Stopped, player.State);
    }

    private sealed class TestOutput : IWavePlayer
    {
        private IWaveProvider source = null!;
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;
        public PlaybackState PlaybackState { get; private set; }
        public WaveFormat OutputWaveFormat => source.WaveFormat;
        public bool WasPlayed { get; private set; }
        public bool Disposed { get; private set; }
        public float Volume { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public void Init(IWaveProvider waveProvider) => source = waveProvider;
        public void Play() { PlaybackState = PlaybackState.Playing; WasPlayed = true; }
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Stop() => Finish(null);
        public void Dispose() => Disposed = true;
        public void Finish(Exception? error)
        {
            PlaybackState = PlaybackState.Stopped;
            PlaybackStopped?.Invoke(this, new StoppedEventArgs(error));
        }
        public byte[] NextBlock()
        {
            var buffer = new byte[6000];
            Assert.Equal(buffer.Length, source.Read(buffer, 0, buffer.Length));
            return buffer;
        }
    }
}
