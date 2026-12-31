using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DivaModManager.UI;
using Xunit;

namespace DivaModManager.Tests;

public sealed class TransferDialogTests
{
    [Fact]
    public void ArchiveFilesKeepOriginalSlotsWhenNamesAreShortOrLinksAreInvalid()
    {
        var post = new DivaModArchivePost
        {
            Files =
            [
                new Uri("file:///C:/bad.zip"), new Uri("https://example.org/one"),
                new Uri("https://example.org/%E6%AD%8C%E6%9B%B2.7z?token=ignored"), new Uri("https://example.org/3")
            ],
            FileNames = ["不应显示.zip", "完整包.zip"]
        };
        var files = TransferDialog.FilesFor(post);
        Assert.Equal(["完整包.zip", "歌曲.7z", "文件 4"], files.Select(file => file.FileName));
        Assert.Equal(post.Files[1], files[0].FileUrl);
        Assert.Empty(TransferDialog.FilesFor(new DivaModArchivePost()));
    }

    [Fact]
    public void BananaFilesRejectNonWebLinksAndUnsafeNamesWithoutChangingAuthorText()
    {
        var files = TransferDialog.FilesFor(new GameBananaItemFile[]
        {
            null!,
            new() { FileName = "坏包.zip", DownloadUrl = "app:open" },
            new() { FileName = "坏包.zip", DownloadUrl = "https://name@example.org/1" },
            new() { FileName = "../坏包.zip", DownloadUrl = "https://example.org/2" },
            new()
            {
                FileName = "Full pack.zip", DownloadUrl = "https://example.org/3",
                Description = "<b>Full package</b>", ContainsExe = true, Downloads = 10,
                Filesize = -1, DateAddedLong = long.MaxValue
            }
        });
        var file = Assert.Single(files);
        Assert.Equal("Full pack.zip", file.FileName);
        Assert.Equal("Full package", file.Description);
        Assert.Contains("大小未知", file.Info);
        Assert.Contains("下载 10 次", file.Info);
        Assert.True(file.ContainsExe);
    }

    [Fact]
    public void CompletedDownloadCanStillCancelProcessingButNormalClosureDoesNotCancel() => OnWindowThread(() =>
    {
        using var token = new CancellationTokenSource();
        var window = new ProgressBox(token);
        window.Report(new DownloadProgress(0, 310, 0, "曲包"));
        Assert.True(window.progressBar.IsIndeterminate);
        Assert.Contains("已下载", window.progressText.Text);
        window.Report(new DownloadProgress(.5f, 512, 1024, "曲包"));
        Assert.Equal(50, window.progressBar.Value);
        Assert.False(window.progressBar.IsIndeterminate);
        window.Report(new DownloadProgress(1, 1024, 1024, "曲包"));
        window.BeginProcessing("正在校验");
        window.Report(new DownloadProgress(.8f, 820, 1024, "延迟回调"));
        Assert.Equal("正在校验", window.progressTitle.Text);
        Click(window.CancelButton);
        Assert.True(token.IsCancellationRequested);
        window.Complete();

        using var completed = new CancellationTokenSource();
        var done = new ProgressBox(completed);
        done.Report(new DownloadProgress(1, 1024, 0, "包"));
        Assert.Contains("下载完成", done.progressText.Text);
        done.Complete();
        done.Complete();
        Assert.True(done.finished);
        Assert.False(completed.IsCancellationRequested);
    });

    [Fact]
    public void QueuedProgressKeepsLatestValueAndCannotReplaceProcessingStatus() => OnWindowThread(() =>
    {
        using var token = new CancellationTokenSource();
        var window = new ProgressBox(token);
        void SendUpdates()
        {
            var worker = new Thread(() =>
            {
                for (int count = 1; count <= 750; count++)
                    window.Report(new DownloadProgress(count / 1000f, count, 1000, "测试"));
            }) { IsBackground = true };
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
        }
        void Drain()
        {
            var frame = new DispatcherFrame();
            window.Dispatcher.InvokeAsync(() => frame.Continue = false, DispatcherPriority.Background);
            Dispatcher.PushFrame(frame);
        }

        SendUpdates();
        Drain();
        Assert.Equal(75, window.progressBar.Value);
        SendUpdates();
        window.BeginProcessing("正在备份");
        Drain();
        Assert.Equal("正在备份", window.progressTitle.Text);
        window.Complete();
        Assert.False(token.IsCancellationRequested);
    });

    [Fact]
    public void AlternateSourcePickerRejectsLocalAndAppLinksWithoutOpeningAnything() => OnWindowThread(() =>
    {
        var window = new AltLinkWindow(
        [
            new GameBananaAlternateFileSource { Url = new Uri("file:///C:/example.exe") },
            new GameBananaAlternateFileSource { Url = new Uri("app:launch") },
            new GameBananaAlternateFileSource { Url = new Uri("https://example.org/mod") },
            new GameBananaAlternateFileSource { Url = new Uri("https://example.org/mod") }
        ], "示例", "测试游戏", "app:open");
        Assert.Single(window.FileList.Items);
        Assert.Equal(Visibility.Collapsed, window.UrlText.Visibility);
        Assert.False(window.Accept.IsEnabled);
        Click(window.CancelButton);
    });

    [Fact]
    public void PickersRequireSelectionAndCancellationDoesNotChooseAFile() => OnWindowThread(() =>
    {
        var post = new DivaModArchivePost
        {
            Files = [new Uri("https://example.org/1"), new Uri("https://example.org/2")],
            FileNames = ["增量.7z", "完整版.7z"]
        };
        var picker = new UpdateFileBoxDMA(post);
        Assert.False(picker.Accept.IsEnabled);
        picker.FileList.SelectedIndex = 1;
        Assert.True(picker.Accept.IsEnabled);
        Click(picker.CancelButton);
        Assert.Null(picker.chosenFileName);
        Assert.Null(picker.chosenFileUrl);

        var second = new UpdateFileBoxDMA(post);
        second.FileList.SelectedIndex = 1;
        Click(second.Accept);
        Assert.Equal(post.Files[1], second.chosenFileUrl);
        Assert.Equal("完整版.7z", second.chosenFileName);

        var empty = new UpdateFileBox([], "没有文件");
        Assert.Equal(Visibility.Collapsed, empty.Accept.Visibility);
        Assert.Contains("没有可用", empty.Hint.Text);
        empty.Close();
        var options = new ChoiceWindow([new Choice { Index = 8, OptionText = "编辑方案" }]);
        options.ChoiceList.SelectedIndex = 0;
        Click(options.Accept);
        Assert.Equal(8, options.choice);
    });

    [Fact]
    public void MissingPreviewOrAuthorDoesNotBreakInstallationAndUpdatePrompts() => OnWindowThread(() =>
    {
        var download = new DownloadWindow(new DivaModArchivePost());
        Assert.Equal(Visibility.Collapsed, download.Preview.Visibility);
        Assert.Contains("未知", download.Author.Text);
        Click(download.CancelButton);
        Assert.False(download.YesNo);

        var update = new GameBananaItemUpdate { Text = "甲<br/>乙 &amp; 丙" };
        var notes = new ChangelogBox(update, "示例", "检测到可用更新", null, skip: true);
        Assert.Equal("甲\n乙 & 丙", notes.UpdateText.Text);
        Assert.Equal("甲<br/>乙 &amp; 丙", update.Text);
        Click(notes.SkipButton);
        Assert.True(notes.Skip);
        Assert.False(notes.YesNo);
        var empty = new ChangelogBox(new DivaModArchivePost(), "示例", "有更新");
        Assert.Contains("未提供", empty.UpdateText.Text);
        Click(empty.NoButton);
        Assert.False(empty.Skip || empty.YesNo);
    });

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    // Exercise the actual XAML and handlers without opening a window or starting the application.
    private static void OnWindowThread(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "窗口初始化超时。");
        failure?.Throw();
    }
}
