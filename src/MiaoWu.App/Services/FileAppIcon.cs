using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiaoWu.App.Services
{
    /// <summary>
    /// 取「默认打开该类型文件的应用」的图标。能力市场的文件列表用它代替箭头：
    /// 图标表示点下去会用哪个程序打开，点击仍然走系统默认应用。
    /// 取不到（没有关联、文件不存在、Shell 拒绝）时返回 null，由界面退回通用文件图标。
    /// 图标按扩展名缓存并冻结，详情反复打开不会重复走 Shell。
    /// </summary>
    internal static class FileAppIcon
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, ImageSource> Cache =
            new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, ImageSource> ExecutableCache =
            new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        public static ImageSource Load(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            string key;
            try
            {
                key = System.IO.Path.GetExtension(path) ?? string.Empty;
            }
            catch (ArgumentException)
            {
                return null;
            }

            lock (Sync)
            {
                ImageSource cached;
                if (Cache.TryGetValue(key, out cached))
                {
                    return cached;
                }

                ImageSource icon = Extract(path);
                Cache[key] = icon;
                return icon;
            }
        }

        /// <summary>
        /// 取可执行文件的图标（打开方式菜单用）。按完整路径缓存；
        /// App Execution Alias（如 wt.exe）取不到时返回 null，由界面退回内置几何。
        /// </summary>
        public static ImageSource LoadExecutable(string executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                return null;
            }

            lock (Sync)
            {
                ImageSource cached;
                if (ExecutableCache.TryGetValue(executablePath, out cached))
                {
                    return cached;
                }

                ImageSource icon = Extract(executablePath);
                ExecutableCache[executablePath] = icon;
                return icon;
            }
        }

        private static ImageSource Extract(string path)
        {
            try
            {
                using (Icon icon = Icon.ExtractAssociatedIcon(path))
                {
                    if (icon == null)
                    {
                        return null;
                    }

                    BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                        icon.Handle,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    source.Freeze();
                    return source;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
