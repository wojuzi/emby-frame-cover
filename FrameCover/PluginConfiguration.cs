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
        /// 默认保存位置：
        /// metadata = Emby 自己的元数据目录（默认，不动媒体文件夹）
        /// media    = 视频文件所在的媒体目录（写 poster.jpg / fanart.jpg / thumb.jpg）
        /// custom   = CustomImageDir 指定的目录
        /// </summary>
        public string ImageSaveMode { get; set; } = "metadata";

        /// <summary>ImageSaveMode=custom 时用的目录。留空则自定义模式不可用。</summary>
        public string CustomImageDir { get; set; } = "";

        /// <summary>
        /// 默认裁切：空 = 保持原画；poster = 居中裁 2:3 竖版；backdrop = 居中裁 16:9；square = 居中裁 1:1。
        /// </summary>
        public string DefaultCrop { get; set; } = "";

        /// <summary>
        /// true = 交给 Emby 原生逻辑写进媒体文件夹（会覆盖同目录下的 poster.jpg / fanart.jpg）。
        /// 老开关，仅在 ImageSaveMode 为空时生效，保留是为了兼容旧配置。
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
