using System;

namespace MiaoWu.Core.Layout
{
    /// <summary>
    /// 界面材质档位（docs/01 §7）。
    /// <list type="bullet">
    /// <item><term>Paper</term><description>全部不透明纸面，保留发丝线与 1px 高光。</description></item>
    /// <item><term>Mist</term><description>控制层透光 tint，不做背景模糊（普通机器的默认档）。</description></item>
    /// <item><term>Glass</term><description>Mist 的更强版本；本轮仍不做实时背景模糊。</description></item>
    /// </list>
    /// </summary>
    public enum MaterialMode
    {
        /// <summary>纸感：内容与控件都是不透明纸面。</summary>
        Paper = 0,

        /// <summary>雾光：控制层 65%–85% 暖纸白 tint，默认档。</summary>
        Mist = 1,

        /// <summary>通透：与雾光同一套 tint，留给后续更强的材质实现。</summary>
        Glass = 2
    }

    /// <summary>
    /// 材质档位的解析与降级策略。纯逻辑、无 WPF 依赖，可单测：
    /// 设置值解析（含非法值回落）、系统能力降级（高对比 / 远程会话 / Tier 0）。
    /// </summary>
    public static class MaterialModes
    {
        /// <summary>config.json 里 <c>ui.material</c> 的默认值（空表示跟随系统能力）。</summary>
        public const string AutoValue = "";

        /// <summary>把设置值解析成档位；空 / 未知值返回 <c>null</c>，表示“跟随系统能力”。</summary>
        public static MaterialMode? Parse(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            switch (value.Trim().ToLowerInvariant())
            {
                case "paper":
                case "纸感":
                    return MaterialMode.Paper;
                case "mist":
                case "雾光":
                    return MaterialMode.Mist;
                case "glass":
                case "通透":
                    return MaterialMode.Glass;
                default:
                    return null;
            }
        }

        /// <summary>档位写成 config.json 的稳定值（小写英文）。</summary>
        public static string ToConfigValue(MaterialMode mode)
        {
            switch (mode)
            {
                case MaterialMode.Paper:
                    return "paper";
                case MaterialMode.Glass:
                    return "glass";
                default:
                    return "mist";
            }
        }

        /// <summary>设置页下拉的显示文案。</summary>
        public static string ToDisplayName(MaterialMode mode)
        {
            switch (mode)
            {
                case MaterialMode.Paper:
                    return "纸感";
                case MaterialMode.Glass:
                    return "通透";
                default:
                    return "雾光";
            }
        }

        /// <summary>
        /// 解析用户设置并应用系统能力降级：
        /// 高对比 / 远程桌面 / 渲染 Tier 0 一律纸感；用户手动选 glass 但 Tier 0 也回落到纸感。
        /// </summary>
        /// <param name="requested">config.json 里的原值，空表示自动。</param>
        /// <param name="highContrast">系统高对比是否开启。</param>
        /// <param name="renderTier">WPF <c>RenderCapability.Tier &gt;&gt; 16</c> 的档位（0 / 1 / 2）。</param>
        /// <param name="remoteSession">是否远程桌面会话。</param>
        public static MaterialMode Resolve(
            string requested,
            bool highContrast,
            int renderTier,
            bool remoteSession)
        {
            if (highContrast)
            {
                return MaterialMode.Paper;
            }

            MaterialMode? parsed = Parse(requested);
            MaterialMode mode = parsed ?? (renderTier <= 0 || remoteSession ? MaterialMode.Paper : MaterialMode.Mist);

            if (mode != MaterialMode.Paper && (renderTier <= 0 || remoteSession))
            {
                return MaterialMode.Paper;
            }

            return mode;
        }

        /// <summary>设置值是否合法（空串也算合法，表示自动）。</summary>
        public static bool IsValidValue(string value)
        {
            return string.IsNullOrWhiteSpace(value) || Parse(value).HasValue;
        }

        /// <summary>
        /// 档位对应的玻璃 tint 不透明度。0 表示不透明（纸感）。
        /// 级别越高越实：Veil 55% / Glass 65% / Frost 85% / Sheet 85%。
        /// </summary>
        public static double TintOpacity(MaterialMode mode, int level)
        {
            if (mode == MaterialMode.Paper)
            {
                return 1.0;
            }

            double baseOpacity;
            switch (level)
            {
                case 1:
                    baseOpacity = 0.55;
                    break;
                case 3:
                case 4:
                    baseOpacity = 0.85;
                    break;
                default:
                    baseOpacity = 0.65;
                    break;
            }

            return mode == MaterialMode.Glass ? Math.Min(0.95, baseOpacity + 0.10) : baseOpacity;
        }

        /// <summary>把 <see cref="MaterialMode"/> 转成配置值，供设置页写回。</summary>
        public static string Format(MaterialMode mode)
        {
            return ToConfigValue(mode);
        }
    }
}
