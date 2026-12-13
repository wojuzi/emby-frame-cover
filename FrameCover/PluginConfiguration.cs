using MediaBrowser.Model.Plugins;

namespace FrameCover
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        /// <summary>默认输出宽度，0 表示保持原画尺寸。</summary>
        public int DefaultWidth { get; set; } = 0;

        /// <summary>JPEG 质量，ffmpeg -q:v 的取值，1 最好 31 最差。</summary>
        public int JpegQuality { get; set; } = 2;

        /// <summary>默认写入的图片类型：Primary / Backdrop / Thumb。</summary>
        public string DefaultImageType { get; set; } = "Primary";

        /// <summary>
        /// true = 交给 Emby 原生逻辑写进媒体文件夹（会覆盖同目录下的 poster.jpg / fanart.jpg）。
        /// 默认 false = 只写 Emby 自己的元数据目录，媒体文件夹里的原图一点不动。
        /// </summary>
        public bool SaveToMediaFolders { get; set; } = false;

        /// <summary>单次抽帧超时秒数。</summary>
        public int TimeoutSeconds { get; set; } = 120;

        /// <summary>可选：Emby 本机 API Key，用于直连地址抽帧失败时走 /Videos/{id}/stream 代理。</summary>
        public string EmbyApiKey { get; set; } = "";

        /// <summary>Emby 本机访问地址（容器内一般就是 127.0.0.1:8096）。</summary>
        public string EmbyBaseUrl { get; set; } = "http://127.0.0.1:8096";
    }
}
