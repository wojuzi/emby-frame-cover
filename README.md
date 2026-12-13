# Emby 帧截封面（FrameCover）

Emby 插件。在 Emby 控制台里挑一部片子，拖进度条到想要的画面，截一帧直接当封面——不用再为了换个封面去截图、裁切、传文件。

支持主图 / 背景图 / 缩略图三种写入位置，支持 `.strm`条目，也支持 **ISO 蓝光原盘**（插件自己解析 UDF，把正片 m2ts 桥接给 ffmpeg，云端 ISO 不用整盘下载）。

## 功能

- **手动挑帧**：片内拖动 / -10s / +1s / 精确秒数，预览满意再写
- **自动 6 张候选帧**：分别在片子的不同区段取点，不满意可无限「换一批」
- **三种写入类型**：主图（poster）/ 背景图（fanart）/ 缩略图（thumb），可手动选
- **裁切**：原图不裁；或者从画面中间强行裁成竖版 2:3 / 横版 16:9 / 方形 1:1；还可以选「自定义区域」，在画面上拖一个绿框自己选位置，框定后再确认裁切
- **保存位置三选**：Emby 元数据目录（默认，不碰媒体文件夹）/ 视频所在媒体目录（写 `poster.jpg`、`fanart.jpg`、`thumb.jpg`）/ 自定义目录（文件名带条目 id，多条不撞名）
- **统一预览**：同一帧同时给出 poster 2:3、fanart 16:9、thumb 16:9 三个位置的落地效果，确认没问题再写
- **`.strm` / 网络直链**：插件自己读 strm 内容，直连抽帧失败自动改走 Emby 代理，不依赖浏览器能不能解码
- **ISO 蓝光原盘**：解析 UDF → 找 `BDMV/STREAM` 主 m2ts → 本地 HTTP 桥接 → ffmpeg 定位抽帧。实测 20GB 云端原盘，首次 5–7 秒出图
- **筛选选项**：选好媒体库后，筛选下拉里能直接切「只看没封面的 / 只看封面文件丢了的 / 只看 STRM」，配合搜索词用来批量补图

## 环境要求

- Emby Server 4.9 / 4.10（开发环境 4.10.3.0，Linux 容器）
- 服务端 ffmpeg（Emby 自带即可）

## 安装（普通用户只看这一节）

**不用编译，不用装 .NET SDK。** 去 [Releases](../../releases) 下载最新的 `FrameCover_x.x.x.x.zip`，解压到 Emby 的插件目录，重启 Emby 就行。里面已经是编译好的 DLL：

Emby 的插件目录（Linux 容器一般是 `/config/plugins`，Windows 是 `%AppData%\Emby-Server\programdata\plugins`）：

```
plugins/
├─ FrameCover.dll
├─ FrameCover.deps.json
└─ FrameCoverDeps/
   ├─ DiscUtils.Core.dll
   ├─ DiscUtils.Streams.dll
   ├─ DiscUtils.Udf.dll
   └─ DiscUtils.Iso9660.dll
```

**DiscUtils 那几个必须放子目录**。直接摊在 `plugins` 根下，Emby 会把它们当成插件逐个反射扫描，启动日志刷一堆 `Could not load file or assembly 'DiscUtils.Streams'`。

放好后重启 Emby，控制台 → 插件 里会出现「帧截封面」。

## 自己编译（改了代码才需要）

仓库里只有源码，DLL 在 Release 附件里，所以想把代码改一改自己用才需要这一步。

先准备 Emby 的服务端程序集 `MediaBrowser.Common.dll`、`MediaBrowser.Controller.dll`、`MediaBrowser.Model.dll`（从 Emby 安装目录的 `system` 文件夹取），然后指定路径编译：

```powershell
# 方式一：环境变量
$env:EMBY_REFS = "D:\emby\system"
dotnet build .\FrameCover\FrameCover.csproj -c Release

# 方式二：直接传参
dotnet build .\FrameCover\FrameCover.csproj -c Release -p:EmbyRefPath=D:\emby\system
```

产物在 `FrameCover\bin\Release\net8.0\`，按上面「安装」一节的目录结构把 `FrameCover.dll` 和 `DiscUtils.*.dll` 拷进插件目录。

## 换台服务器部署

插件里没有写死任何本机路径，插件目录、元数据目录、程序数据目录全部来自 Emby 自己的 `IApplicationPaths` / `IItemRepository`，缓存输出走系统临时目录，所以整包拷到另一台机器就能用。逐条对应一下：

| 依赖项 | 怎么来的 | 换机器要不要改 |
|---|---|---|
| 插件自身路径 | `Assembly.Location` 同级找 `FrameCoverDeps` | 不用，跟着 plugins 目录走 |
| Emby 元数据目录 | `item.GetInternalMetadataPath()` | 不用 |
| ffmpeg / ffprobe | 先读 Emby 的 ffmpeg 配置，再按 `plugins/../ffmpeg`、`programdata/ffmpeg`、`system/bin`、`/usr/bin`、`/usr/local/bin`、`/opt/emby-server/bin`、`C:\Program Files\Emby-Server\system` 依次兜底 | 不用 |
| 抽帧临时文件 | `Path.GetTempPath()` | 不用 |
| ISO 桥接 | `TcpListener(IPAddress.Loopback, 0)` 随机端口，只监听本机 | 不用，不会撞端口 |
| 前端页面 | 全部走 Emby 的 `ApiClient.getUrl` 相对地址 | 不用，不写死 IP 和端口 |
| 数据库 | 不直接读写 Emby 数据库，只走公共 API | 不用 |

需要人看一眼的只有两处，都在插件配置里：

1. **`EmbyBaseUrl`** 默认 `http://127.0.0.1:8096`。容器里 Emby 内部 HTTP 端口默认就是 8096，外部端口映射不影响这个值；只有你改过 Emby 自身的内部监听端口才要跟着改。它只用于「strm 直连失败时改走 Emby 代理」这一条兜底路径。
2. **`EmbyApiKey`** 默认空。同一台机器上的 API Key 换服务器后无效，这时候重新生成一个填进去即可。不填也不影响普通文件和 ISO 的抽帧。

**迁到新机器的最小步骤**：拷 `FrameCover.dll` + `FrameCoverDeps/` → 重启 Emby → 打开插件页点一次「检测 ffmpeg」看路径是否正常 → 随便挑一部非 strm 的片子截一帧验证。全程不需要改配置。

## 配置

控制台 → 插件 → 帧截封面：

| 配置项 | 默认 | 说明 |
|---|---|---|
| DefaultWidth | 0 | 输出宽度，0 = 原画 |
| JpegQuality | 2 | ffmpeg `-q:v`，1 最好 31 最差 |
| DefaultImageType | Primary | 默认写入类型 |
| ImageSaveMode | metadata | 默认保存位置：metadata（Emby 元数据目录）/ media（视频所在媒体目录）/ custom（自定义目录） |
| CustomImageDir | 空 | `custom` 模式用的目录，留空则该模式不可用 |
| DefaultCrop | 空 | 默认裁切：空 = 原图 / poster = 2:3 / backdrop = 16:9 / square = 1:1 |
| SaveToMediaFolders | false | 老开关，仅在 `ImageSaveMode` 为空时生效（兼容旧配置） |
| TimeoutSeconds | 120 | 单次抽帧超时 |
| EmbyApiKey | 空 | 直连失败时走 Emby 代理要用的 API Key |
| EmbyBaseUrl | http://127.0.0.1:8096 | 容器内访问自己的地址 |

界面上三个下拉（写入为 / 裁切 / 保存到）会覆盖这些默认值，配置主要给「不打开页面、直接调接口」的场景兜底。

## 工作原理

1. 条目 → 解析出真实视频地址（`.strm` 读文件内容，普通条目取 `Path`）
2. 服务端 ffmpeg 抽帧，`-ss` 先输入定位、失败再输出定位，`-map 0:V:0` 避开内嵌封面图；需要竖版时在同一个滤镜链里先 `crop` 再 `scale`，只编码一次
3. 图片按所选位置写盘（元数据目录 / 媒体目录 / 自定义目录），再登记到条目并落库
4. 写库后回读校验：Emby 后台跑元数据刷新时可能用旧副本盖掉登记，没保住会自动重试

ISO 的情况额外三步：HTTP Range 按需读镜像 → DiscUtils 解析 UDF 找到 `BDMV/STREAM` 里体积最大的 `.m2ts` → 在 `127.0.0.1` 起一个支持 Range 的小服务给 ffmpeg 播。解析结果缓存 10 分钟，期间换时间点抽帧不用重新解析。

## 已知限制

- ISO 只能取正片主 m2ts，花絮抽不到；DVD 结构（VIDEO_TS）和数据盘 ISO 不支持
- 裁切框是固定比例的（跟着写入类型走），只能拖着挪位置，不能拉大拉小；要别的比例就换写入类型或改用预设裁切
- 裁切后画面会变窄，原本在画面边缘的人物可能被裁掉，所以留了统一预览先看效果
- HDR 片源抽出来的帧偏灰（没做色调映射，HDR→SDR 很吃 CPU）
- 浏览器直连 https 源可能被证书/跨域挡住，只影响页面里的预览播放器，不影响截图
- 远程大文件定位到非关键帧时偶尔要十几秒

## 常见问题

**点了「应用为封面」没变化？**
先 Ctrl+F5 刷插件页，再点「刷新列表」（列表有 5 分钟缓存）。如果日志里有 `图片写库后被覆盖` 说明撞上了元数据刷新，插件会自动重试；连续失败就把日志发出来。

**ISO 抽帧报「没有 BDMV 目录」？**
这个 ISO 是 DVD 或数据盘，不是蓝光原盘结构，抽不了。

**列表里有条目显示「封面文件丢了」？**
Emby 库里登记了图片路径但磁盘上没有（多半是路径变过或刮削失败）。用本插件在那一条上截一帧应用即可，或者在 Emby 里删掉失效的图片登记。

## License

MIT
