using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    public partial class PackLinkWindow : Window
    {
        private sealed class Choice : INotifyPropertyChanged
        {
            internal PackLinkSuggestion Match { get; }
            internal Choice(PackLinkSuggestion match) => Match = match;
            private bool chosen;
            public bool Chosen
            {
                get => chosen;
                set
                {
                    if (chosen == value) return;
                    chosen = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Chosen)));
                }
            }
            public event PropertyChangedEventHandler PropertyChanged;
            public string Folder => Match.Local.Folder;
            public string Title => Match.Release.Title;
            public string LocalInfo => $"{Match.Local.Version ?? "未填版本"}  ·  {Match.Local.Author ?? "未填作者"}";
            public string RemoteInfo => $"{Match.Release.VersionLabel}  ·  {Match.Release.Author ?? "未知作者"}";
            public string LocalHint => $"{Folder}\n{Match.Local.Name}\n{LocalInfo}";
            public string RemoteHint => $"{Title}\n{RemoteInfo}\n{Site}  {Date}";
            public string Date => SongPackRelease.FormatDate(Match.Release.Updated);
            public string Address => Match.Release.Page;
            public string Site => Match.Release.MirrorId != 0 ? $"双站 #{Math.Abs(Match.Release.Id)}  ↗" :
                Match.Release.Id < 0 ? $"Diva 云盘 #{-Match.Release.Id}  ↗" : $"香蕉网 #{Match.Release.Id}  ↗";
            public string Label => $"{Folder} 关联 {Title} {PackPage.Label(Match.Release.Id)}";
            public string Reason => Match.Reason;
            public string Evidence => Match.Evidence;
            public string Color => Match.Disjoint ? "#FFAFA4" : Match.Recommended ? "#93EEDC" : Match.Unique ? "#CFDDE2" : "#FFD69B";
            public string Background => Match.Disjoint ? "#5B3231" : Match.Recommended ? "#174A42" : Match.Unique ? "#344046" : "#4F3B21";
            private string SearchText => field ??= String.Join("\n", LocalHint, RemoteHint, Reason, Evidence, Address);
            internal bool Matches(PackQuery query) => query.Empty || Match.Release.MatchesId(query.PageId) ||
                SearchText.Contains(query.Text, StringComparison.OrdinalIgnoreCase);
        }

        private readonly Choice[] options;
        private readonly ICollectionView visible;
        private readonly Func<string, bool> openPage;
        private PackQuery query;
        internal PackLinkSuggestion[] Selected => options.Where(c => c.Chosen).Select(c => c.Match).ToArray();

        internal PackLinkWindow(Window owner, IReadOnlyList<PackLinkSuggestion> matches, int total, Func<string, bool> open,
            string pvNote = null)
        {
            InitializeComponent();
            PackSearchInput.Attach(this, Query, Rows);
            Owner = owner;
            Width = Math.Min(Width, SystemParameters.WorkArea.Width - 24);
            Height = Math.Min(Height, SystemParameters.WorkArea.Height - 24);
            openPage = open;
            options = matches.Select(m => new Choice(m)).ToArray();
            var found = options.DistinctBy(c => c.Folder, StringComparer.OrdinalIgnoreCase).Count();
            Summary.Text = $"{total} 个未关联目录   ·   {found} 个找到候选";
            PvNote.Text = pvNote;
            PvNote.Visibility = String.IsNullOrWhiteSpace(pvNote) ? Visibility.Collapsed : Visibility.Visible;
            visible = CollectionViewSource.GetDefaultView(options);
            visible.Filter = o => o is Choice c && (OnlySelected.IsChecked != true || c.Chosen) && c.Matches(query);
            Rows.ItemsSource = visible;
            UpdateList();
        }

        private void UpdateList(bool refresh = true)
        {
            if (visible == null) return;
            if (refresh)
            {
                query = new PackQuery(Query.Text);
                visible.Refresh();
            }
            var checkedCount = options.Count(c => c.Chosen);
            var recommended = visible.Cast<Choice>().Count(c => c.Match.Recommended && !c.Chosen);
            Empty.Visibility = visible.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
            Placeholder.Visibility = query.Empty ? Visibility.Visible : Visibility.Collapsed;
            ClearQuery.Visibility = query.Empty ? Visibility.Collapsed : Visibility.Visible;
            SuggestButton.Content = $"勾选名称和作者一致项  {recommended}";
            SuggestButton.IsEnabled = recommended > 0;
            ClearButton.IsEnabled = Confirm.IsEnabled = checkedCount > 0;
            Confirm.Content = $"确认关联  {checkedCount} 个";
            Hint.Text = $"显示 {Rows.Items.Count} 个候选   ·   共勾选 {checkedCount} 个目录。多项匹配时请逐一核对。";
        }

        private void Choice_Click(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox { DataContext: Choice current, IsChecked: true })
                foreach (var row in options.Where(c => c != current && c.Chosen &&
                    (c.Folder.Equals(current.Folder, StringComparison.OrdinalIgnoreCase) || c.Match.Release.Id == current.Match.Release.Id)))
                    row.Chosen = false;
            UpdateList(refresh: OnlySelected.IsChecked == true);
        }

        private void Suggest_Click(object sender, RoutedEventArgs e)
        {
            foreach (var c in visible.Cast<Choice>().Where(item => item.Match.Recommended))
                c.Chosen = true;
            UpdateList(refresh: false);
        }

        private void Clear_Click(object sender, RoutedEventArgs e)
        {
            foreach (var c in options) c.Chosen = false;
            OnlySelected.IsChecked = false;
            UpdateList();
        }

        private void Page_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: Choice row } && !openPage(row.Address))
                Hint.Text = "无法打开发布页，请检查默认浏览器。";
        }

        private void Query_Changed(object sender, TextChangedEventArgs e) => UpdateList();
        private void ClearQuery_Click(object sender, RoutedEventArgs e) => Query.Clear();
        private void Filter_Click(object sender, RoutedEventArgs e) => UpdateList();
        private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    }
}
