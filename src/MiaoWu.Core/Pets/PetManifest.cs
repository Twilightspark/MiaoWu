using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Pets
{
    /// <summary>
    /// 桌宠片段在运行时承担的职责。雪碧图里的每个片段都标一个 slot，
    /// 应用按 slot 找片段：同一个 slot 以后可以有多条（随机播放），换素材不用改代码。
    /// </summary>
    public static class PetSlots
    {
        /// <summary>常驻循环（呼吸、眨眼、甩尾）。没有它就没有桌宠。</summary>
        public const string Idle = "idle";

        /// <summary>长时间无操作后躺下睡觉；单次播放，停在最后一帧。</summary>
        public const string Sleep = "sleep";

        /// <summary>被输入唤醒；单次播放，播完回 idle。</summary>
        public const string Wake = "wake";

        /// <summary>点击反应；单次播放，播完回 idle。</summary>
        public const string React = "react";

        /// <summary>被拖拽时；没有就用当前帧保持不动。</summary>
        public const string Drag = "drag";

        public static bool IsKnown(string slot)
        {
            return string.Equals(slot, Idle, StringComparison.Ordinal)
                || string.Equals(slot, Sleep, StringComparison.Ordinal)
                || string.Equals(slot, Wake, StringComparison.Ordinal)
                || string.Equals(slot, React, StringComparison.Ordinal)
                || string.Equals(slot, Drag, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// 一帧的粗粒度占用格：把画布切成 columns × rows 个格子，记录哪些格子有实体像素。
    /// 逐点命中测试用它判断鼠标是否落在猫身上（透明处要能点穿到桌面），
    /// 比读整帧 alpha 便宜，也比外接矩形准。
    /// </summary>
    public sealed class PetFrameMask
    {
        private readonly bool[] _cells;

        public PetFrameMask(int columns, int rows, bool[] cells)
        {
            if (columns <= 0 || rows <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(columns), "占用格必须大于 0。");
            }

            if (cells == null || cells.Length != columns * rows)
            {
                throw new ArgumentException("占用格数量必须等于 columns × rows。", nameof(cells));
            }

            Columns = columns;
            Rows = rows;
            _cells = cells;
            Empty = !Array.Exists(cells, cell => cell);
        }

        public int Columns { get; }

        public int Rows { get; }

        /// <summary>整帧都是透明的（素材算错或空帧）；命中的话不该拦住点击。</summary>
        public bool Empty { get; }

        /// <summary>归一化坐标（0..1）是否落在实体格上；越界一律返回 false。</summary>
        public bool Contains(double normalizedX, double normalizedY)
        {
            if (Empty
                || double.IsNaN(normalizedX) || double.IsNaN(normalizedY)
                || normalizedX < 0 || normalizedX > 1
                || normalizedY < 0 || normalizedY > 1)
            {
                return false;
            }

            int column = (int)(normalizedX * Columns);
            int row = (int)(normalizedY * Rows);
            if (column >= Columns)
            {
                column = Columns - 1;
            }

            if (row >= Rows)
            {
                row = Rows - 1;
            }

            return _cells[row * Columns + column];
        }

        /// <summary>没有占用格数据时的兜底：整块画布都算命中。</summary>
        public static PetFrameMask Everything(int columns, int rows)
        {
            var cells = new bool[columns * rows];
            for (int i = 0; i < cells.Length; i++)
            {
                cells[i] = true;
            }

            return new PetFrameMask(columns, rows, cells);
        }
    }

    /// <summary>
    /// 一条动作：一张横向排列的雪碧图 + 播放参数 + 逐帧占用格。
    /// 画布尺寸与锚点由生成脚本算出（见 tools/pet/pet_pipeline.py），这里只承载结果。
    /// </summary>
    public sealed class PetClip
    {
        public PetClip()
        {
            Label = string.Empty;
            Slot = PetSlots.Idle;
            Fps = 12;
            Frames = 0;
            Width = 1;
            Height = 1;
            Masks = new List<PetFrameMask>();
        }

        /// <summary>素材里的片段 id，同时是雪碧图文件名（不含扩展名）。</summary>
        public string Id { get; set; }

        /// <summary>运行时职责，取值见 <see cref="PetSlots"/>。</summary>
        public string Slot { get; set; }

        /// <summary>设置页与调试用的显示名。</summary>
        public string Label { get; set; }

        /// <summary>雪碧图绝对路径。</summary>
        public string SheetPath { get; set; }

        public double Fps { get; set; }

        public int Frames { get; set; }

        /// <summary>单帧画布宽（雪碧图总宽 = Width × Frames）。</summary>
        public int Width { get; set; }

        public int Height { get; set; }

        /// <summary>脚底锚点在单帧画布里的位置；窗口按它贴地。</summary>
        public double AnchorX { get; set; }

        public double AnchorY { get; set; }

        public bool Loop { get; set; }

        /// <summary>非循环片段播完停在最后一帧，而不是回到 idle。</summary>
        public bool HoldLast { get; set; }

        public IList<PetFrameMask> Masks { get; set; }

        /// <summary>每帧应停留的毫秒数；非法 fps 回落到 12。</summary>
        public TimeSpan FrameInterval
        {
            get
            {
                double fps = Fps > 0.5 && Fps < 120 ? Fps : 12.0;
                return TimeSpan.FromMilliseconds(1000.0 / fps);
            }
        }

        /// <summary>取第 index 帧的占用格；缺数据时退回整块画布。</summary>
        public PetFrameMask MaskAt(int index)
        {
            if (Masks != null && index >= 0 && index < Masks.Count && Masks[index] != null)
            {
                return Masks[index];
            }

            return PetFrameMask.Everything(20, 15);
        }
    }

    /// <summary>
    /// 一套桌宠素材：画布尺寸、锚点与全部动作。素材缺失或损坏时返回 null，
    /// 让桌宠安静地不启动，而不是让应用起不来。
    /// </summary>
    public sealed class PetManifest
    {
        public PetManifest()
        {
            Version = 1;
            Clips = new List<PetClip>();
        }

        public int Version { get; set; }

        public int CanvasWidth { get; set; }

        public int CanvasHeight { get; set; }

        public double AnchorX { get; set; }

        public double AnchorY { get; set; }

        public IList<PetClip> Clips { get; set; }

        /// <summary>按 slot 找第一条可用片段；没有则返回 null。</summary>
        public PetClip FindBySlot(string slot)
        {
            if (string.IsNullOrEmpty(slot) || Clips == null)
            {
                return null;
            }

            for (int i = 0; i < Clips.Count; i++)
            {
                PetClip clip = Clips[i];
                if (clip != null && clip.Frames > 0
                    && string.Equals(clip.Slot, slot, StringComparison.Ordinal))
                {
                    return clip;
                }
            }

            return null;
        }

        public PetClip FindById(string id)
        {
            if (string.IsNullOrEmpty(id) || Clips == null)
            {
                return null;
            }

            for (int i = 0; i < Clips.Count; i++)
            {
                PetClip clip = Clips[i];
                if (clip != null && string.Equals(clip.Id, id, StringComparison.Ordinal))
                {
                    return clip;
                }
            }

            return null;
        }

        /// <summary>
        /// 修掉不可用的数值（画布为 0、帧数为 0、锚点落在画布外），
        /// 丢掉完全没有帧的片段。损坏的 manifest 只会让桌宠变小或消失，不会抛异常。
        /// </summary>
        public void Normalize()
        {
            if (Version <= 0)
            {
                Version = 1;
            }

            if (CanvasWidth <= 0 || CanvasHeight <= 0)
            {
                int width = 0;
                int height = 0;
                if (Clips != null)
                {
                    foreach (PetClip clip in Clips)
                    {
                        if (clip != null && clip.Width > 0 && clip.Height > 0)
                        {
                            width = Math.Max(width, clip.Width);
                            height = Math.Max(height, clip.Height);
                        }
                    }
                }

                CanvasWidth = width > 0 ? width : 1;
                CanvasHeight = height > 0 ? height : 1;
            }

            AnchorX = Clamp(AnchorX, 0, CanvasWidth, CanvasWidth / 2.0);
            AnchorY = Clamp(AnchorY, 0, CanvasHeight, CanvasHeight);

            var kept = new List<PetClip>();
            if (Clips != null)
            {
                foreach (PetClip clip in Clips)
                {
                    if (clip == null || string.IsNullOrWhiteSpace(clip.Id) || clip.Frames <= 0)
                    {
                        continue;
                    }

                    if (clip.Width <= 0 || clip.Height <= 0)
                    {
                        clip.Width = CanvasWidth;
                        clip.Height = CanvasHeight;
                    }

                    clip.AnchorX = Clamp(clip.AnchorX, 0, clip.Width, AnchorX);
                    clip.AnchorY = Clamp(clip.AnchorY, 0, clip.Height, AnchorY);
                    if (!PetSlots.IsKnown(clip.Slot))
                    {
                        clip.Slot = clip.Id;
                    }

                    if (string.IsNullOrWhiteSpace(clip.Label))
                    {
                        clip.Label = clip.Id;
                    }

                    kept.Add(clip);
                }
            }

            Clips = kept;
        }

        private static double Clamp(double value, double minimum, double maximum, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                value = fallback;
            }

            if (value < minimum)
            {
                return minimum;
            }

            return value > maximum ? maximum : value;
        }
    }
}
