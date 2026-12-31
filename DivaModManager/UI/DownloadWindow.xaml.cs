using System;
using System.Linq;
using System.Windows;
using DivaModManager.SongPacks;
using DivaModManager.UI;

namespace DivaModManager
{
    public partial class DownloadWindow : Window
    {
        public bool YesNo;

        public DownloadWindow(GameBananaAPIV4 record)
            : this(record?.Title, record?.Owner?.Name, "GameBanana", PreviewFor(record?.Media)) { }

        public DownloadWindow(GameBananaRecord record)
            : this(record?.Title, record?.Owner?.Name, "GameBanana", PreviewFor(record?.Media)) { }

        public DownloadWindow(DivaModArchivePost post)
            : this(post?.Name,
                string.Join("、", post?.Authors?.Select(person => person?.Name)
                    .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct() ?? []),
                "Diva 云盘", post?.Images?.FirstOrDefault(PackSource.IsWebUrl)) { }

        private DownloadWindow(string title, string author, string source, Uri preview)
        {
            InitializeComponent();
            TransferDialog.Prepare(this);
            DownloadText.Text = string.IsNullOrWhiteSpace(title) ? "未命名模组" : title;
            Author.Text = $"{source}  ·  发布者 {(string.IsNullOrWhiteSpace(author) ? "未知" : author)}";
            TransferDialog.ShowPreview(Preview, preview);
        }

        private static Uri PreviewFor(System.Collections.Generic.IEnumerable<GameBananaImage> media) =>
            media?.Select(item => item?.ImageUri).FirstOrDefault(image => image != null);

        private void Yes_Click(object sender, RoutedEventArgs e)
        {
            YesNo = true;
            Close();
        }

        private void No_Click(object sender, RoutedEventArgs e) => Close();
    }
}
