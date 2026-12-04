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

        /// <summary>入睡后循环呼吸；没有就停在入睡片段的末帧。</summary>
        public const string SleepLoop = "sleep-loop";

        /// <summary>智能体在等模型（思考中）；循环，直到首个工具调用。</summary>
        public const string Think = "think";

        /// <summary>工具执行中；循环，直到本轮结束。</summary>
        public const string Work = "work";

        /// <summary>一轮正常完成；单次播放，播完回 idle。</summary>
        public const string Done = "done";

        /// <summary>这一轮失败；单次播放，播完回 idle。</summary>
        public const string Error = "error";

        /// <summary>
        /// 逗猫模式：朝逗猫棒跑（循环）。素材约定朝左跑，向右时由窗口水平镜像；
        /// 没有这条就退回待机，并用窗口上下轻颠表现移动。
        /// </summary>
        public const string Run = "run";

        /// <summary>逗猫模式：追上逗猫棒后站着连续扑抓（循环）。没有就退回待机。</summary>
        public const string Pounce = "pounce";

        /// <summary>
        /// 逗猫模式：刚进模式时发现逗猫棒、起身（单次，播完回待机）。
        /// 没有这条就直接进待机，等逗猫棒晃起来再追。
        /// </summary>
        public const string Spotted = "spotted";

        /// <summary>
        /// 逗猫模式：每次从静止开始追时的起跑冲刺（单次，播完接 <see cref="Run"/>）。
        /// 没有这条就直接播跑动片段。
        /// </summary>
        public const string Dash = "dash";

        /// <summary>
        /// 逗猫模式：逗猫棒举得太高、够不着时的起跳扑空（单次，播完回 <see cref="Pounce"/>）。
        /// 没有这条就让窗口自己跳一下。
        /// </summary>
        public const string Hop = "hop";

        public static bool IsKnown(string slot)
        {
            return string.Equals(slot, Idle, StringComparison.Ordinal)
                || string.Equals(slot, Sleep, StringComparison.Ordinal)
                || string.Equals(slot, SleepLoop, StringComparison.Ordinal)
                || string.Equals(slot, Wake, StringComparison.Ordinal)
                || string.Equals(slot, React, StringComparison.Ordinal)
                || string.Equals(slot, Drag, StringComparison.Ordinal)
                || string.Equals(slot, Think, StringComparison.Ordinal)
                || string.Equals(slot, Work, StringComparison.Ordinal)
                || string.Equals(slot, Done, StringComparison.Ordinal)
                || string.Equals(slot, Error, StringComparison.Ordinal)
                || string.Equals(slot, Run, StringComparison.Ordinal)
                || string.Equals(slot, Pounce, StringComparison.Ordinal)
                || string.Equals(slot, Spotted, StringComparison.Ordinal)
                || string.Equals(slot, Dash, StringComparison.Ordinal)
                || string.Equals(slot, Hop, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// 一个远程动作包：基础包之外的可选片段（额外待机、点击彩蛋……）。
    /// 包里的片段和基础包共用同一张钉死的画布，才能直接并进同一份 manifest——
    /// 画布对不上说明包是给旧版本烘焙的，整包丢弃而不是硬塞进去让它错位。
    /// </summary>
    public sealed class PetPackManifest
    {
        public PetPackManifest()
        {
            Id = string.Empty;
            Title = string.Empty;
            Description = string.Empty;
            Version = 1;
            CanvasWidth = 0;
            CanvasHeight = 0;
            Clips = new List<PetClip>();
        }

        /// <summary>包 id，同时是本地缓存目录名（<c>pets\{id}</c>）。</summary>
        public string Id { get; set; }

        public string Title { get; set; }

        public string Description { get; set; }

        public int Version { get; set; }

        public int CanvasWidth { get; set; }

        public int CanvasHeight { get; set; }

        public double AnchorX { get; set; }

        public double AnchorY { get; set; }

        public IList<PetClip> Clips { get; set; }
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

        /// <summary>
        /// 这一帧实体格的外接矩形（含边界，单位是格）。整帧透明时返回 false。
        /// 抛掷物理用待机片段的外接矩形估算「脚底到头顶」和身体半宽，
        /// 免得把画布上方 / 两侧的透明留白也当成身体。
        /// </summary>
        public bool TryGetBounds(out int left, out int top, out int right, out int bottom)
        {
            left = 0;
            top = 0;
            right = 0;
            bottom = 0;
            if (Empty)
            {
                return false;
            }

            int minColumn = Columns;
            int minRow = Rows;
            int maxColumn = -1;
            int maxRow = -1;
            for (int row = 0; row < Rows; row++)
            {
                for (int column = 0; column < Columns; column++)
                {
                    if (!_cells[row * Columns + column])
                    {
                        continue;
                    }

                    if (column < minColumn)
                    {
                        minColumn = column;
                    }

                    if (column > maxColumn)
                    {
                        maxColumn = column;
                    }

                    if (row < minRow)
                    {
                        minRow = row;
                    }

                    if (row > maxRow)
                    {
                        maxRow = row;
                    }
                }
            }

            left = minColumn;
            top = minRow;
            right = maxColumn;
            bottom = maxRow;
            return true;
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

        /// <summary>
        /// 缺帧数据时的兜底占用格。共享一份常量：以前每次调用都 new 20×15 的布尔数组，
        /// 鼠标移动时逐帧调用会持续分配。
        /// </summary>
        private static readonly PetFrameMask FallbackMask = PetFrameMask.Everything(20, 15);

        /// <summary>取第 index 帧的占用格；缺数据时退回整块画布。</summary>
        public PetFrameMask MaskAt(int index)
        {
            if (Masks != null && index >= 0 && index < Masks.Count && Masks[index] != null)
            {
                return Masks[index];
            }

            return FallbackMask;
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

        /// <summary>画布（尺寸 + 锚点）是否和本套素材一致；锚点允许半个像素的烘焙误差。</summary>
        public bool MatchesCanvas(int width, int height, double anchorX, double anchorY)
        {
            return width == CanvasWidth
                && height == CanvasHeight
                && Math.Abs(anchorX - AnchorX) <= 0.75
                && Math.Abs(anchorY - AnchorY) <= 0.75;
        }

        /// <summary>
        /// 按 slot 随机挑一条：同一个槽位有多条时（基础片段 + 扩展包变体），
        /// 每次换一条，而不是永远只播第一条。<paramref name="random"/> 为 null 时取第一条。
        /// </summary>
        public PetClip PickBySlot(string slot, Random random)
        {
            if (Clips == null || string.IsNullOrEmpty(slot))
            {
                return null;
            }

            var matches = new List<PetClip>(2);
            foreach (PetClip clip in Clips)
            {
                if (clip != null && clip.Frames > 0
                    && string.Equals(clip.Slot, slot, StringComparison.Ordinal))
                {
                    matches.Add(clip);
                }
            }

            if (matches.Count == 0)
            {
                return null;
            }

            if (matches.Count == 1 || random == null)
            {
                return matches[0];
            }

            return matches[random.Next(matches.Count)];
        }

        /// <summary>
        /// 把一个动作包并进来：同画布、同锚点的片段直接追加，同名 id 跳过
        /// （基础包优先）。返回 false 表示整包不可用，<paramref name="reason"/> 是给日志看的原因。
        /// </summary>
        public bool TryAddPack(PetPackManifest pack, out string reason)
        {
            reason = null;
            if (pack == null || pack.Clips == null || pack.Clips.Count == 0)
            {
                reason = "动作包里没有片段";
                return false;
            }

            if (!MatchesCanvas(pack.CanvasWidth, pack.CanvasHeight, pack.AnchorX, pack.AnchorY))
            {
                reason = "动作包的画布 " + pack.CanvasWidth + "×" + pack.CanvasHeight
                    + " 与当前素材 " + CanvasWidth + "×" + CanvasHeight + " 不一致";
                return false;
            }

            if (Clips == null)
            {
                Clips = new List<PetClip>();
            }

            int added = 0;
            foreach (PetClip clip in pack.Clips)
            {
                if (clip == null || string.IsNullOrWhiteSpace(clip.Id) || clip.Frames <= 0)
                {
                    continue;
                }

                if (clip.Width != CanvasWidth || clip.Height != CanvasHeight)
                {
                    continue;
                }

                if (FindById(clip.Id) != null)
                {
                    continue;
                }

                Clips.Add(clip);
                added++;
            }

            if (added == 0)
            {
                reason = "动作包里没有可用的新片段";
                return false;
            }

            return true;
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
