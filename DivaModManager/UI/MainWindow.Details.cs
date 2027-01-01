using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DivaModManager.UI;
using Tomlyn;
using Tomlyn.Model;
using WpfAnimatedGif;

namespace DivaModManager
{
    public partial class MainWindow
    {
        private CancellationTokenSource metadataCancellationSource;
        private readonly ModPreviewResolver remotePreview = new();

        private static FlowDocument Details() => new()
        {
            PagePadding = new Thickness(0, 0, 5, 0),
            TextAlignment = TextAlignment.Left,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 13
        };

        private static void Field(FlowDocument doc, string label, string value)
        {
            if (String.IsNullOrWhiteSpace(value))
                return;
            var p = DisplayLinks.Paragraph(value);
            if (!String.IsNullOrWhiteSpace(label))
                p.Inlines.InsertBefore(p.Inlines.FirstInline, new Run(label + "   ") { Foreground = Brushes.LightSlateGray });
            doc.Blocks.Add(p);
        }

        private void ClearPreview(string label)
        {
            ImageBehavior.SetAnimatedSource(Preview, null);
            Preview.Source = PreviewBG.Source = null;
            NoPreview.Visibility = Visibility.Visible;
            PreviewLabel.Text = label;
        }

        private async void ShowMetadata(string folder)
        {
            metadataCancellationSource?.Cancel();
            var doc = Details();
            DescriptionWindow.Document = doc;
            DescriptionWindow.ScrollToHome();
            var selection = SelectedRows();
            if (String.IsNullOrWhiteSpace(folder) || selection.Length != 1)
            {
                bool many = selection.Length > 1;
                ClearPreview(many ? "批量管理" : "本地模组");
                DetailName.Text = many ? $"已选择 {selection.Length} 个模组" : "模组详情";
                if (many)
                {
                    Field(doc, "已启用", $"{selection.Count(m => m.enabled)} 个");
                    Field(doc, "已停用", $"{selection.Count(m => !m.enabled)} 个");
                    Field(doc, null, "一键更新和修复只处理勾选的目录。按空格反转开关，按 Ctrl + ↑ 或 ↓ 调整顺序。");
                    foreach (var item in selection.Take(6))
                        Field(doc, item.enabled ? "已启用" : "已停用", item.name);
                    if (selection.Length > 6)
                        Field(doc, null, $"另有 {selection.Length - 6} 个模组");
                }
                else
                {
                    Field(doc, null, "选择左侧模组，查看预览图、版本和本地识别结果。");
                    Field(doc, "曲包管理", "查看歌曲、试听，排查缺图和选歌异常。");
                    Field(doc, "曲包动态", "关注新发布，核对版本并下载更新。");
                }
                return;
            }

            var row = selection[0];
            var root = Path.Combine(CurrentGame.ModsFolder, folder);
            DetailName.Text = folder;
            ClearPreview("暂无预览图");
            Field(doc, "作者", row.Author);
            Field(doc, "版本", row.Version);
            if (!row.ValidConfig)
                Field(doc, "配置异常", "缺少 config.toml 或配置无法读取。请打开模组目录检查。");

            using var request = new CancellationTokenSource();
            var token = request.Token;
            metadataCancellationSource = request;
            try
            {
                // Avoid doing disk I/O for rows skipped during keyboard navigation.
                await Task.Delay(90, token);
                var info = await Task.Run(() => ReadDetails(root, token), token);
                token.ThrowIfCancellationRequested();
                var metadata = info.Metadata;
                Field(doc, "发布者", metadata?.submitter);
                Field(doc, "日期", info.Date);
                if (!String.IsNullOrWhiteSpace(metadata?.cat))
                    Field(doc, "网站分类", ModDisplay.Category(metadata.cat));
                Field(doc, "说明", info.Description ?? metadata?.description);
                if (DisplayLinks.IsWeb(metadata?.homepage))
                    Field(doc, "发布页", metadata.homepage.AbsoluteUri);

                var preview = ShowPreviewAsync(info, folder, token);
                var classification = await Task.Run(() => ModClassifier.Classify(root, token), token);
                token.ThrowIfCancellationRequested();
                Field(doc, "本地识别", classification.IsUnknown ? "未识别" : classification.DisplayPrimaryCategory);
                if (classification.DisplayCategories.Count > 1)
                    Field(doc, "其他分类", String.Join("、", classification.DisplayCategories.Skip(1)));
                Field(doc, "资源格式", classification.DisplayVariant);
                if (!classification.IsUnknown)
                    Field(doc, "可信度", classification.DisplayConfidence);
                Field(doc, "识别依据", String.Join(" · ", classification.DisplayEvidence));
                await preview;
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested)
                    Global.logger.WriteLine($"无法读取“{folder}”的资料。{UserErrorMessage.From(error)}", LoggerType.Warning);
            }
            finally
            {
                request.Cancel();
                if (metadataCancellationSource == request) metadataCancellationSource = null;
            }
        }

        private sealed record ModDetails(Metadata Metadata, string Description, string Date, string PreviewFile);

        private static ModDetails ReadDetails(string root, CancellationToken token)
        {
            var json = Path.Combine(root, "mod.json");
            var config = Path.Combine(root, "config.toml");
            Metadata metadata = null;
            TomlTable data = null;
            try
            {
                if (File.Exists(json))
                {
                    SongEditService.ValidatePathUnderRoot(root, json);
                    using var stream = File.OpenRead(json);
                    metadata = JsonSerializer.Deserialize<Metadata>(stream);
                }
            }
            catch (Exception error) when (ModLoader.IsConfigError(error) || error is JsonException)
            {
                Global.logger.WriteLine($"无法读取 {json}。{UserErrorMessage.From(error)}", LoggerType.Warning);
            }
            token.ThrowIfCancellationRequested();
            try
            {
                if (File.Exists(config))
                {
                    SongEditService.ValidatePathUnderRoot(root, config);
                    if (!Toml.TryToModel(File.ReadAllText(config), out data, out _))
                        data = null;
                }
            }
            catch (Exception error) when (ModLoader.IsConfigError(error))
            {
                Global.logger.WriteLine($"无法读取 {config}。{UserErrorMessage.From(error)}", LoggerType.Warning);
            }
            string Value(string key) => data != null && data.TryGetValue(key, out var value) ? value?.ToString() : null;
            var file = Directory.EnumerateFiles(root, "Preview.*")
                .FirstOrDefault(path => Path.GetExtension(path).ToLowerInvariant() is ".gif" or ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp");
            if (file != null)
                SongEditService.ValidatePathUnderRoot(root, file);
            return new(metadata, Value("description"), Value("date"), file);
        }

        private async Task ShowPreviewAsync(ModDetails info, string folder, CancellationToken token)
        {
            try
            {
                BitmapSource image = null;
                if (info.PreviewFile != null)
                {
                    try
                    {
                        var file = info.PreviewFile;
                        if (new FileInfo(file).Length > RemotePreview.MaxBytes)
                            throw new InvalidDataException("本地预览图文件过大。");
                        var bytes = await File.ReadAllBytesAsync(file, token);
                        image = await Task.Run(() => RemotePreview.Decode(new MemoryStream(bytes, false), 960), token);
                        token.ThrowIfCancellationRequested();
                        if (Path.GetExtension(file).Equals(".gif", StringComparison.OrdinalIgnoreCase))
                        {
                            var gif = new BitmapImage();
                            gif.BeginInit();
                            gif.StreamSource = new MemoryStream(bytes, false);
                            gif.CacheOption = BitmapCacheOption.OnLoad;
                            gif.EndInit();
                            ImageBehavior.SetAnimatedSource(Preview, gif);
                        }
                    }
                    catch (Exception error) when (RemotePreview.IsImageError(error) || error is InvalidDataException)
                    {
                        image = null;
                    }
                }
                if (image == null && info.Metadata?.preview is Uri uri)
                {
                    try
                    {
                        if (!uri.IsAbsoluteUri)
                            Uri.TryCreate("https://" + uri.OriginalString.TrimStart('/'), UriKind.Absolute, out uri);
                        image = await RemotePreview.LoadAsync(uri, 960, token);
                    }
                    catch (Exception error) when (RemotePreview.IsImageError(error) || error is InvalidDataException)
                    {
                        image = null;
                    }
                }
                if (image == null)
                {
                    PreviewLabel.Text = "正在查找发布页预览图…";
                    var remoteUri = await remotePreview.ResolveAsync(folder, info.Metadata, token);
                    if (remoteUri is Uri remote)
                        image = await RemotePreview.LoadAsync(remote, 960, token);
                }
                if (image == null || token.IsCancellationRequested)
                {
                    if (!token.IsCancellationRequested)
                        PreviewLabel.Text = "暂无预览图";
                    return;
                }
                if (ImageBehavior.GetAnimatedSource(Preview) == null)
                    Preview.Source = image;
                PreviewBG.Source = image;
                NoPreview.Visibility = Visibility.Collapsed;
            }
            catch (OperationCanceledException) { }
            catch (Exception error) when (RemotePreview.IsImageError(error))
            {
                if (!token.IsCancellationRequested)
                    Global.logger.WriteLine($"无法显示预览图。{UserErrorMessage.From(error)}", LoggerType.Warning);
            }
        }
    }
}
