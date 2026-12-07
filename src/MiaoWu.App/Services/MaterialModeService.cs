using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using MiaoWu.Core.Layout;

namespace MiaoWu.App.Services
{
    /// <summary>
    /// 界面材质的运行时策略：把 <c>ui.material</c> 的请求值叠加系统能力
    /// （高对比 / 远程桌面 / 渲染 Tier 0）解析成实际档位，并把依赖材质的画刷
    /// 换进应用资源。
    /// </summary>
    /// <remarks>
    /// 静态实现：材质是进程级外观，视图（含 ContextMenu / Popup）没有统一的宿主可注入。
    /// <see cref="Changed"/> 在档位真正变化时触发，<see cref="GlassSurface"/> 据此重算 tint。
    /// </remarks>
    public static class MaterialModeService
    {
        private static readonly object Sync = new object();
        private static string _requested = string.Empty;
        private static MaterialMode _effective = MaterialMode.Paper;
        private static bool _initialized;

        /// <summary>档位变化（含初始化）。参数是新的 <see cref="MaterialMode"/>。</summary>
        public static event EventHandler Changed;

        /// <summary>用户请求值（config.json 的 <c>ui.material</c>，空表示默认纸感）。</summary>
        public static string Requested
        {
            get { lock (Sync) { return _requested; } }
        }

        /// <summary>当前实际生效的档位（已含降级）。</summary>
        public static MaterialMode Effective
        {
            get { lock (Sync) { return _effective; } }
        }

        /// <summary>是否允许透光（纸感档为 false）。</summary>
        public static bool IsTranslucent
        {
            get { return Effective != MaterialMode.Paper; }
        }

        /// <summary>按当前系统能力初始化。应在主窗口显示前调用一次。</summary>
        public static void Initialize(string requested)
        {
            lock (Sync)
            {
                _requested = requested ?? string.Empty;
                _effective = Resolve(_requested);
                _initialized = true;
            }

            if (!_systemHooked)
            {
                _systemHooked = true;
                try
                {
                    SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
                }
                catch (Exception)
                {
                    // 高对比事件订阅失败不影响正常渲染。
                }
            }

            ApplyBrushResources();
            RaiseChanged();
        }

        private static bool _systemHooked;

        private static void OnSystemParametersChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (string.Equals(e.PropertyName, "HighContrast", StringComparison.Ordinal))
            {
                Refresh();
            }
        }

        /// <summary>设置页改档：写入请求值并立即重算。返回实际生效档位。</summary>
        public static MaterialMode SetRequested(string requested)
        {
            MaterialMode next;
            lock (Sync)
            {
                _requested = requested ?? string.Empty;
                next = Resolve(_requested);
                if (_initialized && next == _effective)
                {
                    _requested = requested ?? string.Empty;
                    return next;
                }

                _effective = next;
                _initialized = true;
            }

            ApplyBrushResources();
            RaiseChanged();
            return next;
        }

        /// <summary>仅重算（系统高对比切换时调用），不改变请求值。</summary>
        public static void Refresh()
        {
            lock (Sync)
            {
                _effective = Resolve(_requested);
            }

            ApplyBrushResources();
            RaiseChanged();
        }

        /// <summary>当前档位下某一级表面的 tint 不透明度（1 = 不透明）。</summary>
        public static double TintOpacity(int level)
        {
            return MaterialModes.TintOpacity(Effective, level);
        }

        /// <summary>玻璃表面的冷白 tint（含 alpha）。纸感档返回不透明 Surface。</summary>
        public static Color TintColor(double opacity)
        {
            MaterialMode mode = Effective;
            if (mode == MaterialMode.Paper || opacity >= 0.999)
            {
                return Color.FromRgb(0xFF, 0xFF, 0xFF);
            }

            byte alpha = (byte)Math.Round(Math.Max(0, Math.Min(1, opacity)) * 255);
            return Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF);
        }

        private static MaterialMode Resolve(string requested)
        {
            bool highContrast = SystemParameters.HighContrast;
            int tier = 2;
            try
            {
                tier = RenderCapability.Tier >> 16;
            }
            catch (Exception)
            {
                tier = 0;
            }

            return MaterialModes.Resolve(requested, highContrast, tier, IsRemoteSession());
        }

        private static bool IsRemoteSession()
        {
            try
            {
                return GetSystemMetrics(SmRemoteSession) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void ApplyBrushResources()
        {
            Application app = Application.Current;
            if (app == null)
            {
                return;
            }

            ResourceDictionary resources = app.Resources;
            if (resources == null)
            {
                return;
            }

            if (IsTranslucent)
            {
                // 与 Tokens.xaml 的 Brush.Glass.Menu / Sheet 保持一致：菜单 95% 冷白，
                // 设置 Sheet 87%。15% 的透光已经足够表达材质，再多会读不清正文。
                resources["Brush.Glass.Menu"] = CreateGlassBrush(0xFA, 0xF2);
                resources["Brush.Glass.Sheet"] = CreateGlassBrush(0xFA, 0xEB);
            }
            else
            {
                var menu = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
                menu.Freeze();
                resources["Brush.Glass.Menu"] = menu;
                resources["Brush.Glass.Sheet"] = menu;
            }
        }

        private static LinearGradientBrush CreateGlassBrush(byte topAlpha, byte bodyAlpha)
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(topAlpha, 0xFF, 0xFF, 0xFF), 0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(bodyAlpha, 0xFF, 0xFF, 0xFF), 0.045));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(bodyAlpha, 0xFF, 0xFF, 0xFF), 1));
            brush.Freeze();
            return brush;
        }

        private static void RaiseChanged()
        {
            EventHandler handler = Changed;
            if (handler == null)
            {
                return;
            }

            MaterialMode mode = Effective;
            foreach (EventHandler subscriber in handler.GetInvocationList())
            {
                try
                {
                    subscriber(null, new MaterialModeChangedEventArgs(mode));
                }
                catch (Exception)
                {
                    // 单个视图的刷新失败不能拖垮设置切换。
                }
            }
        }

        private const int SmRemoteSession = 0x1000;

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);
    }

    /// <summary>材质变化事件参数。</summary>
    public sealed class MaterialModeChangedEventArgs : EventArgs
    {
        public MaterialModeChangedEventArgs(MaterialMode mode)
        {
            Mode = mode;
        }

        public MaterialMode Mode { get; }
    }
}
