using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    public partial class PackLinkWindow : Window
    {
        private enum Group { Review, Missing, Linked }

        private sealed class Choice(LocalSongPack local, PackLinkSuggestion match, Group group,
            string savedReason = null, PackLinkGap gap = null) : INotifyPropertyChanged
        {
            internal PackLinkSuggestion Match => match;
            internal LocalSongPack Local => local;
            internal Group Section => group;
            private SongPackRelease Page => match?.Release;
            private bool chosen;
            public bool Chosen
            {
                get => chosen;
                set
                {
                    if (group != Group.Review || chosen == value) return;
                    chosen = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Chosen)));
                }
            }
            public event PropertyChangedEventHandler PropertyChanged;
            public string Folder => local.Folder;
            public string Title => Page?.Title ?? "没有可靠候选";
            public string LocalInfo => $"{local.Version ?? "未填版本"}  ·  {local.Author ?? "未填作者"}";
            public string RemoteInfo => Page == null ? local.Name :
                $"{(String.IsNullOrWhiteSpace(Page.Version) ? "未填版本" : Page.Version)}  ·  {Page.Author ?? "未知作者"}";
            public string LocalHint => $"{Folder}\n{local.Name}\n{LocalInfo}";
            public string RemoteHint => $"{Title}\n{RemoteInfo}\n{Site}  {Date}";
            public string Date => Page == null ? "" : SongPackRelease.FormatDate(Page.Updated);
            public string Address => Page?.Page;
            public string Mirror => Page?.MirrorId is < 0 or > 0 ? PackPage.Url(Page.MirrorId) : null;
            public string Site => Page == null ? "" : Source(Page.Id);
            public string SecondSite => Mirror == null ? "" : Source(Page.MirrorId);
            private static string SiteName(int id) => id < 0 ? $"Diva 云盘 #{-id}" : $"香蕉网 #{id}";
            private static string Source(int id) => SiteName(id) + "  ↗";
            public string Label => Page == null ? $"{Folder} 尚无候选" : $"{Folder} 关联 {Title} {PackPage.Label(Page.Id)}";
            public string Reason => savedReason?.Split("  ·  ", 2)[0] ?? match?.Reason ?? gap?.Reason ?? "未找到";
            public string Evidence => savedReason?.Split("  ·  ", 2).ElementAtOrDefault(1) ?? match?.Evidence ?? gap?.Summary ?? "可以手动指定";
            public string Detail => match?.Proof?.Detail ?? savedReason ?? gap?.Detail ?? (Page == null ? "可在完整目录中搜索或粘贴发布页地址。" : Reason);
            public string Reference => gap?.Reference is < 0 or > 0 ? SiteName(gap.Reference) : "";
            public Visibility ReferenceVisibility => Show(Reference.Length > 0);
            public string Color => group == Group.Linked ? "#93EEDC" : match?.Proof?.Conflict != null ? "#FFAFA4" : "#FFD69B";
            public string Background => group == Group.Linked ? "#174A42" : match?.Proof?.Conflict != null ? "#5B3231" : "#4F3B21";
            public string PickText => Page == null ? "选发布页" : "改选";
            public Visibility PickVisibility => Show(group != Group.Linked);
            public Visibility LinkedVisibility => Show(group == Group.Linked);
            public Visibility CheckVisibility => Show(group == Group.Review);
            public Visibility PageVisibility => Show(Page != null);
            public Visibility MirrorVisibility => Show(Mirror != null);
            public Visibility DateVisibility => Show(Mirror == null);
            private string SearchText => field ??= String.Join("\n", LocalHint, RemoteHint, Reason, Evidence, Address, SecondSite, Mirror, Reference);
            internal bool Matches(PackQuery query) => query.Empty || Page?.MatchesId(query.PageId) == true ||
                query.PageId != 0 && query.PageId == gap?.Reference ||
                SearchText.Contains(query.Text, StringComparison.OrdinalIgnoreCase);
        }

        private readonly ObservableCollection<Choice> options = new();
        private readonly ICollectionView visible;
        private readonly Func<string, bool> openPage;
        private readonly SongPackSession session;
        private readonly CancellationTokenSource lifetime = new();
        private CancellationTokenSource lookup;
        private PackQuery query;
        private Group section;
        private bool changingChoices;
        internal PackLinkSuggestion[] Selected => options.Where(c => c.Chosen).Select(c => c.Match).ToArray();

        internal PackLinkWindow(Window owner, PackLinkReview review, SongPackSession session, Func<string, bool> open,
            IReadOnlySet<string> scope = null)
        {
            InitializeComponent();
            PreviewKeyDown += (_, args) =>
            {
                if (args.Key != Key.Escape || lookup == null) return;
                args.Handled = true;
                lookup.Cancel();
            };
            PackSearchInput.Attach(this, Query, Rows);
            Owner = owner;
            Width = Math.Min(Width, SystemParameters.WorkArea.Width - 24);
            Height = Math.Min(Height, SystemParameters.WorkArea.Height - 24);
            openPage = open;
            this.session = session;
            foreach (var m in review.Candidates)
            {
                var item = new Choice(m.Local, m, Group.Review);
                item.PropertyChanged += ChoiceChanged;
                options.Add(item);
            }
            foreach (var local in review.Missing)
                options.Add(new Choice(local, null, Group.Missing, gap: review.Gaps.GetValueOrDefault(local.Folder)));
            foreach (var m in review.Automatic)
                options.Add(new Choice(m.Local, m, Group.Linked));
            var added = review.Automatic.Select(m => m.Release.Id).ToHashSet();
            foreach (var row in session.Rows.Where(r => r.Local != null &&
                r.Preference.AutoLinkReason != null && !added.Contains(r.Id) &&
                (scope == null || scope.Contains(r.Local.Folder))))
            {
                var page = row.Release ?? new SongPackRelease { Id = row.Id, Title = "暂无发布页缓存" };
                options.Add(new Choice(row.Local, PackLinkSuggestion.Manual(row.Local, page), Group.Linked, row.Preference.AutoLinkReason));
            }

            Summary.Text = review.Total == 0 ? $"已保存 {options.Count} 个自动关联" :
                $"本次检查 {review.Total} 个目录   ·   新增自动关联 {added.Count} 个";
            PvNote.Text = review.Notice;
            visible = CollectionViewSource.GetDefaultView(options);
            visible.Filter = o => o is Choice c && c.Section == section &&
                (OnlySelected.IsChecked != true || c.Chosen) && c.Matches(query);
            Rows.ItemsSource = visible;
            Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
            SelectGroup(review.ToReview > 0 ? Group.Review : review.Missing.Length > 0 ? Group.Missing : Group.Linked);
        }

        private static Visibility Show(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

        private void SelectGroup(Group value)
        {
            section = value;
            OnlySelected.IsChecked = false;
            Query.Clear();
            ReviewTab.Style = (Style)FindResource(section == Group.Review ? "Primary" : typeof(Button));
            MissingTab.Style = (Style)FindResource(section == Group.Missing ? "Primary" : typeof(Button));
            LinkedTab.Style = (Style)FindResource(section == Group.Linked ? "Primary" : typeof(Button));
            UpdateList();
            if (!visible.IsEmpty)
                Rows.ScrollIntoView(Rows.Items[0]);
        }

        private void Tab_Click(object sender, RoutedEventArgs e) =>
            SelectGroup(sender == MissingTab ? Group.Missing : sender == LinkedTab ? Group.Linked : Group.Review);

        private void UpdateList(bool refresh = true)
        {
            if (visible == null) return;
            if (refresh)
            {
                query = new PackQuery(Query.Text);
                visible.Refresh();
            }
            int Count(Group g) => options.Where(c => c.Section == g).DistinctBy(c => c.Folder, StringComparer.OrdinalIgnoreCase).Count();
            var unconfirmed = Count(Group.Review);
            var missing = Count(Group.Missing);
            ReviewTab.Content = $"待确认  {unconfirmed}";
            MissingTab.Content = $"无候选  {missing}";
            LinkedTab.Content = $"已自动关联  {Count(Group.Linked)}";
            var checkedCount = options.Count(c => c.Chosen);
            var recommended = Recommendations().Length;
            Empty.Visibility = Show(visible.IsEmpty);
            EmptyHeading.Text = !query.Empty || OnlySelected.IsChecked == true ? "没有符合筛选条件的项目" :
                section == Group.Linked ? "暂时没有自动关联记录" : section == Group.Missing ? "所有目录都找到了候选" : "没有待确认的候选";
            EmptyHint.Text = !query.Empty ? "可以清空搜索后再试。" : "可切换上方分类查看其他匹配结果。";
            Placeholder.Visibility = Show(query.Empty);
            ClearQuery.Visibility = Show(!query.Empty);
            OnlySelected.Visibility = ClearButton.Visibility = Show(section == Group.Review);
            SuggestButton.Visibility = Show(section == Group.Review && recommended > 0);
            SuggestButton.Content = $"勾选名称和作者一致项  {recommended}";
            ClearButton.IsEnabled = Confirm.IsEnabled = section == Group.Review && checkedCount > 0;
            Confirm.Visibility = Show(section == Group.Review && unconfirmed > 0);
            Confirm.Content = HiddenChoices ? $"核对勾选  {checkedCount} 个" : $"确认关联  {checkedCount} 个";
            Later.Content = checkedCount > 0 ? "放弃勾选" : unconfirmed + missing == 0 ? "完成" : "稍后核对";
            Hint.Text = section switch
            {
                Group.Linked => "这些关联已保存，未改动文件和版本。如需解除，可在“已安装”中选择对应目录。",
                Group.Missing => "可手动选择发布页，找不到合适的来源时可留空。",
                _ when HiddenChoices => $"共勾选 {checkedCount} 个目录，部分已被筛选隐藏。请先核对全部勾选项。",
                _ => $"已勾选 {checkedCount} 个目录。确认后仅保存关联，不会下载或更改本地版本。"
            };
        }

        private void Choose(Choice current)
        {
            foreach (var row in options.Where(c => c != current && c.Chosen &&
                (c.Folder.Equals(current.Folder, StringComparison.OrdinalIgnoreCase) || c.Match.Release.Id == current.Match.Release.Id)))
                row.Chosen = false;
            current.Chosen = true;
        }

        // UI Automation can toggle IsChecked without raising Button.Click.
        // Enforce exclusivity on the underlying value for every input method.
        private void ChoiceChanged(object sender, PropertyChangedEventArgs e)
        {
            if (changingChoices) return;
            changingChoices = true;
            try
            {
                if (sender is Choice { Chosen: true } current)
                    Choose(current);
            }
            finally { changingChoices = false; }
            UpdateList(refresh: OnlySelected.IsChecked == true);
        }

        private bool HiddenChoices => options.Any(c => c.Chosen && !c.Matches(query));

        private Choice[] Recommendations()
        {
            var chosen = options.Where(c => c.Chosen).ToArray();
            return visible.Cast<Choice>().Where(c => c.Match?.Recommended == true &&
                !chosen.Any(s => s.Folder.Equals(c.Folder, StringComparison.OrdinalIgnoreCase) ||
                    s.Match.Release.Id == c.Match.Release.Id)).ToArray();
        }

        private void Suggest_Click(object sender, RoutedEventArgs e)
        {
            changingChoices = true;
            try
            {
                foreach (var c in Recommendations())
                    Choose(c);
            }
            finally { changingChoices = false; }
            UpdateList(refresh: false);
        }

        private async void Pick_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: Choice source } || source.Section == Group.Linked)
                return;
            var choices = session.Rows.Where(SongPackSession.AvailableForLink).OrderBy(r => r.Title)
                .Select(r => new PackOption(r.Title, $"{r.Author}   ·   {PackPage.Label(r.Id)}   ·   {r.RemoteText}", r.Id)).ToArray();
            var picker = new SongPackDialog(this, "手动选择发布页",
                $"{source.Folder}\n搜索标题、作者或粘贴发布页地址。选好后请在待确认中核对。", "加入待确认", "", choices, true);
            if (picker.ShowDialog() != true)
                return;
            var id = picker.SelectedPageId;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var token = request.Token;
            try
            {
                if (!session.Catalog.Releases.ContainsKey(id) || session.Catalog.Unavailable.Contains(id))
                {
                    lookup = request;
                    Groups.IsEnabled = Filters.IsEnabled = Rows.IsEnabled = false;
                    Confirm.Visibility = Later.Visibility = Visibility.Collapsed;
                    CancelLookup.Visibility = Visibility.Visible;
                    Hint.Text = "正在查找指定的发布页…";
                    CancelLookup.Focus();
                    await session.LookupAsync(id, token);
                }
                token.ThrowIfCancellationRequested();
                var page = session.Rows.FirstOrDefault(r => r.MatchesPage(id));
                if (!SongPackSession.AvailableForLink(page))
                {
                    Hint.Text = "该发布页不可用、已忽略或已关联其他目录。请重新选择。";
                    return;
                }
                var target = options.FirstOrDefault(c => c.Local == source.Local && c.Match?.Release.Id == page.Id);
                if (target == null)
                {
                    target = new Choice(source.Local, PackLinkSuggestion.Manual(source.Local, page.Release), Group.Review);
                    target.PropertyChanged += ChoiceChanged;
                    foreach (var previous in options.Where(c => c.Local == source.Local &&
                        (c.Section == Group.Missing || c.Match?.PickedByUser == true)).ToArray())
                        options.Remove(previous);
                    options.Insert(0, target);
                }
                Choose(target);
                SelectGroup(Group.Review);
                Rows.SelectedItem = target;
                Rows.ScrollIntoView(target);
            }
            catch (Exception error)
            {
                if (!lifetime.IsCancellationRequested)
                    Hint.Text = token.IsCancellationRequested ? "已取消查找，保留原来的勾选。" : UserErrorMessage.From(error);
            }
            finally
            {
                if (lookup == request && !lifetime.IsCancellationRequested)
                {
                    lookup = null;
                    Groups.IsEnabled = Filters.IsEnabled = Rows.IsEnabled = true;
                    CancelLookup.Visibility = Visibility.Collapsed;
                    Later.Visibility = Visibility.Visible;
                    Confirm.Visibility = Show(section == Group.Review && options.Any(c => c.Section == Group.Review));
                }
            }
        }

        private void CancelLookup_Click(object sender, RoutedEventArgs e) => lookup?.Cancel();

        private void Clear_Click(object sender, RoutedEventArgs e)
        {
            changingChoices = true;
            try { foreach (var c in options) c.Chosen = false; }
            finally { changingChoices = false; }
            OnlySelected.IsChecked = false;
            UpdateList();
        }

        private void Page_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: Choice row } && !openPage(row.Address))
                Hint.Text = "无法打开发布页，请检查默认浏览器。";
        }

        private void Mirror_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: Choice row } && !openPage(row.Mirror))
                Hint.Text = "无法打开发布页，请检查默认浏览器。";
        }

        private void Query_Changed(object sender, TextChangedEventArgs e) => UpdateList();
        private void ClearQuery_Click(object sender, RoutedEventArgs e) => Query.Clear();
        private void Filter_Click(object sender, RoutedEventArgs e) => UpdateList();
        private void Confirm_Click(object sender, RoutedEventArgs e)
        {
            if (section != Group.Review || Selected.Length == 0)
                return;
            if (HiddenChoices)
            {
                OnlySelected.IsChecked = true;
                Query.Clear();
                UpdateList();
                return;
            }
            DialogResult = true;
        }
    }
}
