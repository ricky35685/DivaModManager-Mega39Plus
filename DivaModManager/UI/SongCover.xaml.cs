using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DivaModManager.UI
{
    internal sealed record CoverPicture(BitmapSource Image, string Description);

    // Accessed from the window dispatcher. Decode on at most two workers.
    // Keep a bounded LRU of small, frozen images including unavailable rows.
    internal sealed class SongCoverLoader
    {
        private const int Limit = 160;
        private readonly Func<SongEntry, CancellationToken, SongArtworkPreview> read;
        private readonly CancellationTokenSource lifetime = new();
        private readonly SemaphoreSlim slots = new(2);
        private readonly LinkedList<SongEntry> recent = new();
        private readonly Dictionary<SongEntry, (LinkedListNode<SongEntry> Node, CoverPicture Cover)> cache = new();
        private Task stopping;

        internal SongCoverLoader(Func<SongEntry, CancellationToken, SongArtworkPreview> read) => this.read = read;

        internal async Task<CoverPicture> LoadAsync(SongEntry entry, CancellationToken row)
        {
            row.ThrowIfCancellationRequested();
            if (lifetime.IsCancellationRequested)
                return null;
            if (cache.TryGetValue(entry, out var hit))
            {
                recent.Remove(hit.Node);
                recent.AddFirst(hit.Node);
                return hit.Cover;
            }
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, row);
            var token = request.Token;
            await Task.Delay(75, token);
            token.ThrowIfCancellationRequested();
            await slots.WaitAsync(token);
            try
            {
                if (cache.TryGetValue(entry, out hit))
                    return hit.Cover;
                var cover = await Task.Run(() =>
                {
                    var p = read(entry, token);
                    token.ThrowIfCancellationRequested();
                    if (p?.IsAvailable != true)
                        return null;
                    using var stream = new MemoryStream(p.PngBytes);
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = stream;
                    bmp.EndInit();
                    bmp.Freeze();
                    return new CoverPicture(bmp, SongArtworkService.GetKindDisplayName(p.Kind) + "  ·  " + p.SourceDescription);
                }, token);
                token.ThrowIfCancellationRequested();
                if (cache.TryGetValue(entry, out hit))
                    return hit.Cover;
                if (recent.Count == Limit)
                {
                    cache.Remove(recent.Last.Value);
                    recent.RemoveLast();
                }
                cache.Add(entry, (recent.AddFirst(entry), cover));
                return cover;
            }
            finally { slots.Release(); }
        }

        internal Task StopAsync() => stopping ??= DrainAsync();

        private async Task DrainAsync()
        {
            lifetime.Cancel();
            // Wait for in-flight FARC reads before removing an archive workspace.
            await slots.WaitAsync();
            await slots.WaitAsync();
            cache.Clear();
            recent.Clear();
            lifetime.Dispose();
            slots.Dispose();
        }
    }

    public partial class SongCover : UserControl
    {
        private CancellationTokenSource pending;
        public SongCover() => InitializeComponent();

        private void OnLoaded(object sender, RoutedEventArgs e) => Refresh();
        private void OnRowChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsLoaded)
                Refresh();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            pending?.Cancel();
            Picture.Source = null;
            ToolTip = null;
        }

        private SongCoverLoader Loader => Window.GetWindow(this) switch
        {
            SongManagerWindow library => library.Covers,
            PackPlaylistWindow playlist => playlist.Covers,
            PackRepairWindow repair => repair.Covers,
            _ => null
        };

        private async void Refresh()
        {
            pending?.Cancel();
            Picture.Source = null;
            EmptyArt.Visibility = Visibility.Visible;
            ToolTip = "未找到可用的歌曲图片";
            if (DataContext is not SongEntry entry)
                return;
            var loader = Loader;
            if (loader == null)
                return;
            using var request = pending = new CancellationTokenSource();
            try
            {
                var cover = await loader.LoadAsync(entry, request.Token);
                if (request.IsCancellationRequested || pending != request || !IsLoaded || Loader != loader ||
                    DataContext != entry || cover == null)
                    return;
                Picture.Source = cover.Image;
                EmptyArt.Visibility = Visibility.Collapsed;
                var tip = new StackPanel { Width = 224 };
                tip.Children.Add(new Image { Source = cover.Image, MaxHeight = 126, Stretch = Stretch.Uniform });
                tip.Children.Add(new TextBlock
                {
                    Text = cover.Description, FontSize = 12, Margin = new Thickness(0, 5, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                });
                ToolTip = tip;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (pending == request && !request.IsCancellationRequested && Loader == loader)
                    ToolTip = "无法读取歌曲图片。" + UserErrorMessage.From(ex);
            }
            finally
            {
                if (pending == request)
                    pending = null;
            }
        }
    }
}
