using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using MediaBrowser.Controller.Entities;

namespace FrameCover
{
    // 输入源解析结果：普通文件 / 直连 URL / strm 文件 / strm 里的 URL
    public class SourceInfo
    {
        public string ItemPath { get; set; }
        public string Input { get; set; }
        public string Kind { get; set; } = "file";
        public bool IsStrm { get; set; }
        public bool IsHttp { get; set; }
        public string StrmContent { get; set; }
        public string Note { get; set; }

        public string KindText
        {
            get
            {
                switch (Kind)
                {
                    case "strm-http": return "STRM → 网络地址";
                    case "strm-file": return "STRM → 本地路径";
                    case "http": return "网络地址";
                    default: return "本地文件";
                }
            }
        }
    }

    public static class SourceResolver
    {
        private static string FirstMeaningfulLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim().Trim('\uFEFF');
                if (line.Length == 0) continue;
                if (line.StartsWith("#", StringComparison.Ordinal)) continue;
                return line;
            }
            return null;
        }

        public static SourceInfo Resolve(BaseItem item)
        {
            var info = new SourceInfo();
            if (item == null) { info.Note = "条目不存在"; return info; }

            var path = item.Path ?? string.Empty;
            info.ItemPath = path;

            if (path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                info.IsStrm = true;
                string raw = null;
                try
                {
                    if (File.Exists(path)) raw = FirstMeaningfulLine(File.ReadAllText(path));
                    else info.Note = ".strm 文件不存在";
                }
                catch (Exception ex) { info.Note = "读取 .strm 失败：" + ex.Message; }

                if (string.IsNullOrWhiteSpace(raw))
                {
                    // 兜底：用 Emby 已经解析出来的 MediaSource 路径
                    try
                    {
                        var sources = item.GetMediaSources(false, false, null);
                        if (sources != null && sources.Count > 0)
                        {
                            var p = sources[0].Path;
                            if (!string.IsNullOrEmpty(p) && !p.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)) raw = p;
                        }
                    }
                    catch (Exception ex) { info.Note = (info.Note ?? string.Empty) + " 兜底解析失败：" + ex.Message; }
                }

                info.StrmContent = raw;
                if (string.IsNullOrWhiteSpace(raw)) return info;

                var target = raw.Trim();
                if (target.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                    target = target.Substring(7).TrimStart('/');

                if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    info.Input = target;
                    info.IsHttp = true;
                    info.Kind = "strm-http";
                }
                else
                {
                    if (!Path.IsPathRooted(target))
                    {
                        var dir = Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            try { target = Path.GetFullPath(Path.Combine(dir, target)); }
                            catch { }
                        }
                    }
                    info.Input = target;
                    info.IsHttp = false;
                    info.Kind = "strm-file";
                }
                return info;
            }

            if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                info.Input = path;
                info.IsHttp = true;
                info.Kind = "http";
            }
            else
            {
                info.Input = path;
                info.IsHttp = false;
                info.Kind = "file";
            }
            return info;
        }

        // 用于状态栏展示，隐藏地址里的 key/token 参数
        public static string Masked(string input)
        {
            if (string.IsNullOrEmpty(input)) return "";
            try
            {
                if (input.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    var cut = input.IndexOf('?');
                    var head = cut > 0 ? input.Substring(0, cut) : input;
                    return head + (cut > 0 ? "?…" : "");
                }
            }
            catch { }
            return input;
        }
    }

    public class FrameGrabber
    {
        private sealed class RunResult
        {
            public int ExitCode;
            public bool TimedOut;
            public string StdOut = "";
            public string StdErr = "";
        }

        private readonly string _ffmpeg;
        private readonly string _ffprobe;

        public FrameGrabber(string ffmpegPath, string ffprobePath)
        {
            _ffmpeg = string.IsNullOrWhiteSpace(ffmpegPath) ? "ffmpeg" : ffmpegPath.Trim();
            _ffprobe = string.IsNullOrWhiteSpace(ffprobePath) ? DeriveProbePath(_ffmpeg) : ffprobePath.Trim();
        }

        public string FfmpegPath => _ffmpeg;
        public string FfprobePath => _ffprobe;

        private static string DeriveProbePath(string ffmpeg)
        {
            try
            {
                var dir = Path.GetDirectoryName(ffmpeg);
                if (!string.IsNullOrEmpty(dir))
                {
                    var cand = Path.Combine(dir, "ffprobe");
                    if (File.Exists(cand)) return cand;
                    cand = Path.Combine(dir, "ffprobe.exe");
                    if (File.Exists(cand)) return cand;
                }
            }
            catch { }
            return "ffprobe";
        }

        private static string Tail(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= max ? s : s.Substring(s.Length - max);
        }

        private static RunResult Run(string exe, string args, int timeoutMs, CancellationToken ct)
        {
            var r = new RunResult();
            var psi = new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            Process p;
            try { p = Process.Start(psi); }
            catch (Exception ex) { r.ExitCode = -1; r.StdErr = "无法启动 " + exe + "：" + ex.Message; return r; }
            if (p == null) { r.ExitCode = -1; r.StdErr = "无法启动 " + exe; return r; }

            using (p)
            {
                var so = p.StandardOutput.ReadToEndAsync();
                var se = p.StandardError.ReadToEndAsync();
                using (ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } }))
                {
                    try
                    {
                        if (!p.WaitForExit(timeoutMs))
                        {
                            r.TimedOut = true;
                            try { p.Kill(true); } catch { }
                        }
                    }
                    catch { r.TimedOut = true; }
                }
                try { r.StdOut = so.GetAwaiter().GetResult(); } catch { }
                try { r.StdErr = se.GetAwaiter().GetResult(); } catch { }
                if (r.TimedOut) r.ExitCode = -9;
                else
                {
                    try { r.ExitCode = p.ExitCode; } catch { r.ExitCode = -1; }
                }
            }
            return r;
        }

        // 裁切预设：从横向画面里居中截出一块，强行凑成目标比例
        // 注意 ffmpeg 滤镜语法里逗号是分隔符，表达式内的逗号必须写成 \,
        // trunc(.../2)*2 是为了保证宽高都是偶数，yuvj420p 遇到奇数尺寸会报错
        // rect：由页面拖框得到的归一化矩形（0~1，相对整幅画面）
        public static string CropFilter(string crop, double rectX, double rectY, double rectW, double rectH)
        {
            switch ((crop ?? "").Trim().ToLowerInvariant())
            {
                case "poster":
                case "2:3":
                    return "crop=w=trunc(min(iw\\,ih*2/3)/2)*2:h=trunc(min(ih\\,iw*3/2)/2)*2:x=(iw-ow)/2:y=(ih-oh)/2";
                case "backdrop":
                case "16:9":
                    return "crop=w=trunc(min(iw\\,ih*16/9)/2)*2:h=trunc(min(ih\\,iw*9/16)/2)*2:x=(iw-ow)/2:y=(ih-oh)/2";
                case "square":
                case "1:1":
                    return "crop=w=trunc(min(iw\\,ih)/2)*2:h=trunc(min(ih\\,iw)/2)*2:x=(iw-ow)/2:y=(ih-oh)/2";
                case "rect":
                    return RectFilter(rectX, rectY, rectW, rectH);
                default:
                    return null;
            }
        }

        private static string RectFilter(double rx, double ry, double rw, double rh)
        {
            // 归一化矩形夹到画面内，避免 ffmpeg 因为越界直接报错
            var x = Math.Max(0, Math.Min(1, rx));
            var y = Math.Max(0, Math.Min(1, ry));
            var w = Math.Max(0, Math.Min(1, rw));
            var h = Math.Max(0, Math.Min(1, rh));
            if (w <= 0.005 || h <= 0.005) return null;
            if (x + w > 1) w = 1 - x;
            if (y + h > 1) h = 1 - y;
            if (w <= 0 || h <= 0) return null;

            return string.Format(CultureInfo.InvariantCulture,
                "crop=w=trunc(iw*{0}/2)*2:h=trunc(ih*{1}/2)*2:x=min(iw*{2}\\,iw-ow):y=min(ih*{3}\\,ih-oh)",
                w.ToString("0.#####", CultureInfo.InvariantCulture),
                h.ToString("0.#####", CultureInfo.InvariantCulture),
                x.ToString("0.#####", CultureInfo.InvariantCulture),
                y.ToString("0.#####", CultureInfo.InvariantCulture));
        }

        private static string BuildArgs(string input, double seconds, int width, int quality, bool inputSeek, bool http, string outPath, string cropFilter)
        {
            var sb = new StringBuilder(512);
            sb.Append("-hide_banner -nostdin -loglevel error ");
            if (http) sb.Append("-rw_timeout 30000000 -reconnect 1 -reconnect_streamed 1 -reconnect_delay_max 5 ");
            if (inputSeek) sb.AppendFormat(CultureInfo.InvariantCulture, "-ss {0:0.###} ", seconds);
            sb.Append("-i \"").Append(input).Append("\" ");
            if (!inputSeek) sb.AppendFormat(CultureInfo.InvariantCulture, "-ss {0:0.###} ", seconds);
            // 0:V:0 = 取第一条"真视频流"，避开 mkv/mp4 里内嵌的封面图（attached_pic）
            sb.Append("-map 0:V:0 -frames:v 1 -an -sn -dn ");

            var chain = new List<string>();
            if (!string.IsNullOrEmpty(cropFilter)) chain.Add(cropFilter);
            if (width > 0) chain.Add("scale=" + width + ":-2:flags=lanczos");
            if (chain.Count > 0) sb.Append("-vf \"").Append(string.Join(",", chain)).Append("\" ");

            sb.AppendFormat(CultureInfo.InvariantCulture, "-q:v {0} -pix_fmt yuvj420p -f image2 -y \"{1}\"", quality, outPath);
            return sb.ToString();
        }

        // ISO 原盘：自己解析 UDF 找到主 m2ts，用本地 HTTP 桥给 ffmpeg 播
        private static string PrepareInput(SourceInfo src, out bool isIso, out string isoLog)
        {
            isIso = false;
            isoLog = "";
            if (!(IsoBridge.IsDiscImage(src.Input) || IsoBridge.IsDiscImage(src.StrmContent) || IsoBridge.IsDiscImage(src.ItemPath)))
                return src.Input;
            isIso = true;
            var bridged = IsoBridge.Resolve(src.Input, out isoLog);
            return bridged;
        }

        // 抽一帧，返回 JPEG 字节；失败返回 null，log 里给出每一步的真实报错
        // cropFilter：可直接传 CropFilter(...) 的结果；null/空 = 保留整幅画面
        public byte[] Capture(SourceInfo src, double seconds, int width, int quality, int timeoutSec,
            string proxyUrl, string cropFilter, out string log)
        {
            log = "";
            if (src == null || string.IsNullOrEmpty(src.Input)) { log = "未能解析出视频地址"; return null; }
            if (seconds < 0) seconds = 0;
            if (quality < 1 || quality > 31) quality = 2;

            var realInput = PrepareInput(src, out var isIso, out var isoLog);
            var logs = new StringBuilder();
            if (isIso)
            {
                if (string.IsNullOrEmpty(realInput))
                {
                    log = "抽帧失败：" + isoLog;
                    return null;
                }
                logs.Append("[iso] ").Append(isoLog).Append('\n');
            }

            var attempts = new List<KeyValuePair<string, bool[]>>();
            if (isIso)
            {
                attempts.Add(new KeyValuePair<string, bool[]>(realInput, new[] { true, true }));
                attempts.Add(new KeyValuePair<string, bool[]>(realInput, new[] { false, true }));
            }
            else
            {
                attempts.Add(new KeyValuePair<string, bool[]>(realInput, new[] { true, src.IsHttp }));
                if (src.IsHttp) attempts.Add(new KeyValuePair<string, bool[]>(realInput, new[] { false, true }));
                // ISO 已经走了本地桥，代理兜底没有意义
                if (!string.IsNullOrEmpty(proxyUrl) && !string.Equals(proxyUrl, src.Input, StringComparison.Ordinal))
                {
                    attempts.Add(new KeyValuePair<string, bool[]>(proxyUrl, new[] { true, true }));
                    attempts.Add(new KeyValuePair<string, bool[]>(proxyUrl, new[] { false, true }));
                }
            }

            foreach (var at in attempts)
            {
                var input = at.Key;
                bool inputSeek = at.Value[0];
                bool http = at.Value[1];

                var outPath = Path.Combine(Path.GetTempPath(), "framecover_" + Guid.NewGuid().ToString("N") + ".jpg");
                var args = BuildArgs(input, seconds, width, quality, inputSeek, http, outPath, cropFilter);
                var rr = Run(_ffmpeg, args, Math.Max(15, timeoutSec) * 1000, CancellationToken.None);

                byte[] bytes = null;
                try
                {
                    if (File.Exists(outPath))
                    {
                        bytes = File.ReadAllBytes(outPath);
                        try { File.Delete(outPath); } catch { }
                    }
                }
                catch { }

                if (bytes != null && bytes.Length > 800)
                {
                    log = "成功（" + (inputSeek ? "输入定位" : "逐帧定位") +
                          (isIso ? "／ISO 桥接" : string.Equals(input, src.Input, StringComparison.Ordinal) ? "／原地址" : "／Emby 代理") + "）";
                    return bytes;
                }

                logs.Append("[").Append(inputSeek ? "seek-in" : "seek-out")
                    .Append(http ? "/http" : "/file")
                    .Append(isIso ? "/iso" : string.Equals(input, src.Input, StringComparison.Ordinal) ? "/direct" : "/proxy")
                    .Append("] exit=").Append(rr.ExitCode)
                    .Append(rr.TimedOut ? " 超时" : "")
                    .Append(' ').Append(Tail(rr.StdErr, 260)).Append('\n');
            }

            if (!isIso && string.IsNullOrEmpty(proxyUrl))
                logs.Append("（插件设置里没填 Emby API Key，Emby 代理兜底这条路没走）");

            log = logs.ToString().Trim();
            return null;
        }

        // 探测时长与分辨率（strm 常见 RunTimeTicks 为空，这里用 ffprobe 补）
        public bool Probe(SourceInfo src, int timeoutSec, out double duration, out int width, out int height, out string log)
        {
            duration = 0;
            width = 0;
            height = 0;
            log = "";
            if (src == null || string.IsNullOrEmpty(src.Input)) { log = "没有可探测的地址"; return false; }

            var logs = new StringBuilder();
            var sec = Math.Max(10, timeoutSec);

            var probeInput = PrepareInput(src, out var isIso, out var isoLog);
            if (isIso)
            {
                if (string.IsNullOrEmpty(probeInput)) { log = "ISO 探测失败：" + isoLog; return false; }
                logs.Append("[iso] ").Append(isoLog).Append('\n');
            }
            if (string.IsNullOrEmpty(probeInput)) probeInput = src.Input;

            var dArgs = "-hide_banner -v error -select_streams v:0 -show_entries format=duration -of default=nw=1:nk=1 \"" + probeInput + "\"";
            var dr = Run(_ffprobe, dArgs, sec * 1000, CancellationToken.None);
            if (dr.ExitCode == 0)
            {
                double.TryParse((dr.StdOut ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out duration);
            }
            else logs.Append("[duration] ").Append(Tail(dr.StdErr, 200)).Append('\n');

            var sArgs = "-hide_banner -v error -select_streams v:0 -show_entries stream=width,height -of csv=p=0 \"" + probeInput + "\"";
            var sr = Run(_ffprobe, sArgs, sec * 1000, CancellationToken.None);
            if (sr.ExitCode == 0)
            {
                var parts = (sr.StdOut ?? "").Trim().Split(new[] { ',', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    int.TryParse(parts[0].Trim(), out width);
                    int.TryParse(parts[1].Trim(), out height);
                }
            }
            else logs.Append("[size] ").Append(Tail(sr.StdErr, 200)).Append('\n');

            log = logs.ToString().Trim();
            if (log.Length > 0) log = "probe=" + _ffprobe + " " + log;
            return duration > 0 || (width > 0 && height > 0);
        }

        // 读 JPEG 的宽高（解析 SOFn 段，避免引入图像库依赖）
        public static void JpegSize(byte[] jpeg, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (jpeg == null || jpeg.Length < 4) return;
            if (jpeg[0] != 0xFF || jpeg[1] != 0xD8) return;
            int i = 2;
            while (i + 9 < jpeg.Length)
            {
                if (jpeg[i] != 0xFF) { i++; continue; }
                byte marker = jpeg[i + 1];
                if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) { i += 2; continue; }
                int len = (jpeg[i + 2] << 8) | jpeg[i + 3];
                if (len < 2) return;
                bool isSof = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
                if (isSof)
                {
                    height = (jpeg[i + 5] << 8) | jpeg[i + 6];
                    width = (jpeg[i + 7] << 8) | jpeg[i + 8];
                    return;
                }
                i += 2 + len;
            }
        }
    }
}
