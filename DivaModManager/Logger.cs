using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace DivaModManager
{
    public enum LoggerType { Info, Warning, Error }

    public sealed class Logger
    {
        private const int Limit = 500;
        private readonly Queue<(DateTime Time, LoggerType Type, string Message)> pending = new();
        private readonly RichTextBox output;
        private bool scheduled;
        internal event Action<string> LastLine;

        public Logger(RichTextBox box)
        {
            output = box;
            // The default document starts with an empty paragraph.
            output.Document = new FlowDocument { PagePadding = new Thickness(0), TextAlignment = TextAlignment.Left };
        }

        public void WriteLine(string text, LoggerType type)
        {
            if (String.IsNullOrWhiteSpace(text) || output.Dispatcher.HasShutdownStarted)
                return;
            lock (pending)
            {
                if (pending.Count >= Limit)
                    pending.Dequeue();
                pending.Enqueue((DateTime.Now, type, text.Length <= 4096 ? text : text[..4096] + "…"));
                if (scheduled)
                    return;
                scheduled = true;
            }
            // Worker threads must never wait for the UI while it is closing or awaiting I/O.
            output.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Flush));
        }

        internal void Clear()
        {
            lock (pending)
                pending.Clear();
            output.Document.Blocks.Clear();
        }

        private void Flush()
        {
            (DateTime Time, LoggerType Type, string Message)[] batch;
            lock (pending)
            {
                batch = pending.ToArray();
                pending.Clear();
                scheduled = false;
            }
            bool follow = output.VerticalOffset + output.ViewportHeight >= output.ExtentHeight - 4;
            output.BeginChange();
            try
            {
                var blocks = output.Document.Blocks;
                foreach (var line in batch)
                {
                    var (label, color) = line.Type switch
                    {
                        LoggerType.Error => ("错误", Brushes.LightSalmon),
                        LoggerType.Warning => ("提醒", Brushes.Gold),
                        _ => ("信息", Brushes.Turquoise)
                    };
                    var row = new Paragraph { Margin = new Thickness(0, 0, 0, 3) };
                    row.Inlines.Add(new Run($"{line.Time:HH:mm:ss}   ") { Foreground = Brushes.LightSlateGray });
                    row.Inlines.Add(new Run(label + "   ") { Foreground = color });
                    row.Inlines.Add(new Run(line.Message));
                    blocks.Add(row);
                    if (blocks.Count > Limit)
                        blocks.Remove(blocks.FirstBlock);
                }
            }
            finally { output.EndChange(); }
            if (batch.Length > 0)
                LastLine?.Invoke(batch[^1].Message.ReplaceLineEndings(" "));
            if (follow)
                output.ScrollToEnd();
        }
    }
}
