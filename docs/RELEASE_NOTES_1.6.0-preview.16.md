# DivaModManager 1.6.0-preview.16

## 使用 GameBanana 主预览图显示曲包封面

- 曲包动态右侧详情面板现在读取 GameBanana 发布页 `_aPreviewMedia._aImages` 里的第一张主预览图。
- 使用原始 `_sFile`，不再把 100、220 或 530 像素的缩略图当成曲包封面。
- 兼容旧版数组格式、`image` 类型和没有结尾斜杠的 `_sBaseUrl`。
- Diva 云盘封面、歌曲搜索、单曲下载和原有安装流程保持不变。
