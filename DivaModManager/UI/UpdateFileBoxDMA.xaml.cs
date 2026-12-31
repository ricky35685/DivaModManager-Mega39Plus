using System;
using System.Windows;

namespace DivaModManager.UI
{
    public partial class UpdateFileBoxDMA : Window
    {
        public Uri chosenFileUrl;
        public string chosenFileName;

        public UpdateFileBoxDMA(DivaModArchivePost post)
        {
            InitializeComponent();
            TransferDialog.Prepare(this);
            TitleBox.Text = string.IsNullOrWhiteSpace(post?.Name) ? "选择下载文件" : post.Name;
            TransferDialog.Choose(TransferDialog.FilesFor(post), FileList, Accept, CancelButton, Hint,
                "没有可用的下载文件。请到 Diva 云盘发布页查看作者提供的其他下载方式。", file =>
                {
                    chosenFileUrl = file.FileUrl;
                    chosenFileName = file.FileName;
                    Close();
                });
        }
    }
}
