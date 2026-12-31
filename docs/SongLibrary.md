# MEGA39+ 曲包排查指南

适用于 Windows 版 DivaModManager 1.6.0-preview.3。规则复核日期为 2026-12-31。管理器读取本地文件和加载配置，不启动游戏，不执行曲包 DLL。界面上的风险是供复核的线索。运行结果还取决于游戏版本、DLC、插件及实际加载内容。

## 从哪里开始

在 **Manage Mods** 点击音符图标。右键模组选“曲包管理与歌曲检查”可以直接进入该包。选中一首歌后，右侧的“检查”显示建议和文件位置，“图片”显示三个图片槽位，“资源”列出文件，“编辑”保留自动判断和人工标记。

| 现象 | 第一处检查 | 下一步 |
| --- | --- | --- |
| 歌曲没有图 | **缺图排查** | 看缺的是小图标、封面还是背景。能预览但游戏仍缺图时，查登记名、图集与编号冲突 |
| 整包或部分歌不显示 | **未显示排查** | 先看左侧未加载、未识别的目录，再按 PV 编号看同一首歌的其他来源和依赖 |
| 光标移到歌名就退出、黑屏或卡住 | **深度检查 → 选歌风险** | 先看该歌的试听时间、具体演唱版本、音频及图片档，再检查视频与实际选中的难度 |
| 单独启用正常，一起用就出问题 | **覆盖冲突 → 同 PV** | 看优先来源，再核对替换音轨、Sprite 编号、玩法列表和插件是否按预期合并 |

**导出报告**保存所选曲包的全部结果。先点左侧“全部曲包”可导出整库。报告包含本地文件路径，分享前请检查。上方筛选计数按检查记录统计，同一 PV 在不同来源可出现多次，完全没有解析出歌曲的异常目录也会计入对应排查项。每个包的首数按 PV 编号去重，不含未登记的废案资源。

扫描时，零散的模板字段、未登记的谱面和资源单独列出，不计入不同 PV 的总数。左侧还能看到未挂载的曲库和只剩安装记录的空目录。曲包动态通过安装记录或完整曲包结构识别目录，因此两个窗口的总数可能不同。

## 一、缺图

1. 先确认是否另有图片分包，是否与曲包版本匹配，是否在本次配置下启用。检查 `rom/2d`、`mod_spr_db.bin` 和图片 FARC 的实际位置。请勿直接删除共享图集。
2. 管理器分别查小图标、封面和背景，尝试把 Sprite 登记对应到实际图档、贴图和截取区域。能读到文件名仍可能存在索引错误、贴图编号越界或目录为空。不同 Sprite 名或不同图档共用同一编号时，会显示冲突来源。
3. DML 0.0.16 支持 `spr_sel_pvtmb_包名.farc`。查找 PV 42 的小图标时会先找 `SPR_SEL_PVTMB_042`，再处理可选的 `_EX`。如果多个包使用 `spr_sel_pvtmb.farc`，检查是否安装作者要求的图集合并插件，或是否已有适配独立图集的新版本。单改文件名可能破坏登记关系。
4. “图片”只允许替换能确认属于该包的现有资源。没有可验证的 Sprite 时，优先补齐原作者对应的图档与索引。管理器不会凭一张 PNG 创建缺失的索引，也不会修改来自其他包的共享缓存。
5. [MegaMixThumbnailManager 0.2.x 的处理逻辑](https://github.com/jozsefsallai/MegaMixThumbnailManager/blob/a20aa4c3cebd560b61f5453b74435c4b9fbba47e/MegaMixThumbnailManager/Backend/ThumbnailManager.cs#L234-L288) 会给缺失缩略图的歌曲共用一张默认图。管理器核对插件是否在首位、缓存索引与图集是否对应，以及多个 PV 是否共用末张贴图的固定区域。另有登记正确、贴图有效的独立图集时，只显示说明。缓存取决于上次运行结果，仍需核对游戏画面。
6. 图片索引与图集的位置不符时，唯一匹配的名称有时仍可用于预览。此时禁止按错误位置写回。常见格式扫描时按 [SpriteSet 的定义](https://github.com/blueskythlikesclouds/MikuMikuLibrary/blob/82380f1e40bbcf07d19c4ac8d0bdb95845be3628/MikuMikuLibrary/Sprites/SpriteSet.cs) 读取名称和区域，并核对贴图层级的数据范围。单个内部文件的解压上限为 1 GiB。
7. 为加快下次启动后的扫描，程序把最多 8,192 份有效图集结构保存在 `%LocalAppData%\DivaModManager\SongPacks` 对应目录的 `artwork-v1.json` 中。文件只含索引、名称及尺寸等信息，不保存图片。每次重新检查加载配置，并按路径、文件大小、创建和修改时间复用未变动的图集。若文件被替换但这些信息没变，按住 Ctrl 点击“刷新”可强制重读。缓存损坏或被移除时会自动重建。

依据见 [DML 图集说明](https://github.com/blueskythlikesclouds/DivaModLoader/blob/0abc2c89229c4b307bfa1555656c54c2e5cff480/README.md#mod-thumbnail-loading)、[缩略图读取代码](https://github.com/blueskythlikesclouds/DivaModLoader/blob/0abc2c89229c4b307bfa1555656c54c2e5cff480/Source/DivaModLoader/ThumbnailLoader.cpp) 和 [0.0.16 发布说明](https://github.com/blueskythlikesclouds/DivaModLoader/releases/tag/v0.0.16)。

## 二、没有出现在游戏里

### 先查目录和顺序

常见的单包布局如下。若作者把资源分在多个子目录，请保留作者的 `include` 结构。

```text
游戏目录/
  config.toml
  Mods/
    示例曲包/
      config.toml
      rom/
        mod_pv_db.txt
        script/
        sound/song/
        2d/
```

- 游戏目录的 `config.toml` 决定加载器开关、Mods 路径和 `priority`。有明确的非空优先列表时，DML 只加载列出的模组，列表靠前的优先。无列表时管理器按目录名估算顺序。改过配置后请先保存，再在曲包管理中点“刷新”。
- 模组自己的 `config.toml` 决定启用状态、`include` 和 `dll`。上例中通常应有 `include = ["."]`。纯插件可以不挂载文件目录。多套一层解压目录、路径写错或 TOML 无法解析时，左侧仍会尽量列出异常目录供定位。查找额外套层有深度和目录数量限制。
- 选中没有挂载的曲包后，可点“查看未加载曲目与试听”核对内层数据库。此操作不会改动 `include`。若每个子包有自己的 `config.toml`，先按作者说明核对哪些子包需要单独安装。若只剩 `config.toml` 和 `mod.json`，通过原发布页核实完整包，再确认是否备份并重新安装。
- 启动和普通刷新不重写游戏或模组的 TOML。主动切换配置会应用该配置的顺序和开关。加载器把空的 `priority` 当作扫描所有目录，因此停用清单中最后一个模组时会保留原清单限制。出现配置解析错误时优先检查文本和编码，避免用默认配置覆盖作者选项。
- 若只有某一首缺失，查 `pv_编号.song_name`、`difficulty.难度.length` 和各有效槽位的 `script_file_name`。大于或等于有效长度的模板字段不会自动变成可用难度。相同编号可以有不同的前导零，搜索时可用数字 PV ID。
- 先点“同 PV”再看两份 `mod_pv_db.txt`。即使歌名、星级、难度不同，独立 Legacy 定义仍可能整条覆盖。DML 自 0.0.12 起移除了原先的日期判断，旧教程里的改日期建议不适用于这些版本。管理器显示预计优先来源。检测到 Patch PV DB 等合并插件时，请按实际生成的记录复核。

依据见 [DML 配置](https://github.com/blueskythlikesclouds/DivaModLoader/blob/0abc2c89229c4b307bfa1555656c54c2e5cff480/Source/DivaModLoader/Config.cpp)、[模组加载](https://github.com/blueskythlikesclouds/DivaModLoader/blob/0abc2c89229c4b307bfa1555656c54c2e5cff480/Source/DivaModLoader/ModLoader.cpp)、[数据库顺序](https://github.com/blueskythlikesclouds/DivaModLoader/blob/0abc2c89229c4b307bfa1555656c54c2e5cff480/Source/DivaModLoader/DatabaseLoader.cpp)、[0.0.12 变更](https://github.com/blueskythlikesclouds/DivaModLoader/releases/tag/v0.0.12) 和 [Patch PV DB 的合并范围](https://github.com/deorth-kku/patch_pv_db/blob/b689de861180a445f976a83fa8b6091cf3534417/README.md)。

### 再查玩法、原曲和依赖

- **只有高难度的歌** 可能受游戏的 Hard 通关条件影响。没有可用 Hard、只有 Extreme 或 Ex Extreme，且没有检测到启用的 `ExPatch.dll` 时，会同时提示未显示与依赖。已有解锁或其他插件可能改变结果。请按[作者说明](https://gamebanana.com/mods/388083)核对，管理器不会修改存档或插件设置。
- **仅有 Extra 槽位的谱面** 可以只填写 `extreme.1`。长度为 2 且第 1 号槽位明确声明 extra、基础槽位完全没有字段时，不会凭空推断缺少基础谱面。若第 0 号槽位已有谱面声明，则核对相应脚本。

- **New Classics** 从 `rom/nc_db.toml` 的 `[[songs]]` 读取正整数 `id`。复核过的版本使用 `[[songs.ex_extreme]]` 这样的平铺键，支持 `ARCADE`、`CONSOLE`、`MIXED`，省略时默认为 `ARCADE`。每个难度最多读取三项，相同玩法的重复项可能替换前一项。同一 PV 和难度的后续定义还可能清空已有玩法列表。检查基础歌曲、插件文件和配置。管理器能读取 `mod_nc_pv_db.txt` 的标题不代表游戏此时已经加载该记录。详见 [New Classics 数据库实现](https://github.com/mrcloverthecoder/nc/blob/c41d4f1c7113ff44dbc7afb888803ea252e201f6/src/db.cpp) 和 [作者发布页](https://divamodarchive.com/post/169)。
- **官曲和追加难度** 可以有意复用已有编号。管理器识别明确登记的 New Classics 谱面，以及部分能验证的 Legacy Extra Extreme 扩展。对普通 Legacy 包，要求原音频和基础 Extreme 引用符合官曲路径，包中没有替换这两项，`extreme.1` 标记为 extra，长度至少为 2，且新增 DSC 文件处于对应标准路径。其余覆盖需要复核。该判断是管理器的保守约定，不涵盖所有作者方案。参考 [GameBanana 追加难度分类](https://gamebanana.com/mods/cats/25910) 和 [DMA 的 PV 登记表](https://divamodarchive.com/pv_spreadsheet)。站点登记会变化，例如 PV 2119 仅给出复核提示，不因该登记单独阻止安装。
- **Eden** 的各发行包有各自依赖。[Eden Core](https://gamebanana.com/mods/478684)、[Eden X](https://gamebanana.com/mods/478667) 和 [Heavy Metal](https://gamebanana.com/mods/478647) 的发布信息可用于核对版本和要求。[DIVAScores 的说明](https://divascores.net/help/eden/doineed) 对用途另有区分。管理器未发现完整 Core 时会提示核对，缺失具体谱面或媒体仍按实际资源判定。

## 三、选中歌曲时卡住或退出

1. 点“深度检查”。管理器会读取本地可试听音轨，检查 Ogg 页序、校验和、Vorbis 头及结尾，并在选歌起点附近静音解码约一秒。检查每个能读取的演唱版本，不经过扬声器。大曲库需要读取较多文件，可取消并保留上一次扫描结果。
2. 看 `sabi.start_time` 和 `sabi.play_time`。两者按秒解释。若主音轨正常但合唱音轨更短，同一选歌起点可能只在合唱版越界。可在右侧切换演唱版本，比较从头播放和“从选歌位置试听”的结果。先核对音频补丁、原包和数据库版本，避免直接覆盖文件。
3. 查“资源”中的主音频、`another_song`、视频、DSC 路径及“图片”中的图档。常规扫描会读媒体和谱面文件头，提示缺失、空文件及无法识别的格式。无视频声明的完整歌曲按 3D PV 对待。一个难度缺失时，其他难度仍有可能可用。仅图像缺失不能证明崩溃原因。
4. 若检查正常但游戏仍退出，先备份。在独立配置中只启用这个包和作者要求的依赖，记录具体 PV、难度、演唱版本和发生时机。单独启用正常时，逐批加回图片包、翻唱、歌词、玩法插件和其他曲包，每次只改变一组。若单独也复现，请用同版本完整包复查并向作者提供经过脱敏的报告。

常规扫描会检查 Ogg 文件末尾是否有至少 64 KiB 连续零字节。深度检查会对全部 Ogg 页做 CRC 校验，再试读选歌位置。选择“选歌风险优先”排序可先看解码失败的音轨。谱面文件头还会识别常见日期编码，参考 [New Classics 的 DSC 格式判断](https://github.com/mrcloverthecoder/nc/blob/c41d4f1c7113ff44dbc7afb888803ea252e201f6/src/game/dsc.cpp#L111-L127)。文件头通过检查不能保证后续每条指令都有效。

曲包字段可参照 [MM+ 歌曲制作指南](https://gamebanana.com/tuts/15681)。音频检查依据 [Ogg 封装规范](https://www.rfc-editor.org/rfc/rfc3533.html) 和 [Vorbis I 规范](https://xiph.org/vorbis/doc/Vorbis_I_spec.html)。管理器支持单路 Ogg Vorbis 与常见 WAV，采样率 8–192 kHz，支持单声道、立体声和四声道。四声道试听会将两对左右声道混合成一对，不改原文件。无法由管理器解码也可能是格式支持差异。此检查没有执行完整谱面、解码所有视频帧、检验全部游戏资源或验证插件组合。

## 四、试听、更新和备份

### 批量核对以前装过的曲包

1. 在“曲包动态”点“同步完整目录”，完成后点“批量关联”。管理器按本机目录、包名及作者匹配 GameBanana 和 Diva 云盘。若有 Diva 云盘条目，会读取公开的 [PV 登记表](https://divamodarchive.com/pv_spreadsheet)，缓存 24 小时。失败时继续使用旧缓存或按名称匹配。本机目录和歌曲清单不上传。
2. “PV 重合”按本地非官曲中同时声明标题与主音频的编号计算。登记表可能不完整，同一编号也可能被复用。零重合会突出显示。使用“勾选名称和作者一致项”仅选中当前筛选下两边都唯一的候选。有可比的登记表时，还要求至少一半本地编号相符。其余请逐个核对链接。
3. 勾选并确认后，仅保存关联。若已装版本不明，可暂时保留。已确认的安装版本、跳过的公告、关注和忽略分别保存。明确版本号升高才显示版本箭头，旧元数据日期较早的条目单独显示“日期待核对”。

### 从试听到更新

- “曲包动态 → 已安装 → 曲目与试听”读取所选包内的文件。“曲包管理”还会显示按配置解析到的跨包音轨。只有游戏内音频的追加难度可能没有可试听文件。管理器可以核对本机游戏资源目录索引，不提取或播放游戏 CPK 里的音乐。
- ZIP 预览优先读曲目，在选择播放时解开对应音轨。7z 和 RAR 预览可能需要顺序读取并暂存多条音轨。在线“下载试听”会先下载所选完整包，请预留足够空间。关闭预览会释放临时文件，单独试听不会写入安装记录。
- “只看新增”按新旧包的 PV ID 集合比较。换编号会计入增减，同一编号下改名、改谱或更换音轨不会算作新增。合集、记录不完整或找不到对应旧包时，可能无法显示差异。
- 曲包动态在独立临时目录里检查完整包，静音核对选歌音轨。发现选歌风险会暂停自动安装，确认窗口显示最多三条线索。新出现的完整歌曲编号冲突会阻止导入。与旧版相同的已有冲突会列出待核对编号。取消不会替换原包或记录新版本。
- 在“曲包动态”完成整包更新后，可从“安装记录”打开 Mods 同级的 `.DivaModManager-Backups\SongPacks`。还原前先退出游戏和管理器，将新版移出 Mods，再把旧包放回原位置。歌曲和图片编辑备份另存在 `%LocalAppData%\DivaModManager\Backups\Songs`。
- 手动标记只改变显示和状态筛选，不会隐藏自动检查。更多分类与保护细则见 [ModClassification.md](ModClassification.md)。
