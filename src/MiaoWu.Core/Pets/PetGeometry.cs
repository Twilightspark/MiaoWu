using System;

namespace MiaoWu.Core.Pets
{
    /// <summary>
    /// 桌宠窗口的摆放：窗口按画布尺寸显示，脚底锚点贴住屏幕上的一个点。
    /// 拖拽时只需要把「想让猫站在哪」换算成窗口左上角，反过来也能把窗口位置还原成锚点。
    /// </summary>
    public static class PetGeometry
    {
        /// <summary>锚点落在 windowAnchor（DIP）时，窗口左上角应在的位置。</summary>
        public static void GetWindowOrigin(
            PetManifest manifest,
            double scale,
            double anchorLeft,
            double anchorTop,
            out double left,
            out double top)
        {
            if (manifest == null)
            {
                throw new ArgumentNullException(nameof(manifest));
            }

            double effective = NormalizeScale(scale);
            left = anchorLeft - manifest.AnchorX * effective;
            top = anchorTop - manifest.AnchorY * effective;
        }

        /// <summary>窗口左上角 → 脚底锚点。</summary>
        public static void GetAnchor(
            PetManifest manifest,
            double scale,
            double left,
            double top,
            out double anchorLeft,
            out double anchorTop)
        {
            if (manifest == null)
            {
                throw new ArgumentNullException(nameof(manifest));
            }

            double effective = NormalizeScale(scale);
            anchorLeft = left + manifest.AnchorX * effective;
            anchorTop = top + manifest.AnchorY * effective;
        }

        /// <summary>窗口在屏幕上的显示尺寸（DIP）。</summary>
        public static void GetWindowSize(
            PetManifest manifest,
            double scale,
            out double width,
            out double height)
        {
            if (manifest == null)
            {
                throw new ArgumentNullException(nameof(manifest));
            }

            double effective = NormalizeScale(scale);
            width = Math.Max(1.0, manifest.CanvasWidth * effective);
            height = Math.Max(1.0, manifest.CanvasHeight * effective);
        }

        /// <summary>
        /// 把窗口夹回工作区：至少留 <paramref name="visible"/> 像素的可抓取范围。
        /// 显示器拔掉、分辨率变化之后桌宠不会跑到屏幕外面再也点不到。
        /// </summary>
        public static void ClampToWorkArea(
            ref double left,
            ref double top,
            double width,
            double height,
            double workLeft,
            double workTop,
            double workRight,
            double workBottom,
            double visible)
        {
            if (double.IsNaN(left) || double.IsInfinity(left))
            {
                left = workRight - width - visible;
            }

            if (double.IsNaN(top) || double.IsInfinity(top))
            {
                top = workBottom - height - visible;
            }

            double minLeft = workLeft - width + visible;
            double maxLeft = workRight - visible;
            double minTop = workTop - height + visible;
            double maxTop = workBottom - visible;

            if (minLeft > maxLeft)
            {
                minLeft = maxLeft = workLeft;
            }

            if (minTop > maxTop)
            {
                minTop = maxTop = workTop;
            }

            left = Math.Min(Math.Max(left, minLeft), maxLeft);
            top = Math.Min(Math.Max(top, minTop), maxTop);
        }

        /// <summary>缩放范围：太小看不清、太大挡住工作区。</summary>
        public static double NormalizeScale(double scale)
        {
            if (double.IsNaN(scale) || double.IsInfinity(scale))
            {
                return 1.0;
            }

            if (scale < 0.5)
            {
                return 0.5;
            }

            return scale > 2.0 ? 2.0 : scale;
        }
    }
}
