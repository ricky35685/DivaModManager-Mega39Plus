using System;
using System.Collections.Generic;
using System.Windows;

namespace DivaModManager.UI
{
    public partial class UpdateFileBox : Window
    {
        public string chosenFileUrl;
        public string chosenFileName;

        public UpdateFileBox(List<GameBananaItemFile> files, string packageName)
        {
            InitializeComponent();
            TransferDialog.Prepare(this);
            TitleBox.Text = string.IsNullOrWhiteSpace(packageName) ? "选择下载文件" : packageName;
            TransferDialog.Choose(TransferDialog.FilesFor(files), FileList, Accept, CancelButton, Hint,
                "没有可用的下载文件。请到 GameBanana 发布页查看作者提供的其他下载方式。", file =>
                {
                    chosenFileUrl = file.FileUrl.AbsoluteUri;
                    chosenFileName = file.FileName;
                    Close();
                });
        }
    }
}
