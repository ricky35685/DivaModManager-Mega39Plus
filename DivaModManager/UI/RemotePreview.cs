using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace DivaModManager.UI
{
    // Decoded thumbnails are reusable across both feeds. The cache is bounded by
    // decoded pixels, not the size of the compressed HTTP response.
    public sealed class RemotePreview : Image
    {
        internal const int MaxBytes = 12 * 1024 * 1024;
        private const long PixelBudget = 10_000_000;
        private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(18) };
        private static readonly SemaphoreSlim Transfers = new(4);
        private static readonly Dictionary<(Uri, int), BitmapSource> Cache = new();
        private static readonly Queue<(Uri, int)> Order = new();
        private static long pixels;
        private CancellationTokenSource request;

        public static readonly DependencyProperty AddressProperty = DependencyProperty.Register(
            nameof(Address), typeof(Uri), typeof(RemotePreview), new PropertyMetadata(null,
                (sender, _) => ((RemotePreview)sender).Refresh()));
        public Uri Address { get => (Uri)GetValue(AddressProperty); set => SetValue(AddressProperty, value); }
        public int DecodeWidth { get; set; } = 480;

        public RemotePreview()
        {
            IsVisibleChanged += (_, _) => Refresh();
            Unloaded += (_, _) => { request?.Cancel(); Source = null; };
        }

        private async void Refresh()
        {
            request?.Cancel();
            Source = null;
            var uri = Address;
            if (!IsVisible || !DisplayLinks.IsWeb(uri))
                return;
            using var current = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            request = current;
            try
            {
                var image = await LoadAsync(uri, DecodeWidth, current.Token);
                if (request == current && !current.IsCancellationRequested)
                    Source = image;
            }
            catch (OperationCanceledException) { }
            catch (Exception error) when (IsImageError(error))
            {
                // A missing or corrupt thumbnail leaves the localized placeholder in place.
            }
            finally
            {
                if (request == current) request = null;
            }
        }

        internal static bool IsImageError(Exception error) => ModLoader.IsConfigError(error) ||
            error is HttpRequestException or FormatException or InvalidOperationException or
                System.Runtime.InteropServices.COMException or OverflowException;

        internal static async Task<BitmapSource> LoadAsync(Uri address, int width, CancellationToken token)
        {
            if (!DisplayLinks.IsWeb(address))
                return null;
            var key = (address, width);
            lock (Cache)
                if (Cache.TryGetValue(key, out var existing))
                    return existing;
            await Transfers.WaitAsync(token).ConfigureAwait(false);
            try
            {
                lock (Cache)
                    if (Cache.TryGetValue(key, out var existing))
                        return existing;
                using var response = await Client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > MaxBytes)
                    throw new InvalidDataException("预览图文件过大。");
                using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var block = new byte[64 * 1024];
                int read;
                while ((read = await stream.ReadAsync(block, token).ConfigureAwait(false)) != 0)
                {
                    if (buffer.Length + read > MaxBytes)
                        throw new InvalidDataException("预览图超过大小限制。");
                    buffer.Write(block, 0, read);
                }
                token.ThrowIfCancellationRequested();
                var image = Decode(buffer, width);
                long size = (long)image.PixelWidth * image.PixelHeight;
                lock (Cache)
                {
                    if (Cache.TryGetValue(key, out var existing))
                        return existing;
                    while (Order.Count > 0 && (pixels + size > PixelBudget || Order.Count >= 96))
                    {
                        var oldest = Order.Dequeue();
                        var old = Cache[oldest];
                        pixels -= (long)old.PixelWidth * old.PixelHeight;
                        Cache.Remove(oldest);
                    }
                    Cache.Add(key, image);
                    Order.Enqueue(key);
                    pixels += size;
                }
                return image;
            }
            finally { Transfers.Release(); }
        }

        internal static BitmapSource Decode(Stream source, int width)
        {
            source.Position = 0;
            var decoder = BitmapDecoder.Create(source, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            var first = decoder.Frames[0];
            if (first.PixelWidth <= 0 || first.PixelHeight <= 0 || (long)first.PixelWidth * first.PixelHeight > 50_000_000L)
                throw new InvalidDataException("预览图尺寸无效或过大。");
            source.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (first.PixelWidth >= first.PixelHeight)
                image.DecodePixelWidth = Math.Min(width, first.PixelWidth);
            else
                image.DecodePixelHeight = Math.Min(width, first.PixelHeight);
            image.StreamSource = source;
            image.EndInit();
            image.Freeze();
            return image;
        }
    }
}
