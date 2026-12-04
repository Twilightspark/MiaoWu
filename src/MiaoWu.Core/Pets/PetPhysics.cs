using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Pets
{
    /// <summary>
    /// 抛掷重力的三档。设置页只暴露「小 / 中 / 大」，具体加速度由这里统一换算，
    /// 免得界面与物理各写一套数字。
    /// </summary>
    public enum PetGravity
    {
        /// <summary>轻：下落最慢，适合把宠物当气球甩。</summary>
        Light = 0,

        /// <summary>中（默认）：比旧版轻一档，抛出去后能看清抛物线。</summary>
        Medium = 1,

        /// <summary>重：旧版手感，落得干脆。</summary>
        Heavy = 2
    }

    /// <summary>重力档位与 config.json 字符串值、DIP/s² 之间的换算。</summary>
    public static class PetGravityLevels
    {
        public const string Light = "light";
        public const string Medium = "medium";
        public const string Heavy = "heavy";

        /// <summary>轻档的加速度（DIP/s²）。</summary>
        public const double LightGravity = 1200.0;

        /// <summary>中档的加速度（DIP/s²）；<see cref="PetPhysicsOptions"/> 的默认值。</summary>
        public const double MediumGravity = 1800.0;

        /// <summary>重档的加速度（DIP/s²），即 v0.10.1 之前的固定手感。</summary>
        public const double HeavyGravity = 2400.0;

        /// <summary>轻档的弹性：重力越小越「弹」，甩出去后会在四边来回多次。</summary>
        public const double LightRestitution = 0.90;

        /// <summary>中档的弹性。</summary>
        public const double MediumRestitution = 0.82;

        /// <summary>重档的弹性：落得干脆，弹几下就停。</summary>
        public const double HeavyRestitution = 0.72;

        /// <summary>档位对应的重力加速度。</summary>
        public static double GravityOf(PetGravity level)
        {
            switch (level)
            {
                case PetGravity.Light:
                    return LightGravity;
                case PetGravity.Heavy:
                    return HeavyGravity;
                default:
                    return MediumGravity;
            }
        }

        /// <summary>
        /// 档位对应的弹性。重力本身只改变飞行时间与弹起高度，不改变撞击次数；
        /// 要让「小 / 中 / 大」在弹跳次数上也拉开差距，每个档位配一个弹性。
        /// </summary>
        public static double RestitutionOf(PetGravity level)
        {
            switch (level)
            {
                case PetGravity.Light:
                    return LightRestitution;
                case PetGravity.Heavy:
                    return HeavyRestitution;
                default:
                    return MediumRestitution;
            }
        }

        public static string ToJson(PetGravity level)
        {
            switch (level)
            {
                case PetGravity.Light:
                    return Light;
                case PetGravity.Heavy:
                    return Heavy;
                default:
                    return Medium;
            }
        }

        /// <summary>未知 / 损坏值回落到中档，旧配置（没有 gravity 键）也落在中档。</summary>
        public static PetGravity Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return PetGravity.Medium;
            }

            string value = text.Trim();
            if (string.Equals(value, Light, StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "small", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "low", StringComparison.OrdinalIgnoreCase))
            {
                return PetGravity.Light;
            }

            if (string.Equals(value, Heavy, StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "large", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "high", StringComparison.OrdinalIgnoreCase))
            {
                return PetGravity.Heavy;
            }

            return PetGravity.Medium;
        }
    }

    /// <summary>
    /// 抛掷手感参数。长度单位是 DIP，时间单位是秒，所以速度是 DIP/s、重力是 DIP/s²。
    /// 默认是中档重力 1800、弹性 0.82、地面摩擦 6/s、空气阻尼 0.5/s、松手速度上限 3000；
    /// 重力档位由设置页控制，其余数值改手感直接改这里与单测。
    /// </summary>
    public sealed class PetPhysicsOptions
    {
        public PetPhysicsOptions()
        {
            Gravity = PetGravityLevels.MediumGravity;
            Restitution = PetGravityLevels.MediumRestitution;
            Friction = 6.0;
            AirDrag = 0.5;
            MaxThrowSpeed = 3000.0;
            ThrowThreshold = 260.0;
            MinBounceSpeed = 70.0;
            RestSpeed = 60.0;
            MaxStepSeconds = 1.0 / 60.0;
            MaxCatchUpSeconds = 0.25;
        }

        /// <summary>默认手感；每次返回新实例，调用方可以按需微调而不影响别人。</summary>
        public static PetPhysicsOptions Default
        {
            get { return new PetPhysicsOptions(); }
        }

        /// <summary>按重力档位建一份手感参数：加速度与弹性都随档位变，其余参数与 <see cref="Default"/> 相同。</summary>
        public static PetPhysicsOptions ForGravity(PetGravity level)
        {
            var options = new PetPhysicsOptions();
            options.Gravity = PetGravityLevels.GravityOf(level);
            options.Restitution = PetGravityLevels.RestitutionOf(level);
            return options;
        }

        /// <summary>重力加速度（DIP/s²）。</summary>
        public double Gravity { get; set; }

        /// <summary>撞到地面 / 侧壁 / 天花板后保留的速度比例（0–1）。</summary>
        public double Restitution { get; set; }

        /// <summary>地面摩擦（每秒的指数衰减系数）；只在落地后作用于水平速度。</summary>
        public double Friction { get; set; }

        /// <summary>空气阻尼（每秒的指数衰减系数），飞行中同时作用于水平与垂直速度；没有它，轻档会弹十几秒。</summary>
        public double AirDrag { get; set; }

        /// <summary>松手速度上限，防止一次快速甩动把宠物扔出屏幕外。</summary>
        public double MaxThrowSpeed { get; set; }

        /// <summary>低于这个松手速度就当成「放下」而不是「抛出」，宠物停在原地。</summary>
        public double ThrowThreshold { get; set; }

        /// <summary>撞击速度低于这个值就不再反弹，直接贴住边界。</summary>
        public double MinBounceSpeed { get; set; }

        /// <summary>落地后水平 / 垂直速度都低于这个值就算停稳。</summary>
        public double RestSpeed { get; set; }

        /// <summary>单次积分的最大步长；60fps 的步长在高速下会穿地，按它再细分。</summary>
        public double MaxStepSeconds { get; set; }

        /// <summary>一次 Tick 最多补算多久：窗口卡顿 / 断点回来后不要把整段轨迹跳过去。</summary>
        public double MaxCatchUpSeconds { get; set; }
    }

    /// <summary>抛掷时撞到的界面；<see cref="None"/> 表示这一帧没撞。</summary>
    public enum PetImpactSurface
    {
        None = 0,
        Floor = 1,
        Ceiling = 2,
        Wall = 3
    }

    /// <summary>
    /// 一帧物理结果。宿主只用两件事：撞没撞（放压扁动画）与撞得多重（压扁幅度）。
    /// </summary>
    public struct PetThrowStep
    {
        /// <summary>这一帧是否撞到了工作区边界。</summary>
        public bool Bounced { get; set; }

        /// <summary>撞到的界面；没撞是 <see cref="PetImpactSurface.None"/>。</summary>
        public PetImpactSurface Surface { get; set; }

        /// <summary>撞击法向速度的绝对值（DIP/s）；没撞是 0。</summary>
        public double ImpactSpeed { get; set; }
    }

    /// <summary>
    /// 松手速度采样：取「最近 120ms 的位移」换算成 DIP/s，和 [01 §11.4](../docs/01-pi-tech-research.md)
    /// 的「速度取最后 120ms 位移」一致。窗口被拖着走时每次移动记一个点，松手时才求速度——
    /// 中途不估算，避免手停住 300ms 再松开还被当成在甩。
    /// </summary>
    public sealed class PetThrowVelocityTracker
    {
        private const int MaxSamples = 32;
        private static readonly TimeSpan StaleAfter = TimeSpan.FromMilliseconds(600);

        private readonly List<Sample> _samples = new List<Sample>(MaxSamples);

        public PetThrowVelocityTracker()
        {
            Window = TimeSpan.FromMilliseconds(120);
        }

        /// <summary>参与求速度的时间窗。</summary>
        public TimeSpan Window { get; set; }

        /// <summary>当前缓存的采样点数；日志与单测用。</summary>
        public int SampleCount
        {
            get { return _samples.Count; }
        }

        /// <summary>开始一次新的拖拽：清掉上一次的采样。</summary>
        public void Reset()
        {
            _samples.Clear();
        }

        /// <summary>记一个位置（DIP）。时间回退或重复位置直接丢弃，不让时间倒流把速度算成负的。</summary>
        public void Add(double x, double y, DateTime utc)
        {
            if (double.IsNaN(x) || double.IsNaN(y))
            {
                return;
            }

            if (_samples.Count > 0)
            {
                Sample tail = _samples[_samples.Count - 1];
                if (utc <= tail.Utc)
                {
                    return;
                }
            }

            _samples.Add(new Sample(x, y, utc));

            // 只留时间窗内的一小段；拖拽久了也不该让列表一直长。
            DateTime cutoff = utc - StaleAfter;
            int drop = 0;
            while (drop < _samples.Count - 2 && _samples[drop].Utc < cutoff)
            {
                drop++;
            }

            if (drop > 0)
            {
                _samples.RemoveRange(0, drop);
            }

            if (_samples.Count > MaxSamples)
            {
                _samples.RemoveRange(0, _samples.Count - MaxSamples);
            }
        }

        /// <summary>
        /// 求松手速度。采样不足、时间窗内没有位移、或者两次采样间隔太短（<c>GetCursorPos</c> 抖动）
        /// 时返回 false，宿主按「放下」处理。速度夹到 <paramref name="maxSpeed"/>。
        /// </summary>
        public bool TryGetVelocity(
            DateTime utc,
            double maxSpeed,
            out double velocityX,
            out double velocityY)
        {
            velocityX = 0;
            velocityY = 0;

            if (_samples.Count < 2)
            {
                return false;
            }

            Sample last = _samples[_samples.Count - 1];

            // 最后一个采样点已经过期：手停住几百毫秒再松手，最后一次位移看起来仍然很快，
            // 但那时人已经不动了，不该把猫甩出去（与类注释「停住 = 放下」一致）。
            if (utc - last.Utc > Window)
            {
                return false;
            }

            DateTime from = utc - Window;
            int anchorIndex = -1;
            for (int i = 0; i < _samples.Count - 1; i++)
            {
                if (_samples[i].Utc >= from)
                {
                    anchorIndex = i;
                    break;
                }
            }

            // 时间窗内只剩最后一个点：退一格用倒数第二个，短距离甩动也算数。
            if (anchorIndex < 0)
            {
                anchorIndex = _samples.Count - 2;
            }

            Sample anchor = _samples[anchorIndex];
            double seconds = (last.Utc - anchor.Utc).TotalSeconds;
            if (seconds < 0.008)
            {
                return false;
            }

            double vx = (last.X - anchor.X) / seconds;
            double vy = (last.Y - anchor.Y) / seconds;
            double speed = Math.Sqrt(vx * vx + vy * vy);
            if (speed <= 0.001)
            {
                return false;
            }

            if (maxSpeed > 0 && speed > maxSpeed)
            {
                double scale = maxSpeed / speed;
                vx *= scale;
                vy *= scale;
            }

            velocityX = vx;
            velocityY = vy;
            return true;
        }

        private struct Sample
        {
            public Sample(double x, double y, DateTime utc)
            {
                X = x;
                Y = y;
                Utc = utc;
            }

            public double X { get; }

            public double Y { get; }

            public DateTime Utc { get; }
        }
    }

    /// <summary>
    /// 抛出之后的自由落体：重力 + 撞边反弹 + 落地摩擦，直到停稳。
    /// 坐标是**脚底锚点**（和 <see cref="PetGeometry"/> 的锚点一致），不是窗口左上角，
    /// 这样猫踩在地面上，而不是画布下沿（画布脚底下方还有一段留白）贴地。
    /// </summary>
    public sealed class PetThrowSimulation
    {
        private readonly PetPhysicsOptions _options;
        private readonly double _workLeft;
        private readonly double _workTop;
        private readonly double _workRight;
        private readonly double _workBottom;
        private readonly double _halfWidth;
        private readonly double _height;
        private readonly bool _hasCeiling;
        private readonly bool _hasWalls;

        private double _anchorLeft;
        private double _anchorTop;
        private double _velocityX;
        private double _velocityY;
        private bool _atRest;

        /// <summary>
        /// <paramref name="halfWidth"/> 是身体半宽（水平撞墙用），<paramref name="height"/> 是
        /// 脚底到头顶的高度（撞天花板用）。两者都用画布像素 × 倍率估出来，不必和占用格完全一致。
        /// </summary>
        public PetThrowSimulation(
            PetPhysicsOptions options,
            double workLeft,
            double workTop,
            double workRight,
            double workBottom,
            double halfWidth,
            double height,
            double anchorLeft,
            double anchorTop,
            double velocityX,
            double velocityY)
        {
            _options = options ?? new PetPhysicsOptions();
            if (_options.MaxThrowSpeed <= 0)
            {
                _options.MaxThrowSpeed = 3000.0;
            }

            if (workRight < workLeft)
            {
                double swap = workLeft;
                workLeft = workRight;
                workRight = swap;
            }

            if (workBottom < workTop)
            {
                double swap = workTop;
                workTop = workBottom;
                workBottom = swap;
            }

            _workLeft = workLeft;
            _workTop = workTop;
            _workRight = workRight;
            _workBottom = workBottom;
            _halfWidth = Math.Max(0.0, halfWidth);
            _height = Math.Max(0.0, height);

            // 工作区比猫还矮时不要做天花板反弹：两个约束会互相抵消，猫会在原地抖。
            _hasCeiling = _height < (workBottom - workTop) - 1.0;

            if (MaxLeft < MinLeft)
            {
                // 工作区比猫还窄：直接落在中间，而不是被夹到右边界外。
                _anchorLeft = (workLeft + workRight) / 2.0;
                _hasWalls = false;
            }
            else
            {
                _anchorLeft = anchorLeft < MinLeft ? MinLeft : (anchorLeft > MaxLeft ? MaxLeft : anchorLeft);
                _hasWalls = true;
            }

            _anchorTop = Math.Min(anchorTop, workBottom);

            double speed = Math.Sqrt(velocityX * velocityX + velocityY * velocityY);
            if (speed > _options.MaxThrowSpeed)
            {
                double scale = _options.MaxThrowSpeed / speed;
                velocityX *= scale;
                velocityY *= scale;
            }

            _velocityX = velocityX;
            _velocityY = velocityY;
        }

        /// <summary>脚底横坐标（DIP）。</summary>
        public double AnchorLeft
        {
            get { return _anchorLeft; }
        }

        /// <summary>脚底纵坐标（DIP）。</summary>
        public double AnchorTop
        {
            get { return _anchorTop; }
        }

        public double VelocityX
        {
            get { return _velocityX; }
        }

        public double VelocityY
        {
            get { return _velocityY; }
        }

        /// <summary>已经停稳，宿主可以退订帧回调并保存位置。</summary>
        public bool IsAtRest
        {
            get { return _atRest; }
        }

        private double MinLeft
        {
            get { return _workLeft + _halfWidth; }
        }

        private double MaxLeft
        {
            get { return _workRight - _halfWidth; }
        }

        /// <summary>
        /// 推进 <paramref name="seconds"/>。内部按 <see cref="PetPhysicsOptions.MaxStepSeconds"/>
        /// 细分，卡顿一次也不会穿地；超过补算上限的那段直接丢掉。
        /// </summary>
        public PetThrowStep Step(double seconds)
        {
            var result = new PetThrowStep();
            if (_atRest || double.IsNaN(seconds) || seconds <= 0)
            {
                return result;
            }

            double remaining = Math.Min(seconds, Math.Max(0.0, _options.MaxCatchUpSeconds));
            double step = Math.Max(0.001, _options.MaxStepSeconds);
            while (remaining > 0.0001 && !_atRest)
            {
                double dt = Math.Min(remaining, step);
                PetThrowStep frame = Integrate(dt);
                if (frame.Bounced)
                {
                    result.Bounced = true;
                    if (frame.ImpactSpeed >= result.ImpactSpeed)
                    {
                        result.ImpactSpeed = frame.ImpactSpeed;
                        result.Surface = frame.Surface;
                    }
                }

                remaining -= dt;
            }

            return result;
        }

        private PetThrowStep Integrate(double dt)
        {
            var step = new PetThrowStep();
            bool onFloor = false;
            double restitution = Clamp(_options.Restitution, 0.0, 0.95);

            _velocityY += _options.Gravity * dt;

            // 空气阻尼：没有它，轻档的 0.90 弹性会让猫在屏幕上弹十几秒。
            double drag = Math.Max(0.0, _options.AirDrag);
            if (drag > 0)
            {
                double decay = Math.Exp(-drag * dt);
                _velocityX *= decay;
                _velocityY *= decay;
            }

            _anchorLeft += _velocityX * dt;
            _anchorTop += _velocityY * dt;

            // 地面：脚底不能落到工作区底边以下。弹起来的速度不够就不弹，直接贴住——
            // 否则弹性调小以后会每帧撞一次地、永远停不下来。
            if (_anchorTop >= _workBottom)
            {
                _anchorTop = _workBottom;
                double impact = Math.Abs(_velocityY);
                double bounce = impact * restitution;
                if (_velocityY > 0 && bounce > _options.MinBounceSpeed)
                {
                    _velocityY = -bounce;
                    step.Bounced = true;
                    step.Surface = PetImpactSurface.Floor;
                    step.ImpactSpeed = impact;
                }
                else
                {
                    _velocityY = 0.0;
                    onFloor = true;
                }
            }
            else if (_hasCeiling && _velocityY < 0 && _anchorTop - _height <= _workTop)
            {
                // 天花板：头顶顶到工作区上沿，速度不会穿出去。只在速度朝上时判定，
                // 免得从贴着顶部的位置松手时被「向下弹」。
                _anchorTop = _workTop + _height;
                double impact = Math.Abs(_velocityY);
                double bounce = impact * restitution;
                if (bounce > _options.MinBounceSpeed)
                {
                    _velocityY = bounce;
                    step.Bounced = true;
                    step.Surface = PetImpactSurface.Ceiling;
                    step.ImpactSpeed = impact;
                }
                else
                {
                    _velocityY = 0.0;
                }
            }

            // 左右墙：夹在 MinLeft / MaxLeft 之间；工作区比猫窄时不做横墙反弹。
            if (_hasWalls && _anchorLeft < MinLeft)
            {
                _anchorLeft = MinLeft;
                double impact = Math.Abs(_velocityX);
                double bounce = impact * restitution;
                _velocityX = _velocityX < 0 && bounce > _options.MinBounceSpeed ? bounce : 0.0;
                if (_velocityX > 0
                    && (!step.Bounced || step.ImpactSpeed < impact))
                {
                    step.Bounced = true;
                    step.Surface = PetImpactSurface.Wall;
                    step.ImpactSpeed = impact;
                }
            }
            else if (_hasWalls && _anchorLeft > MaxLeft)
            {
                _anchorLeft = MaxLeft;
                double impact = Math.Abs(_velocityX);
                double bounce = impact * restitution;
                _velocityX = _velocityX > 0 && bounce > _options.MinBounceSpeed ? -bounce : 0.0;
                if (_velocityX < 0
                    && (!step.Bounced || step.ImpactSpeed < impact))
                {
                    step.Bounced = true;
                    step.Surface = PetImpactSurface.Wall;
                    step.ImpactSpeed = impact;
                }
            }

            if (!_hasWalls)
            {
                // 工作区比猫还窄：没有可反弹的横墙，但也不能让猫飞出工作区——
                // 坐标会写回 ui.pet.left/top，越界后下次启动桌宠就“消失”了。
                _velocityX = 0.0;
                _anchorLeft = (MinLeft + MaxLeft) / 2.0;
            }

            if (onFloor)
            {
                // 地面摩擦只在脚下有支撑时生效；空中不减速，抛物线才好看。
                _velocityX *= Math.Exp(-Math.Max(0.0, _options.Friction) * dt);
            }

            if (onFloor
                && Math.Abs(_velocityY) < _options.RestSpeed
                && Math.Abs(_velocityX) < _options.RestSpeed)
            {
                _velocityX = 0.0;
                _velocityY = 0.0;
                _atRest = true;
            }

            return step;
        }

        private static double Clamp(double value, double minimum, double maximum)
        {
            if (double.IsNaN(value))
            {
                return minimum;
            }

            if (maximum < minimum)
            {
                return minimum;
            }

            return value < minimum ? minimum : (value > maximum ? maximum : value);
        }
    }
}
