using System;
using System.Threading;
using System.Threading.Tasks;
using DivaModManager.SongPacks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace DivaModManager.Audio
{
    // Owned by one UI control. Commands originate on the UI thread. File
    // preparation, device setup and decoder callbacks never run on that thread.
    internal sealed class PreviewPlayer
    {
        private readonly Func<IWavePlayer> createDevice;
        private CancellationTokenSource opening;
        private Task transition = Task.CompletedTask;
        private Output current;
        private float volume;

        internal PreviewPlayer(Func<IWavePlayer> factory = null)
        {
            createDevice = factory ?? (() => new WaveOutEvent { DesiredLatency = 120, NumberOfBuffers = 3 });
        }

        internal bool Loading => opening != null;
        internal PlaybackState State => current?.Device.PlaybackState ?? PlaybackState.Stopped;
        internal TimeSpan Position => current?.Decoder.Position ?? TimeSpan.Zero;
        internal TimeSpan Duration => current?.Decoder.Duration ?? TimeSpan.Zero;
        internal event Action Changed;
        internal event Action<Exception> Failed;

        // Use software gain. Never touch the endpoint or system-wide mixer.
        internal float Volume
        {
            get => volume;
            set
            {
                volume = Math.Clamp(value, 0f, 1f);
                if (current != null)
                    current.Gain.Volume = volume;
            }
        }

        internal Task PlayAsync(PreviewAudioFile file, TimeSpan? position = null, bool requirePosition = false)
        {
            var previous = StopAsync();
            var request = opening = new CancellationTokenSource();
            transition = OpenAsync(previous, file, request, position, requirePosition);
            Changed?.Invoke();
            return transition;
        }

        private async Task OpenAsync(Task previous, PreviewAudioFile file, CancellationTokenSource request,
            TimeSpan? position, bool requirePosition)
        {
            Output output = null;
            try
            {
                await previous;
                request.Token.ThrowIfCancellationRequested();
                output = await Task.Run(() => new Output(file, createDevice, request.Token, position, requirePosition), request.Token);
                request.Token.ThrowIfCancellationRequested();
                output.Gain.Volume = volume;
                output.Play();
                current = output;
                _ = WatchEndAsync(output);
                output = null;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!request.IsCancellationRequested)
                    Failed?.Invoke(error);
            }
            finally
            {
                if (output != null)
                    await output.CloseAsync();
                if (opening == request)
                {
                    opening = null;
                    Changed?.Invoke();
                }
                request.Dispose();
            }
        }

        private async Task WatchEndAsync(Output output)
        {
            var error = await output.Ended;
            if (current != output)
                return;
            await StopAsync();
            if (error != null)
                Failed?.Invoke(error);
        }

        internal void TogglePause()
        {
            if (State == PlaybackState.Playing)
                current.Device.Pause();
            else if (State == PlaybackState.Paused)
                current.Device.Play();
            Changed?.Invoke();
        }

        internal void Seek(TimeSpan position) => current?.Decoder.Seek(position);

        internal Task StopAsync()
        {
            opening?.Cancel();
            opening = null;
            if (current != null)
            {
                var output = current;
                current = null;
                transition = output.CloseAsync();
            }
            Changed?.Invoke();
            return transition;
        }

        private sealed class Output
        {
            private readonly TaskCompletionSource<Exception> stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private bool started;
            internal Task<Exception> Ended => stopped.Task;
            internal PreviewDecoder Decoder { get; }
            internal VolumeSampleProvider Gain { get; }
            internal IWavePlayer Device { get; }

            internal Output(PreviewAudioFile file, Func<IWavePlayer> createDevice, CancellationToken token,
                TimeSpan? position, bool requirePosition)
            {
                Decoder = new PreviewDecoder(file, token);
                try
                {
                    if (position.HasValue && position.Value > TimeSpan.Zero)
                    {
                        if (position.Value < Decoder.Duration)
                            Decoder.Seek(position.Value);
                        else if (requirePosition)
                            throw new ArgumentOutOfRangeException(nameof(position), "选歌试听起点超出音频时长。");
                    }
                    token.ThrowIfCancellationRequested();
                    Gain = new VolumeSampleProvider(Decoder) { Volume = 0 };
                    Device = createDevice();
                    Device.PlaybackStopped += Stopped;
                    Device.Init(Gain.ToWaveProvider16());
                }
                catch
                {
                    try { Device?.Dispose(); }
                    finally { Decoder.Dispose(); }
                    throw;
                }
            }

            internal void Play()
            {
                Device.Play();
                started = true;
            }

            private void Stopped(object sender, StoppedEventArgs args) => stopped.TrySetResult(args.Exception);

            internal async Task CloseAsync()
            {
                try
                {
                    if (started && !Ended.IsCompleted)
                    {
                        Device.Stop();
                        // WaveOut can still be reading while Stop returns.
                        await Ended.ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Global.logger?.WriteLine($"停止试听时音频设备返回错误。{UserErrorMessage.From(ex)}", LoggerType.Warning);
                }
                finally
                {
                    Device.PlaybackStopped -= Stopped;
                    try { Device.Dispose(); }
                    finally { Decoder.Dispose(); }
                }
            }
        }
    }
}
