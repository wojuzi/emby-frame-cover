using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;

namespace FrameCover
{
    [Route("/FrameCover/Libraries", "GET")]
    public class GetFrameLibraries { }

    [Route("/FrameCover/Items", "GET")]
    public class GetFrameItems
    {
        public long LibraryId { get; set; }
        public string Search { get; set; }
        public int StartIndex { get; set; }
        public int Limit { get; set; }
        public bool OnlyStrm { get; set; }
        public bool OnlyNoImage { get; set; }
        public bool OnlyBroken { get; set; }
    }

    [Route("/FrameCover/Info", "GET")]
    public class GetFrameInfo
    {
        public long ItemId { get; set; }
        public bool Probe { get; set; }
    }

    [Route("/FrameCover/Capture", "POST")]
    public class FrameCaptureRequest
    {
        public long ItemId { get; set; }
        public double Seconds { get; set; }
        public int Width { get; set; }
        public int Quality { get; set; }
        public string Crop { get; set; }        // null=原画 / poster(2:3) / backdrop(16:9) / square(1:1) / rect(手动框选)
        public double RectX { get; set; }       // Crop=rect 时的归一化矩形（0~1）
        public double RectY { get; set; }
        public double RectW { get; set; }
        public double RectH { get; set; }
    }

    [Route("/FrameCover/Apply", "POST")]
    public class FrameApplyRequest
    {
        public long ItemId { get; set; }
        public double Seconds { get; set; }
        public int Width { get; set; }
        public int Quality { get; set; }
        public string ImageType { get; set; }
        public string Crop { get; set; }
        public double RectX { get; set; }
        public double RectY { get; set; }
        public double RectW { get; set; }
        public double RectH { get; set; }
        public string SaveMode { get; set; }     // metadata / media / custom
        public string SaveDir { get; set; }      // SaveMode=custom 时的目录
    }

    public class FrameApplyImage
    {
        public string ImageType { get; set; }
        public double Seconds { get; set; }
        public int Width { get; set; }
        public int Quality { get; set; }
        public string Crop { get; set; }
        public double RectX { get; set; }
        public double RectY { get; set; }
        public double RectW { get; set; }
        public double RectH { get; set; }
    }

    // 一次性把 poster / fanart / thumb 各自那一帧写进去，每张可以有自己的时间点和裁切矩形
    [Route("/FrameCover/ApplyAll", "POST")]
    public class FrameApplyAllRequest
    {
        public long ItemId { get; set; }
        public string SaveMode { get; set; }
        public string SaveDir { get; set; }
        public List<FrameApplyImage> Images { get; set; }
    }

    public class FrameCoverService : IService
    {
        private readonly ILibraryManager _libraryManager;
        private readonly IProviderManager _providerManager;
        private readonly IMediaEncoder _mediaEncoder;
        private readonly IFfmpegManager _ffmpegManager;
        private readonly IFileSystem _fileSystem;
        private readonly IApplicationPaths _appPaths;
        private readonly ILogger _logger;

        private sealed class ItemDto
        {
            public long Id;
            public string Name;
            public int Year;
            public string Type;
            public bool IsStrm;
            public bool HasImage;      // 数据库里有封面登记
            public string ImageState;  // ok / missing / broken
            public double Runtime;
        }

        private sealed class LibCache
        {
            public DateTime At;
            public List<ItemDto> All;
        }

        private static readonly ConcurrentDictionary<long, LibCache> Cache = new ConcurrentDictionary<long, LibCache>();

        public FrameCoverService(ILibraryManager libraryManager, IProviderManager providerManager,
            IMediaEncoder mediaEncoder, IFfmpegManager ffmpegManager, IFileSystem fileSystem,
            IApplicationPaths appPaths, ILogger logger)
        {
            _libraryManager = libraryManager;
            _providerManager = providerManager;
            _mediaEncoder = mediaEncoder;
            _ffmpegManager = ffmpegManager;
            _fileSystem = fileSystem;
            _appPaths = appPaths;
            _logger = logger;
        }

        private static PluginConfiguration Cfg => Plugin.Instance?.Configuration ?? new PluginConfiguration();

        private FrameGrabber Grabber()
        {
            string enc = null, det = null;

            // 4.10 起推荐 IFfmpegManager；老属性仍作兜底
            try
            {
                var cfg = _ffmpegManager?.FfmpegConfiguration;
                if (cfg != null)
                {
                    enc = cfg.EncoderPath;
                    det = cfg.DetectPath;
                }
            }
            catch (Exception ex) { _logger.Debug("[FrameCover] 读 ffmpeg 配置失败: " + ex.Message); }

            if (string.IsNullOrWhiteSpace(enc))
            {
                try { enc = _mediaEncoder?.EncoderPath; } catch { }
            }
            if (string.IsNullOrWhiteSpace(det))
            {
                try { det = _mediaEncoder?.DetectPath; } catch { }
            }

            var ffmpeg = FfmpegLocator.Pick(enc, "ffmpeg", _appPaths);
            var ffprobe = FfmpegLocator.PickProbe(ffmpeg, det, _appPaths);
            if (!string.Equals(ffmpeg, _lastFfmpeg, StringComparison.Ordinal))
            {
                _lastFfmpeg = ffmpeg;
                _logger.Info("[FrameCover] 使用 ffmpeg: " + ffmpeg + " / " + ffprobe);
            }
            return new FrameGrabber(ffmpeg, ffprobe);
        }

        private string _lastFfmpeg;

        private static ImageType ParseImageType(string s, out bool ok)
        {
            ok = true;
            ImageType t;
            if (!string.IsNullOrWhiteSpace(s) && Enum.TryParse(s, true, out t))
            {
                if (t == ImageType.Primary || t == ImageType.Backdrop || t == ImageType.Thumb) return t;
            }
            ok = false;
            return ImageType.Primary;
        }

        private string ProxyUrl(BaseItem item)
        {
            var cfg = Cfg;
            if (string.IsNullOrWhiteSpace(cfg.EmbyApiKey) || string.IsNullOrWhiteSpace(cfg.EmbyBaseUrl)) return null;
            return cfg.EmbyBaseUrl.TrimEnd('/') + "/Videos/" + item.InternalId +
                   "/stream?static=true&api_key=" + Uri.EscapeDataString(cfg.EmbyApiKey.Trim());
        }

        // ---------------- 媒体库 / 条目列表 ----------------

        public object Get(GetFrameLibraries request)
        {
            var list = new List<object>();
            try
            {
                foreach (var vf in _libraryManager.GetVirtualFolders())
                {
                    long id = 0;
                    long.TryParse(vf.ItemId, out id);
                    if (id <= 0) continue;
                    list.Add(new
                    {
                        id = vf.ItemId,
                        name = vf.Name,
                        collectionType = vf.CollectionType ?? ""
                    });
                }
            }
            catch (Exception ex) { _logger.Error("[FrameCover] 列媒体库失败: " + ex.Message); }
            return new { success = true, data = list };
        }

        private List<ItemDto> LoadItems(long libraryId)
        {
            LibCache entry;
            if (Cache.TryGetValue(libraryId, out entry) && (DateTime.UtcNow - entry.At).TotalMinutes < 5)
                return entry.All;

            var all = new List<ItemDto>();
            try
            {
                var q = new InternalItemsQuery
                {
                    Recursive = true,
                    MediaTypes = new[] { "Video" },
                    IsFolder = false,
                    EnableTotalRecordCount = false
                };
                if (libraryId > 0) q.AncestorIds = new[] { libraryId };

                var items = _libraryManager.GetItemList(q) ?? Array.Empty<BaseItem>();
                foreach (var it in items)
                {
                    if (it == null) continue;
                    var path = it.Path ?? "";
                    var state = ImageStateOf(it);
                    all.Add(new ItemDto
                    {
                        Id = it.InternalId,
                        Name = it.Name ?? "",
                        Year = it.ProductionYear ?? 0,
                        Type = it.GetType().Name,
                        IsStrm = path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase),
                        HasImage = state != "missing",
                        ImageState = state,
                        Runtime = it.RunTimeTicks.HasValue ? it.RunTimeTicks.Value / 10000000.0 : 0
                    });
                }
                all = all.OrderBy(x => x.Name, StringComparer.CurrentCulture).ToList();
            }
            catch (Exception ex) { _logger.Error("[FrameCover] 取条目失败: " + ex.Message); }

            Cache[libraryId] = new LibCache { At = DateTime.UtcNow, All = all };
            return all;
        }

        public object Get(GetFrameItems request)
        {
            if (request.LibraryId <= 0)
                return new { success = false, message = "先选一个媒体库", total = 0, start = 0, data = new object[0] };

            var all = LoadItems(request.LibraryId);
            IEnumerable<ItemDto> seq = all;
            if (request.OnlyStrm) seq = seq.Where(x => x.IsStrm);
            // broken = 库里登记了封面但文件已经不在了（脏数据），比 OnlyNoImage 更窄
            if (request.OnlyBroken) seq = seq.Where(x => x.ImageState == "broken");
            else if (request.OnlyNoImage) seq = seq.Where(x => x.ImageState != "ok");

            var search = (request.Search ?? "").Trim();
            if (search.Length > 0)
            {
                var parts = search.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                seq = seq.Where(x => parts.All(p => x.Name.IndexOf(p, StringComparison.CurrentCultureIgnoreCase) >= 0));
            }

            var filtered = seq.ToList();
            int start = Math.Max(0, request.StartIndex);
            int limit = request.Limit > 0 ? Math.Min(request.Limit, 200) : 60;

            var page = filtered.Skip(start).Take(limit).Select(x => new
            {
                id = x.Id.ToString(),
                name = x.Name,
                year = x.Year,
                type = x.Type,
                isStrm = x.IsStrm,
                hasImage = x.HasImage,
                imageState = x.ImageState,
                runtime = x.Runtime
            }).ToList();

            return new { success = true, total = filtered.Count, start = start, data = page };
        }

        // ok = 有图且文件在；missing = 压根没登记；broken = 登记了但文件不见了（DB 脏数据）
        private string ImageStateOf(BaseItem item)
        {
            try
            {
                var info = item.GetImageInfo(ImageType.Primary, 0);
                var p = info?.Path;
                if (string.IsNullOrEmpty(p)) return item.HasImage(ImageType.Primary, 0) ? "broken" : "missing";
                if (p.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "ok";
                return _fileSystem.FileExists(p) ? "ok" : "broken";
            }
            catch
            {
                return item.HasImage(ImageType.Primary, 0) ? "ok" : "missing";
            }
        }

        // ---------------- 单条目信息（地址解析 + 时长探测） ----------------

        public object Get(GetFrameInfo request)
        {
            var item = _libraryManager.GetItemById(request.ItemId);
            if (item == null) return new { success = false, message = "条目不存在" };

            var src = SourceResolver.Resolve(item);
            double duration = item.RunTimeTicks.HasValue ? item.RunTimeTicks.Value / 10000000.0 : 0;
            int w = 0, h = 0;
            string probeLog = "";
            bool probed = false;

            if (request.Probe)
            {
                try
                {
                    probed = Grabber().Probe(src, Math.Min(45, Cfg.TimeoutSeconds), out var pd, out w, out h, out probeLog);
                    if (pd > 0) duration = pd;
                }
                catch (Exception ex) { probeLog = ex.Message; }
            }

            return new
            {
                success = !string.IsNullOrEmpty(src.Input),
                message = string.IsNullOrEmpty(src.Input) ? (src.Note ?? "没能解析出视频地址") : "",
                data = new
                {
                    id = item.InternalId.ToString(),
                    name = item.Name,
                    kind = src.Kind,
                    kindText = src.KindText,
                    isStrm = src.IsStrm,
                    isHttp = src.IsHttp,
                    strmContent = src.StrmContent ?? "",
                    sourceMasked = SourceResolver.Masked(src.Input),
                    directUrl = src.IsHttp ? src.Input : "",
                    duration = duration,
                    width = w,
                    height = h,
                    hasPrimary = item.HasImage(ImageType.Primary, 0),
                    probed = probed,
                    probeLog = probeLog
                }
            };
        }

        // ---------------- 截取一帧 ----------------

        public object Post(FrameCaptureRequest request)
        {
            var item = _libraryManager.GetItemById(request.ItemId);
            if (item == null) return new { success = false, message = "条目不存在" };

            var cfg = Cfg;
            var src = SourceResolver.Resolve(item);
            if (string.IsNullOrEmpty(src.Input))
                return new { success = false, message = src.Note ?? "没能解析出视频地址" };

            int width = request.Width > 0 ? request.Width : cfg.DefaultWidth;
            int quality = request.Quality > 0 ? request.Quality : cfg.JpegQuality;

            try
            {
                string log;
                var cropFilter = FrameGrabber.CropFilter(request.Crop, request.RectX, request.RectY, request.RectW, request.RectH);
                var bytes = Grabber().Capture(src, request.Seconds, width, quality, cfg.TimeoutSeconds, ProxyUrl(item), cropFilter, out log);
                if (bytes == null || bytes.Length == 0)
                {
                    _logger.Error("[FrameCover] 抽帧失败 " + item.Name + ": " + log);
                    return new { success = false, message = "抽帧失败：" + log, log };
                }

                int w = 0, h = 0;
                FrameGrabber.JpegSize(bytes, out w, out h);
                return new
                {
                    success = true,
                    image = Convert.ToBase64String(bytes),
                    mime = "image/jpeg",
                    seconds = request.Seconds,
                    width = w,
                    height = h,
                    bytes = bytes.Length,
                    sourceMasked = SourceResolver.Masked(src.Input),
                    kindText = src.KindText,
                    log
                };
            }
            catch (Exception ex)
            {
                _logger.Error("[FrameCover] 抽帧异常: " + ex);
                return new { success = false, message = "抽帧异常：" + ex.Message };
            }
        }

        // ---------------- 落盘为封面 ----------------

        public object Post(FrameApplyRequest request)
        {
            var item = _libraryManager.GetItemById(request.ItemId);
            if (item == null) return new { success = false, message = "条目不存在" };

            var cfg = Cfg;
            var src = SourceResolver.Resolve(item);
            if (string.IsNullOrEmpty(src.Input))
                return new { success = false, message = src.Note ?? "没能解析出视频地址" };

            bool typeOk;
            var type = ParseImageType(request.ImageType, out typeOk);
            if (!typeOk)
            {
                // 用户明确说了别的类型但不合法时，仍按默认走，同时提示
                type = ParseImageType(cfg.DefaultImageType, out _);
            }

            int width = request.Width > 0 ? request.Width : cfg.DefaultWidth;
            int quality = request.Quality > 0 ? request.Quality : cfg.JpegQuality;

            byte[] jpeg;
            string log;
            try
            {
                var cropFilter = FrameGrabber.CropFilter(request.Crop, request.RectX, request.RectY, request.RectW, request.RectH);
                jpeg = Grabber().Capture(src, request.Seconds, width, quality, cfg.TimeoutSeconds, ProxyUrl(item), cropFilter, out log);
            }
            catch (Exception ex)
            {
                _logger.Error("[FrameCover] 应用时抽帧异常: " + ex);
                return new { success = false, message = "抽帧异常：" + ex.Message };
            }

            if (jpeg == null || jpeg.Length == 0)
            {
                _logger.Error("[FrameCover] 应用时抽帧失败 " + item.Name + ": " + log);
                return new { success = false, message = "抽帧失败：" + log, log };
            }

            var savedPath = SaveImage(item, jpeg, type, request.SaveMode, request.SaveDir);
            if (string.IsNullOrEmpty(savedPath))
                return new { success = false, message = "帧已截出，但写入图片失败（看看 Emby 日志 ImageSaver 相关报错）" };

            // 补图下一个条目时列表不能还挂着上一条：直接失效列表缓存
            try { Cache.Clear(); } catch { }

            int w = 0, h = 0;
            FrameGrabber.JpegSize(jpeg, out w, out h);
            return new
            {
                success = true,
                message = "已设为「" + item.Name + "」的" + ImageTypeName(type) + "（" + w + "×" + h + "）",
                path = savedPath,
                width = w,
                height = h,
                seconds = request.Seconds,
                imageType = type.ToString(),
                saveMode = ResolveSaveMode(request.SaveMode)
            };
        }

        // 三个位置各自锁定后一次性写入：每张用自己的时间点 + 自己的裁切矩形
        public object Post(FrameApplyAllRequest request)
        {
            var item = _libraryManager.GetItemById(request.ItemId);
            if (item == null) return new { success = false, message = "条目不存在" };
            if (request.Images == null || request.Images.Count == 0)
                return new { success = false, message = "没有要写入的图片" };

            var cfg = Cfg;
            var src = SourceResolver.Resolve(item);
            if (string.IsNullOrEmpty(src.Input))
                return new { success = false, message = src.Note ?? "没能解析出视频地址" };

            var results = new List<object>();
            var okCount = 0;
            var fails = new List<string>();

            foreach (var img in request.Images)
            {
                bool typeOk;
                var type = ParseImageType(img.ImageType, out typeOk);
                if (!typeOk)
                {
                    results.Add(new { imageType = img.ImageType, success = false, message = "图片类型不合法" });
                    fails.Add(ImageTypeName(ImageType.Primary) + "：类型不合法");
                    continue;
                }

                int width = img.Width > 0 ? img.Width : cfg.DefaultWidth;
                int quality = img.Quality > 0 ? img.Quality : cfg.JpegQuality;

                try
                {
                    var cropFilter = FrameGrabber.CropFilter(img.Crop, img.RectX, img.RectY, img.RectW, img.RectH);
                    string log;
                    var jpeg = Grabber().Capture(src, img.Seconds, width, quality, cfg.TimeoutSeconds,
                        ProxyUrl(item), cropFilter, out log);

                    if (jpeg == null || jpeg.Length == 0)
                    {
                        _logger.Error("[FrameCover] 批量写入抽帧失败 " + type + " / " + item.Name + ": " + log);
                        results.Add(new { imageType = type.ToString(), success = false, message = "抽帧失败：" + log });
                        fails.Add(ImageTypeName(type) + "：抽帧失败");
                        continue;
                    }

                    var savedPath = SaveImage(item, jpeg, type, request.SaveMode, request.SaveDir);
                    if (string.IsNullOrEmpty(savedPath))
                    {
                        results.Add(new { imageType = type.ToString(), success = false, message = "帧已截出，但写入图片失败" });
                        fails.Add(ImageTypeName(type) + "：写入失败");
                        continue;
                    }

                    int w = 0, h = 0;
                    FrameGrabber.JpegSize(jpeg, out w, out h);
                    okCount++;
                    results.Add(new
                    {
                        imageType = type.ToString(),
                        success = true,
                        path = savedPath,
                        width = w,
                        height = h,
                        seconds = img.Seconds
                    });
                }
                catch (Exception ex)
                {
                    _logger.Error("[FrameCover] 批量写入异常 " + type + ": " + ex);
                    results.Add(new { imageType = type.ToString(), success = false, message = ex.Message });
                    fails.Add(ImageTypeName(type) + "：" + ex.Message);
                }
            }

            try { Cache.Clear(); } catch { }

            var msg = okCount > 0
                ? "已写入 " + okCount + " 张" + (fails.Count > 0 ? "；失败 " + fails.Count + " 张（" + string.Join("、", fails) + "）" : "")
                : "都没写成功：" + string.Join("、", fails);

            return new
            {
                success = okCount > 0,
                message = msg,
                okCount = okCount,
                saveMode = ResolveSaveMode(request.SaveMode),
                data = results
            };
        }

        private static string ImageTypeName(ImageType t)
        {
            switch (t)
            {
                case ImageType.Backdrop: return "背景图";
                case ImageType.Thumb: return "缩略图";
                default: return "主图";
            }
        }

        private static string ImageFileName(ImageType type)
        {
            switch (type)
            {
                case ImageType.Backdrop: return "fanart.jpg";
                case ImageType.Thumb: return "thumb.jpg";
                default: return "poster.jpg";
            }
        }

        // 决定这次写到哪：请求里带的优先，其次插件配置，最后看老的 SaveToMediaFolders 开关
        private string ResolveSaveMode(string requested)
        {
            var m = (requested ?? "").Trim().ToLowerInvariant();
            if (m == "media" || m == "custom" || m == "metadata") return m;
            var c = (Cfg.ImageSaveMode ?? "").Trim().ToLowerInvariant();
            if (c == "media" || c == "custom" || c == "metadata") return c;
            return Cfg.SaveToMediaFolders ? "media" : "metadata";
        }

        private string SaveImage(BaseItem item, byte[] jpeg, ImageType type, string saveMode, string saveDir)
        {
            var mode = ResolveSaveMode(saveMode);
            string dir = null;
            var fileName = ImageFileName(type);

            if (mode == "media")
            {
                // 每个条目自己的媒体文件所在目录，文件名带原视频名：影片名-poster.jpg / -fanart.jpg / -thumb.jpg
                // 这样同一个目录里放多集、多版本时不会互相覆盖，Emby 也认这种 <原文件名>-poster.jpg 的写法
                try
                {
                    var p = item.Path;
                    if (!string.IsNullOrEmpty(p))
                    {
                        var d = Path.GetDirectoryName(p);
                        if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) dir = d;
                        var baseName = Path.GetFileNameWithoutExtension(p);
                        if (!string.IsNullOrWhiteSpace(baseName))
                            fileName = baseName + "-" + ImageFileName(type);
                    }
                }
                catch { }
                if (dir == null)
                {
                    _logger.Warn("[FrameCover] 这个条目没有可写的媒体目录（网络条目或路径不可达），改用 Emby 元数据目录");
                    mode = "metadata";
                }
            }
            else if (mode == "custom")
            {
                var c = string.IsNullOrWhiteSpace(saveDir) ? Cfg.CustomImageDir : saveDir;
                c = (c ?? "").Trim();
                if (c.Length > 0)
                {
                    try
                    {
                        Directory.CreateDirectory(c);
                        dir = c;
                        // 同一个目录放多条，文件名带上条目 id，免得互相覆盖
                        fileName = item.InternalId + "-" + fileName;
                    }
                    catch (Exception ex) { _logger.Error("[FrameCover] 自定义目录不可写: " + ex.Message); }
                }
                if (dir == null)
                {
                    _logger.Warn("[FrameCover] 自定义目录无效，改用 Emby 元数据目录");
                    mode = "metadata";
                }
            }

            if (mode == "metadata")
            {
                try { dir = item.GetInternalMetadataPath(); } catch { dir = null; }
                if (string.IsNullOrEmpty(dir))
                    _logger.Warn("[FrameCover] 拿不到内部元数据目录，改走 Emby 图片接口");
            }

            if (!string.IsNullOrEmpty(dir))
            {
                var saved = WriteAndRegister(item, jpeg, type, dir, fileName);
                if (!string.IsNullOrEmpty(saved)) return saved;
            }

            var viaProvider = SaveViaProvider(item, jpeg, type);
            if (!string.IsNullOrEmpty(viaProvider)) return viaProvider;

            return SaveViaApi(item, jpeg, type);
        }

        private string WriteAndRegister(BaseItem item, byte[] jpeg, ImageType type, string dir, string fileName)
        {
            try
            {
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, fileName);
                File.WriteAllBytes(file, jpeg);
                RegisterImage(item, file, jpeg, type);
                return file;
            }
            catch (Exception ex)
            {
                _logger.Error("[FrameCover] 写图片文件失败 " + dir + ": " + ex.Message);
                return null;
            }
        }

        // deleteExistingImage=false：只把这个类型指向新图，磁盘上原有的图不删
        // Emby 后台跑元数据刷新时会用旧副本把登记盖回去（表现为"点了没变化"），所以写完要回读校验、必要时重试
        private void RegisterImage(BaseItem item, string file, byte[] jpeg, ImageType type)
        {
            int w = 0, h = 0;
            FrameGrabber.JpegSize(jpeg, out w, out h);
            var info = new ItemImageInfo
            {
                Path = file,
                Type = type,
                DateModified = DateTimeOffset.UtcNow,
                Width = w,
                Height = h
            };

            for (int attempt = 0; attempt < 3; attempt++)
            {
                var fresh = _libraryManager.GetItemById(item.InternalId) ?? item;
                fresh.SetImage(info, 0, false);
                fresh.UpdateToRepository(ItemUpdateType.ImageUpdate);

                System.Threading.Thread.Sleep(attempt == 0 ? 200 : 600);
                var check = _libraryManager.GetItemById(item.InternalId);
                var got = check?.GetImageInfo(type, 0);
                if (got != null && !string.IsNullOrEmpty(got.Path))
                {
                    try { if (!got.Path.StartsWith("http", StringComparison.OrdinalIgnoreCase) && File.Exists(got.Path)) return; }
                    catch { return; }
                }
                _logger.Warn("[FrameCover] 图片写库后被覆盖，第 " + (attempt + 1) + " 次重试: " + item.Name);
            }
            _logger.Warn("[FrameCover] 图片文件已写入但登记没保住: " + file);
        }

        private string SaveViaProvider(BaseItem item, byte[] jpeg, ImageType type)
        {
            try
            {
                var libOptions = _libraryManager.GetLibraryOptions(item);
                using (var ms = new MemoryStream(jpeg))
                {
                    _providerManager.SaveImage(item, libOptions, ms, "image/jpeg".AsMemory(),
                        type, 0, new long[0], new DirectoryService(_fileSystem), true, CancellationToken.None)
                        .GetAwaiter().GetResult();
                }
                var info = item.GetImageInfo(type, 0);
                if (info != null && !string.IsNullOrEmpty(info.Path))
                {
                    // SaveImage 只改了内存里的 ImageInfos，要落库并刷掉图片缓存，接口/客户端才会立刻认这张图
                    var opts = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                    {
                        MetadataRefreshMode = MetadataRefreshMode.ValidationOnly,
                        ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
                        ReplaceAllImages = false,
                        ReplaceAllMetadata = false
                    };
                    _libraryManager.UpdateItem(item, item.Parent, ItemUpdateType.ImageUpdate, opts);
                    return info.Path;
                }
            }
            catch (Exception ex)
            {
                _logger.Error("[FrameCover] SaveImage 失败，改走本机上传接口: " + ex);
            }
            return null;
        }

        private string SaveViaApi(BaseItem item, byte[] jpeg, ImageType type)
        {
            try
            {
                var cfg = Cfg;
                var key = cfg.EmbyApiKey;
                if (string.IsNullOrWhiteSpace(key)) return null;
                var url = cfg.EmbyBaseUrl.TrimEnd('/') + "/Items/" + item.InternalId + "/Images/" + type +
                          "?api_key=" + Uri.EscapeDataString(key.Trim());
                using (var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) })
                using (var content = new System.Net.Http.ByteArrayContent(jpeg))
                {
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
                    var resp = http.PostAsync(url, content).GetAwaiter().GetResult();
                    resp.EnsureSuccessStatusCode();
                }
                var info = item.GetImageInfo(type, 0);
                return info?.Path ?? "（已通过上传接口写入）";
            }
            catch (Exception ex)
            {
                _logger.Error("[FrameCover] 上传接口写入也失败: " + ex.Message);
                return null;
            }
        }
    }
}
