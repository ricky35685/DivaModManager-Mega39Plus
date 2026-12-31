using System;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows.Documents;
using System.Windows.Media;

namespace DivaModManager.UI
{
    internal static partial class DisplayLinks
    {
        [GeneratedRegex(@"https?://[^\s<>""“”]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex Website();

        internal static bool IsWeb(Uri uri) => SongPacks.PackSource.IsWebUrl(uri);

        internal static void Open(Uri uri)
        {
            if (!IsWeb(uri))
            {
                Global.logger?.WriteLine("无效的网页链接。", LoggerType.Warning);
                return;
            }
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception error)
            {
                Global.logger?.WriteLine($"无法打开网页。{UserErrorMessage.From(error)}", LoggerType.Warning);
            }
        }

        internal static Paragraph Paragraph(string text)
        {
            var paragraph = new Paragraph { Margin = new System.Windows.Thickness(0, 0, 0, 8), LineHeight = 22 };
            if (String.IsNullOrWhiteSpace(text))
                return paragraph;
            int start = 0;
            foreach (Match match in Website().Matches(text))
            {
                var target = match.Value.TrimEnd('。', '，', '）', '、', '；', '！', '.', ',');
                if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || !IsWeb(uri))
                    continue;
                paragraph.Inlines.Add(new Run(text[start..match.Index]));
                var link = new Hyperlink(new Run(target)) { NavigateUri = uri, Foreground = Brushes.Turquoise };
                link.RequestNavigate += (_, args) => { Open(args.Uri); args.Handled = true; };
                paragraph.Inlines.Add(link);
                start = match.Index + target.Length;
            }
            paragraph.Inlines.Add(new Run(text[start..]));
            return paragraph;
        }
    }
}
