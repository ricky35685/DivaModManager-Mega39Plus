# DivaModManager 社区版

DivaModManager 是《初音未来 Project DIVA MEGA39+ / Hatsune Miku: Project DIVA Mega Mix+》PC 版的模组管理器。本社区版在原项目的模组安装、排序、更新和启动功能之上，加入了本地模组类别识别，以及面向 Custom Songs 的歌曲、封面和运行状态管理。

> [!NOTE]
> 这是由项目维护者在自己的 GitHub 账号独立发布的新项目，开发、规则研究、测试与发布整理均由 `gpt5.6-sol` 辅助完成。最终发布与维护责任由项目维护者承担。

> [!IMPORTANT]
> 本项目只支持 Windows PC 版 MEGA39+ / Mega Mix+。不支持 Arcade Future Tone（AFT）、Future Tone、Project DIVA Arcade、PPD 或其他版本；请勿用它修改这些游戏的数据库或模组。

## 项目来源

- 上游项目：[TekkaGB/DivaModManager](https://github.com/TekkaGB/DivaModManager)
- 模组加载器：[blueskythlikesclouds/DivaModLoader](https://github.com/blueskythlikesclouds/DivaModLoader)
- 本分支纳入的补丁：[TekkaGB/DivaModManager#56](https://github.com/TekkaGB/DivaModManager/pull/56)，作者为 [UnixNight](https://github.com/UnixNight)

截至 2026-07-11，PR #56 仍为开放状态，**尚未合并到 TekkaGB 的上游仓库**。本项目是在上游 `1.3.1` 及 PR #56 补丁基础上继续开发的独立新项目，不是 GitHub fork 合并请求，也不代表 TekkaGB 或 PR 作者发布的官方版本。

## 下载与安装

当前源码为 **1.6.0-preview.5**。Windows x64 包内置 **.NET 10 LTS 桌面运行时**，无需另外安装 .NET。升级不会主动修改游戏或曲包。详细用法见[曲包动态](#曲包动态)和[曲包排查指南](docs/SongLibrary.md)。

1. 预览版可登录 GitHub，在 [Build and test](https://github.com/ricky35685/DivaModManager-Mega39Plus/actions/workflows/build-singlefile.yml?query=branch%3Afeature%2Fsong-pack-tracker) 打开该分支最近一次成功的构建，下载页面底部 Artifacts 里的 `DivaModManager-win-x64-…`。如需正式发布版，请看 [Releases](../../releases)。旧版 1.5.0 没有这些新功能。
2. 关闭游戏和旧管理器。将 ZIP **完整解压**到一个可写目录，让 `x64`、`x86` 两个解压库目录与 `DivaModManager.exe` 保持在一起。
3. 要沿用本机设置，请在首次启动前将旧目录的 `Config.json` 复制到新目录，确认 Mods 路径。管理器按该路径保留关注、忽略、关联和安装记录。不要分享自己的设置文件。
4. 运行 `DivaModManager.exe`。首次设置时按提示选择 MEGA39+ 的 `DivaMegaMix.exe`。管理器会安装或检查 DivaModLoader，并读取现有 `Mods` 目录。

内置运行时随管理器一起更新。请使用新构建的完整包获取后续 .NET 补丁。旧管理器的启动更新弹窗保持关闭。

## 主要功能

### 曲包动态

在 **Manage Mods → 曲包动态** 中检查 GameBanana 的 MEGA39+ Custom Songs 和 Diva 云盘（Diva Mod Archive，简称 DMA）的 Song 分类。也可右键本地模组选择“曲包动态与版本关联”，或从 GameBanana Mods、DMA Mods 的曲包卡片进入。

1. **先对上旧包。** “已安装”从 `mod.json` 识别发布页，从 `config.toml` 读取版本。手动安装的包较多时，点“同步完整目录 → 批量关联”。逐项核对候选的标题、作者、目录、发布页和 PV 重合数，勾选确认后才保存。单个包也能点“关联发布页”，粘贴地址或输入编号。纯数字表示 GameBanana，Diva 云盘用 `DMA:134` 这样的格式。
2. **记下实际版本。** 关联不会自动记为最新版。“有新版”表示可比较的版本号更高。“日期待核对”只有旧版元数据日期佐证。“公告有变动”可能来自同版本的文件或公告变化。“记录已装版本”可选择作者当前发布、上一条带版本号的公告或自填旧版本。看不出版本时可以保留“待核对”。
3. **挑选新包。** GameBanana 按首次发布时间显示未读项，初次从最近 30 天开始。DMA 目录提供的是变动时间，第一次同步会记下已有编号，之后只把高于已知最高编号的新条目列为新发布。原有曲包后续变化会进入“近期更新”。已有条目可在“Diva 云盘”中找到。“关注”可跟踪未安装的包。“标为已读”仅移出新发布，“忽略曲包”可在“已忽略”中撤销。
4. **下载并安装或更新。** 在“新发布”“待更新”或“Diva 云盘”选择曲包，在所需的**完整包**旁点“下载并安装”或“下载并更新”。支持公开的 Google Drive 文件和两站的站内压缩包。文件夹链接点“选择文件”，可进入子目录查找文件。若作者的地址没被识别，可点“添加网盘链接”保存到该发布页。
5. **查看结果。** 下载进度和速度显示在底部。通过检查后自动安装、记录版本和来源。Google Drive 要求确认无法扫描的大文件时，在窗口里确认即可。版本或名称不符、来源日期较早、歌曲减少、重装、插件、原有覆盖冲突或选歌音频异常时会暂停核对。点击“取消下载”会清理临时文件，不推进版本。

**更新提醒。** 使用曲包动态后，启动和切换游戏只在后台刷新曲包数字，不再弹出旧管理器、模组和加载器的自动更新提示。主界面的 Update 可主动检查曲包、普通模组和已安装的 DivaModLoader。“跳过本次”保留原安装记录，下次发布再提醒。两站独立缓存，单站暂时无法访问时仍可查看上次的记录。两个站点具有明确跨站链接、名称或作者相符、关联唯一且没有各自独立记录时，管理器会合并显示来源，两个站的编号都能搜到。

**下载限制。** 仅下载用户选择的文件，不读取浏览器 Cookie，不登录网盘。需要授权、超出配额、分享失效或公开页面没有列出文件时，可选择其他来源，或点 ↗ 在浏览器打开并加入“待导入”。下载后也可拖入 ZIP、7z、RAR 或已解压目录。压缩包临时保存在 Mods 同级，需给下载和解压留出空间。文件不超过 100 GiB。中途断流且服务器能验证文件未变化时，当前任务最多尝试两次续传。主动取消或关闭后不会保留下载进度。

**记录位置。** 版本跟踪以两站发布信息为准。管理器不会轮询 Google Drive 内的文件变化。若作者只替换了同一分享链接的内容，请自行核对。跟踪设置、安装历史及目录缓存按 Mods 路径分别保存在 `%LocalAppData%\DivaModManager\SongPacks` 下。分享链接可能包含访问参数，请勿公开跟踪文件。

**更新使用完整包替换。** 仅接受可独立验证的单一完整曲包，不合并增量补丁。新旧曲包需有共同的 PV ID。原目录仅剩两份安装配置、且能匹配原发布页时，允许确认后重新安装。新增的歌曲编号冲突会阻止替换，原有冲突需要复核。更新保留目录名、启用状态和原有加载顺序。自改歌名、图片和其他配置不会自动迁移。原目录完整保存在与 Mods 同级的 `.DivaModManager-Backups\SongPacks` 下，可从安装记录打开。失败时管理器会尝试恢复原目录。手动恢复时先退出游戏和管理器，移出新版目录，再将旧目录放回 Mods 的原位置，并核对版本记录。备份占用磁盘空间，请确认新版可用后再自行清理。

**先试听，再决定是否安装。** 在“已安装”中点“曲目与试听”。对于准备安装或更新的包，可以点“下载试听”，或在已有本地包时点“先试听”。在线试听会先下载完整包到临时目录。查看曲目和“只看新增”后，可直接点“安装此包”或“用此包更新”，无需再次下载。只试听就关闭不会推进版本。

### 模组管理

- 从 GameBanana 或 Diva Mod Archive 浏览、安装和更新模组。
- 拖放本地模组压缩包，调整启用状态和加载顺序。
- 创建、重命名、配置模组，并维护多个 loadout。
- 启动、浏览和刷新以加载器现有设置为准，不重写游戏与模组的 TOML。修改开关、拖动排序或切换配置时，管理器只替换所需字段。读到损坏或被外部改动的配置时会提示检查。
- 根据模组实际目录结构辅助识别 Custom Song、New Classics、Additional Difficulty、Module、Accessory、UI、Sound、Cover 和 Plugin 等类别。作者或下载站提供的 Category 会被保留，本地识别结果不会回写模组文件。

详细识别依据见 [docs/ModClassification.md](docs/ModClassification.md)。

### MEGA39+ 曲包管理与试听

在 **Manage Mods** 点击音符图标查看全部曲包，或右键本地模组选择“曲包管理与歌曲检查”。左侧选曲包，中间搜歌名、作者、PV 编号或文件，右侧可试听、查看检查结果、图片和资源，或编辑歌曲。即使没读到歌曲，能找到数据库的异常目录也会留在列表里。

- 曲库和安装前的试听列表会在歌名旁显示预览图。鼠标停留可看大图和来源。优先取封面，再尝试小图标和背景。能看到图片时仍可能缺少其他槽位。
- 读取 Legacy 和 New Classics 的歌曲、谱面、星级及演唱版本。试听支持 Ogg Vorbis、WAV、进度拖动、音量、切歌和切换人声。作者提供了有效的选歌起点时可以从该位置开始。管理器只播放可读取的本地音轨，不从游戏 CPK 提取音乐。
- 未挂载的子目录可用“查看未加载曲目与试听”先核对内容。缺少曲目、只剩安装记录的目录会单独提示。再次打开或刷新会复用未变动的图集结构，按住 Ctrl 点击“刷新”可全部重读。
- “导入曲包”可先浏览本地 ZIP、7z 或 RAR，再决定是否安装。右上角“曲包动态”可查看在线更新。推荐更新已有包时从“曲包动态”进入，保留发布页和安装记录。
- 点“深度检查”可静音读取每个可试听版本的选歌片段。检查可取消，不启动游戏或加载模组 DLL。选中曲包后点“导出报告”保存该包的结果，选择“全部曲包”后可导出整库。报告含本地路径。

| 遇到的问题 | 优先查看 |
| --- | --- |
| 小图标、封面或背景缺失 | “缺图排查”查看具体缺项，再到“图片”核对来源、Sprite 索引和 FARC |
| 安装后找不到歌曲 | “未显示排查”检查目录嵌套、加载顺序、include、数据库与依赖，再点“同 PV”对照来源 |
| 移到某一首就卡死或退出 | “深度检查”完成后看“选歌风险”，按提示核对选歌时间、音频、演唱版本、谱面、视频和图片档 |

### 修复曲包

在曲包管理中选中一首歌或左侧曲包，点 **修复曲包**。即使只识别到目录，也可以检查能否挂载或重装。退出游戏后再确认写入。

- **重新下载与修复** 可从 GameBanana、Diva 云盘、公开 Google Drive、本地完整包或已有备份检查。下载后可先看预览图、试听和核对新增与移除的歌曲。同版本可按当前 PV 或逐项勾选，补齐确认缺少或损坏的文件。整包重装会先备份整个原目录，再替换本地内容。
- **挂载子目录** 可选择漏掉的曲库或作者提供的可选分包。**调整选歌时间** 根据可验证的本地音轨修正试听起点、缩短过长的片段。
- 完成后自动复查。再次进入修复窗口可查看备份、撤销上次修复。若文件已变化，管理器会停止撤销。备份在 Mods 同级的 `.DivaModManager-Backups\Repairs` 下。异常退出后如出现 **中断恢复**，可以先打开备份再决定是否恢复。

完整排查步骤、规则来源和适用边界见[曲包排查指南](docs/SongLibrary.md)。

## 运行状态与修改保护

“检查”按症状列出线索。“编辑”保留可运行、勉强运行、无法运行三种状态及人工标记。完整歌曲缺少主音频、全部可用谱面或明确声明的视频会影响可用性。未指定视频的完整歌曲按 3D PV 处理。缺图、缺少部分难度或可选演唱版本会提示复核。手动状态不会清除自动检查结果。

同一 PV 的多份 Legacy 定义可能互相覆盖，即使谱面难度或星级不同也应核对。加载器、New Classics、官曲追加谱面和 Eden 依赖分别判断。只凭缺少 Eden Core 不会拦截所有相关歌曲，请以作者发布说明为准。

未登记的谱面、音频、视频、图片和附加参数单独列在“废案资源”，不计入有效难度。仅有音频的 Cover 不会被当成一首新歌。未登记且可能覆盖官曲的 DSC 仍会提示风险。

修改数据库、替换图片或删除歌曲前会在 `%LocalAppData%\DivaModManager\Backups\Songs` 创建备份。歌曲补丁、废案条目、共享库和受保护的官曲扩展会限制编辑或删除。删除会复核跨包引用。替换图片需要可验证的现有 Sprite 和图档，不会只凭一张 PNG 新建索引。

## 使用前须知

- 运行状态是静态检查结果，不等同于实际启动游戏、执行谱面或验证所有插件兼容性。
- 导入、改名、替换图片和删除都会写入模组目录。程序会创建备份，但仍建议在首次使用前另行备份整个 `Mods` 目录。
- 不要在管理器写入过程中移动文件、关闭进程或同时用其他工具修改同一数据库。
- 只从可信来源下载模组。歌曲导入会检查路径穿越、符号链接、资源声明和 PVID，但任何管理器都不能证明未知 DLL 插件安全。

## 从源码构建

需要 Windows x64、Git 和 [.NET 10 SDK](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)。`global.json` 会选择本机最新的稳定版 10.0 SDK。仓库包含按同一框架重新构建的 [MikuMikuLibrary](DivaModManager/ThirdParty/MikuMikuLibrary) 及许可证。

```powershell
dotnet test DivaModManager.sln -c Release
./scripts/pack-release.ps1 -Version 1.6.0-preview.5
```

打包脚本会重新生成 `artifacts/publish` 与 `artifacts/release`，执行依赖审计、测试，并启动打包后的 EXE 验证图片和解压库。可在刚完成测试后加 `-SkipTests` 跳过重复测试。`artifacts/release` 下的 `*-win-x64.zip` 可直接分发，另有调试符号和 `SHA256SUMS.txt`。`BUILD-INFO.txt` 记录提交和实际内置的运行时版本。

在完整解压的程序目录里也可以单独自检。返回码为 0 表示通过。自检不会注册下载协议、读取个人设置或扫描游戏目录。

```powershell
(Start-Process .\DivaModManager.exe -ArgumentList '--verify-install' -Wait -PassThru).ExitCode
```

社区 fork 可以在打包时指定自己的 GitHub Release 仓库。

```powershell
./scripts/pack-release.ps1 -Version 1.6.0-preview.5 `
  -UpdateOwner YOUR_GITHUB_OWNER -UpdateRepository YOUR_REPOSITORY
```

配置了仓库的构建仅在右键 Update 并主动选择“手动检查管理器版本”时查询管理器更新。未配置的构建没有该菜单。

## 发布与许可

- 版本记录：[CHANGELOG.md](CHANGELOG.md)
- 1.6.0-preview.5 [升级与曲包使用说明](docs/RELEASE_NOTES_1.6.0-preview.5.md)
- 1.5.0 发布说明：[docs/RELEASE_NOTES_1.5.0.md](docs/RELEASE_NOTES_1.5.0.md)
- 第三方组件：[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
- 项目许可证：[GNU GPL v3](LICENSE)

原项目及其资源归各自作者所有。“Hatsune Miku”“Project DIVA”“MEGA39+”“Mega Mix+”及相关名称和素材的权利属于其各自权利人；本社区版与 SEGA、Crypton Future Media 或游戏发行方无隶属关系。
