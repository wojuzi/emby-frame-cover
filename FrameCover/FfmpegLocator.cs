using System;
using System.Collections.Generic;
using System.IO;
using MediaBrowser.Common.Configuration;

namespace FrameCover
{
    // 找 ffmpeg / ffprobe 的真实路径：优先用 Emby 配置，其次按常见安装目录兜底
    public static class FfmpegLocator
    {
        public static string Pick(string configured, string fileName, IApplicationPaths appPaths)
        {
            if (!string.IsNullOrWhiteSpace(configured))
            {
                var c = configured.Trim();
                try
                {
                    if (File.Exists(c)) return c;
                    // Windows 下配置可能不带 .exe
                    if (!c.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(c + ".exe")) return c + ".exe";
                }
                catch { }
            }

            foreach (var dir in CandidateDirs(appPaths))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    var p = Path.Combine(dir, fileName);
                    if (File.Exists(p)) return p;
                    p = Path.Combine(dir, fileName + ".exe");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }

            return string.IsNullOrWhiteSpace(configured) ? fileName : configured.Trim();
        }

        // ffprobe 必须真的是 ffprobe：Emby 有些版本 DetectPath 指向 ffdetect/ffmpeg，
        // 那些没 -select_streams 参数。优先取 ffmpeg 同目录的 ffprobe。
        public static string PickProbe(string ffmpegPath, string configuredDetect, IApplicationPaths appPaths)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(ffmpegPath))
                {
                    var dir = Path.GetDirectoryName(ffmpegPath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        var p = Path.Combine(dir, "ffprobe");
                        if (File.Exists(p)) return p;
                        p = Path.Combine(dir, "ffprobe.exe");
                        if (File.Exists(p)) return p;
                    }
                }
            }
            catch { }

            var detect = (configuredDetect ?? string.Empty).Trim();
            if (detect.Length > 0)
            {
                var name = Path.GetFileName(detect).ToLowerInvariant();
                var looksWrong = name.Contains("ffdetect") || name.Contains("ffmpeg");
                if (!looksWrong)
                {
                    try { if (File.Exists(detect)) return detect; } catch { }
                }
            }

            return Pick(configuredDetect, "ffprobe", appPaths);
        }

        private static IEnumerable<string> CandidateDirs(IApplicationPaths appPaths)
        {
            var list = new List<string>();
            if (appPaths != null)
            {
                try { if (!string.IsNullOrEmpty(appPaths.PluginsPath)) list.Add(Path.Combine(appPaths.PluginsPath, "..", "ffmpeg")); } catch { }
                try { if (!string.IsNullOrEmpty(appPaths.ProgramDataPath)) list.Add(Path.Combine(appPaths.ProgramDataPath, "ffmpeg")); } catch { }
                try { if (!string.IsNullOrEmpty(appPaths.ProgramSystemPath)) list.Add(Path.Combine(appPaths.ProgramSystemPath, "bin")); } catch { }
            }
            list.Add("/app/emby/bin");
            list.Add("/bin");
            list.Add("/usr/bin");
            list.Add("/usr/local/bin");
            list.Add("/opt/emby-server/bin");
            list.Add(@"C:\Program Files\Emby-Server\system");
            return list;
        }
    }
}
