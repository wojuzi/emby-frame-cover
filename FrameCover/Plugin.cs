using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace FrameCover
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
            HookDependencyResolver();
        }

        public static Plugin Instance { get; private set; }

        // 插件自带的第三方 DLL（DiscUtils 用来读 ISO/UDF）在 plugins 目录里，Emby 默认不去那儿找。
        // 必须用模块初始化器：Emby 反射扫描本程序集时就已经要解析 DiscUtils 了，构造函数里挂太晚。
        internal static class Boot
        {
            [System.Runtime.CompilerServices.ModuleInitializer]
            internal static void Init()
            {
                HookDependencyResolver();
            }
        }

        private static bool _hooked;
        internal static void HookDependencyResolver()
        {
            if (_hooked) return;
            _hooked = true;
            AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            {
                try
                {
                    var baseDir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
                    if (string.IsNullOrEmpty(baseDir)) return null;
                    // DiscUtils 放在 plugins/FrameCoverDeps 子目录：留在 plugins 根下会被 Emby 当成插件逐个扫描报错
                    foreach (var dir in new[] { Path.Combine(baseDir, "FrameCoverDeps"), baseDir })
                    {
                        var path = Path.Combine(dir, name.Name + ".dll");
                        if (File.Exists(path)) return ctx.LoadFromAssemblyPath(path);
                    }
                }
                catch { }
                return null;
            };
        }

        public override string Name => "帧截封面";

        public override Guid Id => Guid.Parse("7b3e5c14-9a62-4f8d-b1c7-2e5d84a06f31");

        public override string Description =>
            "手动从视频里挑一帧做封面：拖动进度条到想要的画面 → 截取当前帧 → 预览 → 应用为主图/背景图/缩略图。" +
            "支持 .strm 条目，也支持 ISO 蓝光原盘（插件自己解析 UDF、取出主 m2ts 再抽帧）。" +
            "抽帧由服务端 ffmpeg 完成，输出 JPEG 原画或指定宽度。";

        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    Name = "FrameCover",
                    DisplayName = "帧截封面",
                    EmbeddedResourcePath = "FrameCover.Pages.frame.html",
                    EnableInMainMenu = true,
                    // 与封面工坊一致：EnableInUserMenu=false 才会出现在"服务器配置页"清单里，
                    // 控制台点插件卡片直接进本页，而不是提示"没有可配置的设置项"。
                    EnableInUserMenu = false,
                    MenuSection = "server",
                    MenuIcon = "photo_camera"
                },
                new PluginPageInfo
                {
                    Name = "FrameCoverController",
                    EmbeddedResourcePath = "FrameCover.Pages.frame.js",
                    EnableInMainMenu = false,
                    EnableInUserMenu = false,
                    IsMainConfigPage = false
                }
            };
        }
    }
}
