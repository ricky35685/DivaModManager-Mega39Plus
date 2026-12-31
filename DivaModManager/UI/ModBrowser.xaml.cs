using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;

namespace DivaModManager.UI
{
    public partial class ModBrowser : UserControl
    {
        private CancellationTokenSource request;
        private bool ready, updating, closed, needsReload = true;
        private int targetPage = 1, pageCount = 1, imageIndex;
        private string query = "";
        private bool enlarged;
        private TypeFilter? categoryType;
        private IReadOnlyList<GameBananaCategory> categories = Array.Empty<GameBananaCategory>();

        // Set before Loaded. Each tab owns its search, request and image position.
        public bool UseArchive { get; set; }
        internal GameBananaFeed BananaFeed { get; set; } = FeedGenerator.Browser;
        internal DivaArchiveFeed ArchiveFeed { get; set; } = DMAFeedGenerator.Browser;
        private ModListing Listing => Detail.DataContext as ModListing;
        private MainWindow Host => (MainWindow)Window.GetWindow(this);

        public ModBrowser()
        {
            InitializeComponent();
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible)
                    ActivatePage();
                else
                    PauseLoading();
            };
        }

        private void Browser_Loaded(object sender, RoutedEventArgs e) => ActivatePage();
        private void Browser_Unloaded(object sender, RoutedEventArgs e) => PauseLoading();

        private void PauseLoading()
        {
            needsReload |= request != null;
            request?.Cancel();
        }

        private static string[] Labels<T>() where T : struct, Enum =>
            Enum.GetValues<T>().Select(value => ModDisplay.Label(value)).ToArray();

        internal void ActivatePage()
        {
            if (!IsLoaded || !IsVisible || closed)
                return;
            if (!ready)
            {
                Sort.ItemsSource = UseArchive ? Labels<DMAFeedSort>() : Labels<FeedFilter>();
                Sort.SelectedIndex = UseArchive ? 0 : (int)FeedFilter.Recent;
                Kind.ItemsSource = UseArchive ? Labels<DMAFeedFilter>() : Labels<TypeFilter>();
                Kind.SelectedIndex = 0;
                Category.Visibility = Subcategory.Visibility = Sensitive.Visibility =
                    UseArchive ? Visibility.Collapsed : Visibility.Visible;
                Hint.Text = UseArchive ? "搜索 Diva 云盘" : "搜索 GameBanana";
                Visit.Content = UseArchive ? "访问 Diva 云盘 ↗" : "访问 GameBanana ↗";
                PageSize.ItemsSource = new[] { 10, 20, 30, 40, 50 };
                PageSize.SelectedIndex = 1;
                ready = true;
            }
            if (!needsReload || (request != null && !request.IsCancellationRequested))
                return;
            _ = LoadAsync(targetPage);
        }

        internal void Stop()
        {
            closed = true;
            request?.Cancel();
        }

        private static GameBananaCategory All(string label) => new() { Name = label };

        private void UpdateSubcategories(int? keep = null)
        {
            var parent = Category.SelectedItem as GameBananaCategory;
            var children = parent?.ID is int id
                ? categories.Where(c => c.RootID == id).OrderBy(c => c.ID).ToArray()
                : Array.Empty<GameBananaCategory>();
            Subcategory.ItemsSource = new[] { All("全部子类") }.Concat(children).ToArray();
            Subcategory.SelectedIndex = 1 + Array.FindIndex(children, c => c.ID == keep);
            Subcategory.IsEnabled = children.Length > 0;
        }

        private async Task EnsureCategoriesAsync(TypeFilter type, CancellationToken token)
        {
            if (type == categoryType)
                return;
            var parent = (Category.SelectedItem as GameBananaCategory)?.ID;
            var child = (Subcategory.SelectedItem as GameBananaCategory)?.ID;
            IReadOnlyList<GameBananaCategory> data;
            try
            {
                data = await BananaFeed.GetCategoriesAsync(GameFilter.MMP, type, token);
                token.ThrowIfCancellationRequested();
                categoryType = type;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Global.logger?.WriteLine($"分类暂时不可用，仍可浏览全部作品。{UserErrorMessage.From(ex)}", LoggerType.Warning);
                data = Array.Empty<GameBananaCategory>();
            }
            updating = true;
            try
            {
                categories = data;
                var roots = data.Where(c => c.RootID is 0 or null).OrderBy(c => c.ID).ToArray();
                Category.ItemsSource = new[] { All("全部分类") }.Concat(roots).ToArray();
                Category.SelectedIndex = String.IsNullOrWhiteSpace(query) ? 1 + Array.FindIndex(roots, c => c.ID == parent) : 0;
                Category.IsEnabled = roots.Length > 0;
                UpdateSubcategories(child);
            }
            finally { updating = false; }
        }

        private async Task LoadAsync(int target)
        {
            if (!ready || !IsVisible || closed || updating)
                return;
            request?.Cancel();
            using var current = new CancellationTokenSource();
            request = current;
            targetPage = target;
            var token = current.Token;
            needsReload = true;
            Loading.Visibility = Feedback.Visibility = Visibility.Visible;
            Status.Text = "正在读取模组目录…";
            Retry.Visibility = Visibility.Collapsed;
            Viewport.Visibility = Visibility.Collapsed;
            Pages.IsEnabled = false;
            ResultSummary.Text = "";
            int limit = (int)PageSize.SelectedItem;
            try
            {
                double pages;
                ModListing[] items;
                if (UseArchive)
                {
                    var result = await ArchiveFeed.GetAsync(target, (DMAFeedSort)Sort.SelectedIndex,
                        (DMAFeedFilter)Kind.SelectedIndex, query, limit, token);
                    token.ThrowIfCancellationRequested();
                    pages = result.TotalPages;
                    items = await Task.Run(() => result.Posts.Where(item => item != null)
                        .Select(item => new ModListing(item)).ToArray(), token);
                }
                else
                {
                    var type = (TypeFilter)Kind.SelectedIndex;
                    await EnsureCategoriesAsync(type, token);
                    token.ThrowIfCancellationRequested();
                    var result = await BananaFeed.GetAsync(target, GameFilter.MMP, type, (FeedFilter)Sort.SelectedIndex,
                        Category.SelectedItem as GameBananaCategory, Subcategory.SelectedItem as GameBananaCategory,
                        limit, Sensitive.IsChecked == true, String.IsNullOrWhiteSpace(query) ? null : query, token);
                    token.ThrowIfCancellationRequested();
                    pages = result.TotalPages;
                    items = await Task.Run(() => result.Records.Where(item => item != null)
                        .Select(item => new ModListing(item)).ToArray(), token);
                }
                token.ThrowIfCancellationRequested();
                int total = Double.IsFinite(pages) ? (int)Math.Clamp(pages, 1, 100000) : 1;
                if (target > total)
                {
                    await LoadAsync(total);
                    return;
                }
                ShowPage(items, target, total);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (request != current || token.IsCancellationRequested)
                    return;
                Status.Text = "未能加载模组目录。\n" + UserErrorMessage.From(error);
                Retry.Visibility = Visibility.Visible;
                updating = true;
                try { PagePicker.SelectedItem = target; }
                finally { updating = false; }
                Previous.IsEnabled = target > 1;
                Next.IsEnabled = target < pageCount;
            }
            finally
            {
                if (request == current)
                {
                    request = null;
                    Loading.Visibility = Visibility.Collapsed;
                    Pages.IsEnabled = true;
                }
            }
        }

        internal void ShowPage(ModListing[] items, int target, int total)
        {
            updating = true;
            try
            {
                targetPage = target;
                pageCount = total;
                needsReload = false;
                Loading.Visibility = Visibility.Collapsed;
                Pages.IsEnabled = true;
                Results.ItemsSource = items;
                Viewport.ScrollToTop();
                Viewport.Visibility = items.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                Feedback.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (items.Length == 0)
                {
                    Status.Text = total > 1 ? "本页没有符合条件的模组，可以试试其他页。" : "没有找到匹配的模组，请更换关键词或筛选条件。";
                    Retry.Visibility = Visibility.Collapsed;
                }
                ResultSummary.Text = $"本页 {items.Length} 项";
                PagePicker.ItemsSource = Enumerable.Range(1, total).ToArray();
                PagePicker.SelectedItem = target;
                PageCount.Text = $"共 {total} 页";
                Previous.IsEnabled = target > 1;
                Next.IsEnabled = target < total;
            }
            finally { updating = false; }
        }

        private void Category_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!ready || updating)
                return;
            updating = true;
            try
            {
                query = "";
                Search.Clear();
                UpdateSubcategories();
            }
            finally { updating = false; }
            _ = LoadAsync(1);
        }

        private void Filter_Changed(object sender, RoutedEventArgs e)
        {
            if (!ready || updating)
                return;
            if (!UseArchive && sender == Kind)
            {
                categoryType = null;
                updating = true;
                try { Category.SelectedIndex = 0; Subcategory.SelectedIndex = 0; }
                finally { updating = false; }
            }
            _ = LoadAsync(1);
        }

        private void Page_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (ready && !updating && PagePicker.SelectedItem is int number && targetPage != number)
                _ = LoadAsync(number);
        }

        private void Previous_Click(object sender, RoutedEventArgs e) => _ = LoadAsync(Math.Max(1, targetPage - 1));
        private void Next_Click(object sender, RoutedEventArgs e) => _ = LoadAsync(Math.Min(pageCount, targetPage + 1));

        private void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (UseArchive)
                ArchiveFeed.Clear();
            else
            {
                BananaFeed.Clear();
                categoryType = null;
            }
            _ = LoadAsync(targetPage);
        }

        private void Search_Changed(object sender, TextChangedEventArgs e)
        {
            if (Hint == null)
                return;
            Hint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Reset.Visibility = Search.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Search_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Search_Click(sender, e);
            }
        }

        private void Search_Click(object sender, RoutedEventArgs e)
        {
            query = Search.Text.Trim();
            if (!UseArchive && query.Length > 0)
            {
                // The GameBanana ByName endpoint does not apply category filters.
                updating = true;
                try { Category.SelectedIndex = 0; UpdateSubcategories(); }
                finally { updating = false; }
            }
            _ = LoadAsync(1);
        }

        private void Clear_Click(object sender, RoutedEventArgs e)
        {
            Search.Clear();
            Search.Focus();
            if (query.Length == 0)
                return;
            query = "";
            _ = LoadAsync(1);
        }

        private void Browser_KeyDown(object sender, KeyEventArgs e)
        {
            if (Listing != null)
            {
                if (e.Key == Key.Escape)
                    Back_Click(sender, e);
                else if (e.Key == Key.Left && Listing.Images.Count > 1)
                    PrevImage_Click(sender, e);
                else if (e.Key == Key.Right && Listing.Images.Count > 1)
                    NextImage_Click(sender, e);
                else return;
            }
            else if (e.Key == Key.F5)
                Refresh_Click(sender, e);
            else if (e.Key == Key.Escape && Search.IsKeyboardFocusWithin)
                Clear_Click(sender, e);
            else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                Search.Focus();
                Search.SelectAll();
            }
            else return;
            e.Handled = true;
        }

        private void ResizeCards(object sender, SizeChangedEventArgs e)
        {
            if (sender is UniformGrid cards)
            {
                int columns = Math.Max(1, (int)(e.NewSize.Width / 288));
                if (cards.Columns != columns) cards.Columns = columns;
            }
        }

        private void RoundThumbnail(object sender, SizeChangedEventArgs e)
        {
            // Keep the lower edge flush with the card while rounding the top of the image.
            const double radius = 10;
            ((Grid)sender).Clip = new System.Windows.Media.RectangleGeometry(
                new Rect(0, 0, e.NewSize.Width, e.NewSize.Height + radius), radius, radius);
        }

        private void Visit_Click(object sender, RoutedEventArgs e) =>
            DisplayLinks.Open(Listing?.Page ?? new Uri(UseArchive
                ? "https://divamodarchive.com/" : "https://gamebanana.com/games/16522"));

        private async void Action_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: ModListing listing } || Host is not MainWindow main)
                return;
            if (listing.PackId != 0)
            {
                main.ShowSongPacks(listing.PackId);
                return;
            }
            if (!listing.HasDownload)
            {
                DisplayLinks.Open(listing.Page);
                return;
            }
            var downloader = new ModDownloader();
            await main.RunExclusiveAsync(() => listing.Banana is GameBananaRecord record
                ? downloader.BrowserDownloadAsync(MainWindow.GameKey, record)
                : downloader.DMABrowserDownloadAsync(MainWindow.GameKey, listing.Archive));
        }

        private void ShowListing(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { DataContext: ModListing listing })
                return;
            if (listing.Warning != null && ManagerPrompt.Show(Host,
                $"该条目已标记为“{listing.Warning}”。要继续查看详情吗？", "查看模组",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            Detail.DataContext = listing;
            Overview.Visibility = Visibility.Collapsed;
            Detail.Visibility = Visibility.Visible;
            Back.Focus();
            PageButton.Visibility = (listing.PackId != 0 || listing.HasDownload) && DisplayLinks.IsWeb(listing.Page)
                ? Visibility.Visible : Visibility.Collapsed;
            Description.Document = new FlowDocument(DisplayLinks.Paragraph(
                String.IsNullOrWhiteSpace(listing.Description) ? "作者没有提供详细说明。" : listing.Description))
                { TextAlignment = TextAlignment.Left, PagePadding = new Thickness(0) };
            Description.ScrollToHome();
            imageIndex = 0;
            SetGallery(false);
        }

        private void SetGallery(bool zoom)
        {
            enlarged = zoom;
            bool hasImages = Listing.Images.Count > 0;
            Back.Content = zoom ? "返回详情" : "返回列表";
            Gallery.Visibility = hasImages ? Visibility.Visible : Visibility.Collapsed;
            Notes.Visibility = zoom ? Visibility.Collapsed : Visibility.Visible;
            Notes.Margin = new Thickness(hasImages ? 24 : 0, 0, 0, 0);
            Grid.SetColumn(Notes, hasImages ? 1 : 0);
            Grid.SetColumnSpan(Notes, hasImages ? 1 : 2);
            Grid.SetColumnSpan(Gallery, zoom ? 2 : 1);
            if (hasImages)
                ShowImage();
        }

        private void ShowImage()
        {
            var images = Listing.Images;
            var current = images[imageIndex];
            Picture.Address = current.Image;
            ImageLabel.Text = $"{imageIndex + 1} / {images.Count}    {current.Caption}";
            ImageLabel.ToolTip = current.Caption;
            PrevImage.IsEnabled = NextImage.IsEnabled = images.Count > 1;
        }

        private void PrevImage_Click(object sender, RoutedEventArgs e)
        {
            imageIndex = (imageIndex + Listing.Images.Count - 1) % Listing.Images.Count;
            ShowImage();
        }

        private void NextImage_Click(object sender, RoutedEventArgs e)
        {
            imageIndex = (imageIndex + 1) % Listing.Images.Count;
            ShowImage();
        }

        private void Zoom_Click(object sender, MouseButtonEventArgs e) => SetGallery(!enlarged);

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (enlarged)
            {
                SetGallery(false);
                return;
            }
            Picture.Address = null;
            Detail.Visibility = Visibility.Collapsed;
            Detail.DataContext = null;
            Overview.Visibility = Visibility.Visible;
            Viewport.Focus();
        }
    }
}
