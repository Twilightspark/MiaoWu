using System;

namespace MiaoWu.Core.Pets
{
    /// <summary>逗猫模式里桌宠当前的动作，宿主据此挑片段。</summary>
    public enum PetTeaserPhase
    {
        /// <summary>逗猫棒没在动：桌宠待在原地，回到待机。</summary>
        Idle = 0,

        /// <summary>逗猫棒在晃：正朝它跑。</summary>
        Chasing = 1,

        /// <summary>已经跑到逗猫棒旁边：站着连续扑抓。</summary>
        Pouncing = 2
    }

    /// <summary>
    /// 逗猫模式的追逐逻辑：纯数据，不碰窗口与计时器。
    ///
    /// 规则只有三条，但每一条都影响手感：
    /// <list type="bullet">
    /// <item>只有逗猫棒在晃（速度过阈值）才追；停下不到半秒就收势，避免鼠标一停猫还抽风；</item>
    /// <item>目标是「逗猫棒旁边一个身位」，不是逗猫棒本身——猫站在旁边伸爪才扑得到；</item>
    /// <item>只沿脚底线横移，不飞起来：逗猫棒举高时猫在下面抬头 / 起跳，由宿主补动画。</item>
    /// </list>
    /// 坐标都是脚底锚点的 X（DIP），Y 由宿主保持不动。
    /// </summary>
    public sealed class PetTeaserChase
    {
        /// <summary>默认跑速（DIP/s）：比抛掷慢，但足够在 1–2 秒内横穿半块屏。</summary>
        public const double DefaultRunSpeed = 680.0;

        /// <summary>逗猫棒算「在晃」的速度阈值（DIP/s）；低于它视为静止。</summary>
        public const double DefaultWandSpeed = 90.0;

        /// <summary>停手后还追多久：鼠标刚停时让猫把最后一步跑完。</summary>
        public const double DefaultHoldSeconds = 0.45;

        /// <summary>停在离逗猫棒多远：身体半宽 + 这段空隙。</summary>
        public const double DefaultGap = 18.0;

        private readonly double _minAnchorLeft;
        private readonly double _maxAnchorLeft;
        private readonly double _bodyHalfWidth;
        private readonly double _gap;
        private readonly double _runSpeed;
        private readonly double _wandSpeed;
        private readonly double _holdSeconds;

        private double _anchorLeft;
        private double _wandLeft;
        private DateTime _lastWandMoveUtc;
        private PetTeaserPhase _phase;
        private int _facing = 1;

        /// <summary>
        /// <paramref name="minAnchorLeft"/> / <paramref name="maxAnchorLeft"/> 是脚底锚点允许的范围，
        /// 宿主按「整只猫留在工作区里」算；<paramref name="bodyHalfWidth"/> 用待机帧量出的可见半宽。
        /// </summary>
        public PetTeaserChase(
            double minAnchorLeft,
            double maxAnchorLeft,
            double bodyHalfWidth,
            double gap = DefaultGap,
            double runSpeed = DefaultRunSpeed,
            double wandSpeed = DefaultWandSpeed,
            double holdSeconds = DefaultHoldSeconds)
        {
            if (double.IsNaN(minAnchorLeft) || double.IsInfinity(minAnchorLeft))
            {
                minAnchorLeft = 0;
            }

            if (double.IsNaN(maxAnchorLeft) || double.IsInfinity(maxAnchorLeft))
            {
                maxAnchorLeft = minAnchorLeft;
            }

            if (maxAnchorLeft < minAnchorLeft)
            {
                double swap = minAnchorLeft;
                minAnchorLeft = maxAnchorLeft;
                maxAnchorLeft = swap;
            }

            _minAnchorLeft = minAnchorLeft;
            _maxAnchorLeft = maxAnchorLeft;
            _bodyHalfWidth = Clamp(bodyHalfWidth, 8.0, 400.0);
            _gap = Clamp(gap, 0.0, 200.0);
            _runSpeed = Clamp(runSpeed, 30.0, 4000.0);
            _wandSpeed = Clamp(wandSpeed, 1.0, 4000.0);
            _holdSeconds = Clamp(holdSeconds, 0.0, 5.0);
            _anchorLeft = minAnchorLeft;
            _phase = PetTeaserPhase.Idle;
        }

        /// <summary>脚底锚点当前 X（DIP）。</summary>
        public double AnchorLeft
        {
            get { return _anchorLeft; }
        }

        /// <summary>逗猫棒最后一次喂进来的 X；还没喂过时等于起始锚点。</summary>
        public double WandLeft
        {
            get { return _wandLeft; }
        }

        /// <summary>1 = 朝右，-1 = 朝左。素材约定朝左，宿主据此镜像。</summary>
        public int Facing
        {
            get { return _facing; }
        }

        public PetTeaserPhase Phase
        {
            get { return _phase; }
        }

        /// <summary>模式开始时把锚点放到桌宠现在的位置；越界就夹进工作区。</summary>
        public void Begin(DateTime nowUtc, double anchorLeft)
        {
            _anchorLeft = Clamp(anchorLeft, _minAnchorLeft, _maxAnchorLeft);
            _wandLeft = _anchorLeft;
            _lastWandMoveUtc = DateTime.MinValue;
            _phase = PetTeaserPhase.Idle;
            _facing = 1;
        }

        /// <summary>
        /// 推进一步。返回窗口是否需要移动（锚点变了）。
        /// <paramref name="wandSpeed"/> 是逗猫棒最近一次移动的速度，停手后由宿主传 0。
        /// </summary>
        public bool Update(DateTime nowUtc, double wandLeft, double wandSpeed, double elapsedSeconds)
        {
            if (double.IsNaN(wandLeft) || double.IsInfinity(wandLeft))
            {
                return false;
            }

            _wandLeft = wandLeft;

            if (!double.IsNaN(wandSpeed) && !double.IsInfinity(wandSpeed) && wandSpeed >= _wandSpeed)
            {
                _lastWandMoveUtc = nowUtc;
            }

            bool active = _lastWandMoveUtc != DateTime.MinValue
                && (nowUtc - _lastWandMoveUtc).TotalSeconds <= _holdSeconds;
            if (!active)
            {
                if (_phase != PetTeaserPhase.Idle)
                {
                    _phase = PetTeaserPhase.Idle;
                }

                return false;
            }

            // 目标在逗猫棒靠猫的那一侧；宠物中心与逗猫棒重合时沿用上一次朝向，避免左右抖。
            bool wandOnRight = wandLeft >= _anchorLeft;
            double target = wandOnRight
                ? wandLeft - (_bodyHalfWidth + _gap)
                : wandLeft + (_bodyHalfWidth + _gap);
            target = Clamp(target, _minAnchorLeft, _maxAnchorLeft);

            double delta = target - _anchorLeft;
            if (Math.Abs(delta) > 0.5)
            {
                _facing = delta > 0 ? 1 : -1;
            }

            double step = _runSpeed * Math.Max(0.0, Math.Min(elapsedSeconds, 0.2));
            if (Math.Abs(delta) <= step)
            {
                _anchorLeft = target;
            }
            else
            {
                _anchorLeft += delta > 0 ? step : -step;
            }

            _anchorLeft = Clamp(_anchorLeft, _minAnchorLeft, _maxAnchorLeft);

            // 到点判定用「猫中心离逗猫棒一个身位」：夹到屏幕边缘时也算到点，
            // 否则猫会贴着边一直做跑的动作。
            _phase = Math.Abs(wandLeft - _anchorLeft) <= _bodyHalfWidth + _gap + 2.0
                ? PetTeaserPhase.Pouncing
                : PetTeaserPhase.Chasing;
            return Math.Abs(delta) > 0.01;
        }

        private static double Clamp(double value, double minimum, double maximum)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return minimum;
            }

            if (value < minimum)
            {
                return minimum;
            }

            return value > maximum ? maximum : value;
        }
    }
}
