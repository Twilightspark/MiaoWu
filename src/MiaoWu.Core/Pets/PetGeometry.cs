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
        /// 可见身体尺寸（DIP）：<paramref name="halfWidth"/> 是从脚底锚点到身体最外缘的横向距离，
        /// <paramref name="height"/> 是从脚底锚点到头顶的纵向距离。
        ///
        /// 画布上下 / 左右都留了给躺姿、悬空与头顶特效的透明边，直接拿画布尺寸或
        /// <see cref="PetManifest.AnchorY"/> 当身高，猫会在离天花板还有一大截时就被弹回来。
        /// 这里用待机片段逐帧占用格的并集量出真实轮廓；没有占用格时才退回旧估法。
        /// </summary>
        public static void GetBodySize(
            PetManifest manifest,
            double scale,
            out double halfWidth,
            out double height)
        {
            if (manifest == null)
            {
                throw new ArgumentNullException(nameof(manifest));
            }

            double effective = NormalizeScale(scale);
            halfWidth = Math.Max(24.0, manifest.CanvasWidth * effective * 0.25);
            height = Math.Max(24.0, manifest.AnchorY * effective);

            PetClip clip = manifest.FindBySlot(PetSlots.Idle) ?? FirstClipWithMasks(manifest);
            if (clip == null)
            {
                return;
            }

            int left;
            int top;
            int right;
            int bottom;
            int columns;
            int rows;
            if (!TryGetMaskBounds(clip, out left, out top, out right, out bottom, out columns, out rows))
            {
                return;
            }

            double cellWidth = clip.Width / (double)columns;
            double cellHeight = clip.Height / (double)rows;
            double anchorX = clip.AnchorX > 0 ? clip.AnchorX : manifest.AnchorX;
            double anchorY = clip.AnchorY > 0 ? clip.AnchorY : manifest.AnchorY;

            double bodyLeft = left * cellWidth;
            double bodyRight = (right + 1) * cellWidth;
            double bodyTop = top * cellHeight;

            double measuredHeight = (anchorY - bodyTop) * effective;
            double measuredHalfWidth = Math.Max(anchorX - bodyLeft, bodyRight - anchorX) * effective;

            if (measuredHeight >= 8.0)
            {
                height = Math.Min(measuredHeight, manifest.CanvasHeight * effective);
            }

            if (measuredHalfWidth >= 8.0)
            {
                halfWidth = Math.Min(measuredHalfWidth, manifest.CanvasWidth * effective / 2.0);
            }
        }

        private static PetClip FirstClipWithMasks(PetManifest manifest)
        {
            if (manifest.Clips == null)
            {
                return null;
            }

            foreach (PetClip clip in manifest.Clips)
            {
                if (clip != null && clip.Frames > 0 && clip.Masks != null && clip.Masks.Count > 0)
                {
                    return clip;
                }
            }

            return null;
        }

        /// <summary>把片段所有帧的占用格并成一张外接矩形；帧数据不完整时跳过。</summary>
        private static bool TryGetMaskBounds(
            PetClip clip,
            out int left,
            out int top,
            out int right,
            out int bottom,
            out int columns,
            out int rows)
        {
            left = int.MaxValue;
            top = int.MaxValue;
            right = int.MinValue;
            bottom = int.MinValue;
            columns = 0;
            rows = 0;

            if (clip == null || clip.Masks == null)
            {
                return false;
            }

            foreach (PetFrameMask mask in clip.Masks)
            {
                if (mask == null || mask.Empty)
                {
                    continue;
                }

                if (columns == 0)
                {
                    columns = mask.Columns;
                    rows = mask.Rows;
                }
                else if (mask.Columns != columns || mask.Rows != rows)
                {
                    continue;
                }

                int frameLeft;
                int frameTop;
                int frameRight;
                int frameBottom;
                if (!mask.TryGetBounds(out frameLeft, out frameTop, out frameRight, out frameBottom))
                {
                    continue;
                }

                left = Math.Min(left, frameLeft);
                top = Math.Min(top, frameTop);
                right = Math.Max(right, frameRight);
                bottom = Math.Max(bottom, frameBottom);
            }

            return columns > 0 && right >= left && bottom >= top;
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

        /// <summary>
        /// 缩放范围：太小看不清、太大挡住工作区。上下限只保留
        /// <see cref="MiaoWu.Core.Settings.PetSettings.MinScale"/> / <c>MaxScale</c> 一处，
        /// 避免这里 0.5–2.0、设置页 0.6–1.6 两套权威区间。
        /// </summary>
        public static double NormalizeScale(double scale)
        {
            if (double.IsNaN(scale) || double.IsInfinity(scale))
            {
                return 1.0;
            }

            if (scale < MiaoWu.Core.Settings.PetSettings.MinScale)
            {
                return MiaoWu.Core.Settings.PetSettings.MinScale;
            }

            return scale > MiaoWu.Core.Settings.PetSettings.MaxScale
                ? MiaoWu.Core.Settings.PetSettings.MaxScale
                : scale;
        }
    }
}
