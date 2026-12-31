using System;
using System.Linq;
using System.Media;
using System.Windows;
using DivaModManager.SongPacks;
using Octokit;

namespace DivaModManager.UI
{
    public partial class ChangelogBox : Window
    {
        public bool YesNo;
        public bool Skip;

        public ChangelogBox(GameBananaItemUpdate update, string packageName, string text, Uri preview, bool skip = false)
            : this(packageName, text, preview, skip, false)
        {
            var details = string.Join("  ·  ", new[] { update?.Title, update?.Version }
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct());
            var changes = update?.Changes?.Where(change => !string.IsNullOrWhiteSpace(change?.Text))
                .Select(change => new GameBananaItemUpdateChange
                {
                    Category = change.Category,
                    Text = ModDisplay.PlainText(change.Text)
                }).ToArray();
            ShowNotes(details, ModDisplay.PlainText(update?.Text), changes);
        }

        public ChangelogBox(Release release, string packageName, string text, Uri preview, bool skip = false, bool loader = false)
            : this(packageName, text, preview, skip, loader)
        {
            var version = string.IsNullOrWhiteSpace(release?.Name) ? release?.TagName : release.Name;
            ShowNotes(version, release?.Body);
        }

        public ChangelogBox(DivaModArchivePost post, string packageName, string text, bool skip = false, bool loader = false)
            : this(packageName, text, post?.Images?.FirstOrDefault(PackSource.IsWebUrl), skip, loader)
        {
            var date = post == null || post.Time == default ? null : post.DateUpdatedAgo;
            var notes = ModDisplay.PlainText(post?.Text);
            ShowNotes(date, notes.Length > 0 ? $"作者说明\n{notes}" : null);
        }

        private ChangelogBox(string packageName, string text, Uri preview, bool skip, bool loader)
        {
            InitializeComponent();
            TransferDialog.Prepare(this);
            var heading = loader ? "加载器更新" : "更新说明";
            Title = string.IsNullOrWhiteSpace(packageName) ? heading : $"{packageName} · {heading}";
            Text.Text = string.IsNullOrWhiteSpace(text) ? Title : text;
            if (skip) SkipButton.Visibility = Visibility.Visible;
            TransferDialog.ShowPreview(PreviewImage, preview);
        }

        private void ShowNotes(string version, string body, GameBananaItemUpdateChange[] changes = null)
        {
            VersionLabel.Content = version;
            if (string.IsNullOrWhiteSpace(version)) VersionLabel.Visibility = Visibility.Collapsed;
            ChangesGrid.ItemsSource = changes;
            if (!ChangesGrid.HasItems) ChangesGrid.Visibility = Visibility.Collapsed;
            if (!string.IsNullOrWhiteSpace(body))
                UpdateText.Text = body;
            else if (ChangesGrid.HasItems)
                UpdateText.Visibility = Visibility.Collapsed;
            else
                UpdateText.Text = "作者未提供本次更新说明。";
        }

        private void NoButton_Click(object sender, RoutedEventArgs e) => Close();

        private void YesButton_Click(object sender, RoutedEventArgs e)
        {
            YesNo = true;
            Close();
        }

        private void Skip_Button_Click(object sender, RoutedEventArgs e)
        {
            Skip = true;
            Close();
        }

        public void PlayNotificationSound() => SystemSounds.Asterisk.Play();
    }
}
