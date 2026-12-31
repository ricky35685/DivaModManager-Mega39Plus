using System;
using System.ComponentModel;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Shell;

namespace DivaModManager
{
    public partial class ProgressBox : Window, IProgress<DownloadProgress>
    {
        private readonly CancellationTokenSource cancellationTokenSource;
        private DownloadProgress pending;
        private bool closing;
        private bool processing;
        public bool finished;

        public ProgressBox(CancellationTokenSource cancellationTokenSource)
        {
            InitializeComponent();
            this.cancellationTokenSource = cancellationTokenSource;
            CancelButton.IsEnabled = cancellationTokenSource != null;
        }

        public void Report(DownloadProgress progress)
        {
            if (progress == null) return;
            if (!Dispatcher.CheckAccess())
            {
                // Keep only the newest sample while the UI is busy.
                if (Interlocked.Exchange(ref pending, progress) == null)
                    Dispatcher.InvokeAsync(FlushProgress);
                return;
            }
            Interlocked.Exchange(ref pending, null);
            DisplayProgress(progress);
        }

        private void FlushProgress()
        {
            var progress = Interlocked.Exchange(ref pending, null);
            if (progress != null) DisplayProgress(progress);
        }

        private void DisplayProgress(DownloadProgress progress)
        {
            // A queued download callback must not overwrite a later installation step.
            if (closing || processing || finished) return;
            progressTitle.Text = string.IsNullOrWhiteSpace(progress.FileName)
                ? "正在下载…" : $"正在下载 {progress.FileName}";
            var received = Math.Max(0, progress.DownloadedBytes);
            var size = StringConverters.FormatSize(received);
            if (progress.TotalBytes <= 0 && progress.Percentage != 1)
            {
                progressBar.IsIndeterminate = true;
                taskBarItem.ProgressState = TaskbarItemProgressState.Indeterminate;
                progressText.Text = $"已下载 {size}  ·  总大小未知";
                return;
            }

            var fraction = progress.TotalBytes > 0 ? Math.Min(1, (double)received / progress.TotalBytes) : 1;
            progressBar.IsIndeterminate = false;
            progressBar.Value = fraction * 100;
            taskBarItem.ProgressState = TaskbarItemProgressState.Normal;
            taskBarItem.ProgressValue = fraction;
            progressText.Text = progress.TotalBytes > 0
                ? $"{fraction * 100:0.#}%  ·  {size} / {StringConverters.FormatSize(progress.TotalBytes)}"
                : $"下载完成  ·  {size}";
        }

        public void BeginProcessing(string title, string detail = null)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.InvokeAsync(() => BeginProcessing(title, detail));
                return;
            }
            if (closing || finished) return;
            processing = true;
            progressTitle.Text = title;
            progressText.Text = detail ?? string.Empty;
            progressBar.IsIndeterminate = true;
            taskBarItem.ProgressState = TaskbarItemProgressState.Indeterminate;
        }

        public void Complete()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.InvokeAsync(Complete);
                return;
            }
            if (closing) return;
            finished = true;
            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (!e.Handled && e.Key == Key.Escape && CancelButton.IsEnabled && !closing)
            {
                e.Handled = true;
                Close();
            }
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (closing || e.Cancel) return;
            closing = true;
            taskBarItem.ProgressState = TaskbarItemProgressState.None;
            if (finished || cancellationTokenSource == null || cancellationTokenSource.IsCancellationRequested)
                return;
            try { cancellationTokenSource.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (AggregateException error)
            {
                Global.logger?.WriteLine($"取消任务时发生错误。{UserErrorMessage.From(error.GetBaseException())}", LoggerType.Warning);
            }
        }
    }
}
