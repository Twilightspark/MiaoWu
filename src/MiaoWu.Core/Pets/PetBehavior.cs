using System;

namespace MiaoWu.Core.Pets
{
    /// <summary>桌宠当前在做什么。同一个状态对应 <see cref="PetSlots"/> 里的一个 slot。</summary>
    public enum PetState
    {
        Idle = 0,
        Sleeping = 1,
        Waking = 2,
        Reacting = 3,
        Dragging = 4
    }

    /// <summary>
    /// 桌宠行为状态机：不碰 UI、不碰计时器，只吃「现在几点 + 发生了什么」，
    /// 产出「该切到哪个状态」。所有分支都能用单元测试固定下来。
    /// </summary>
    public sealed class PetBehavior
    {
        private readonly Func<string, bool> _hasSlot;
        private DateTime _lastActivityUtc;
        private PetState _state;
        private PetState _stateBeforeDrag;

        /// <summary>
        /// hasSlot 用来判断某个 slot 有没有素材：没有 sleep 片段就永远不睡，
        /// 没有 wake 片段就直接醒到 idle，没有 react 片段就只让窗口弹一下。
        /// </summary>
        public PetBehavior(Func<string, bool> hasSlot, DateTime nowUtc)
        {
            _hasSlot = hasSlot ?? (slot => true);
            SleepAfter = TimeSpan.FromMinutes(5);
            _state = PetState.Idle;
            _stateBeforeDrag = PetState.Idle;
            _lastActivityUtc = nowUtc;
        }

        /// <summary>状态变化；宿主据此切换片段。同一个状态不会重复触发。</summary>
        public event EventHandler<PetStateChangedEventArgs> StateChanged;

        /// <summary>点击但没有 react 片段时请求一次窗口弹跳（纯动画，不换片段）。</summary>
        public event EventHandler HopRequested;

        /// <summary>多久没有输入就去睡觉。设置页改了就生效。</summary>
        public TimeSpan SleepAfter { get; set; }

        public PetState State
        {
            get { return _state; }
        }

        public DateTime LastActivityUtc
        {
            get { return _lastActivityUtc; }
        }

        /// <summary>推进时间：只有 Idle 会因长时间无输入转入睡眠。</summary>
        public void Tick(DateTime nowUtc)
        {
            if (_state != PetState.Idle)
            {
                return;
            }

            if (SleepAfter <= TimeSpan.Zero || !_hasSlot(PetSlots.Sleep))
            {
                return;
            }

            if (nowUtc - _lastActivityUtc >= SleepAfter)
            {
                SetState(PetState.Sleeping);
            }
        }

        /// <summary>鼠标移动或键盘输入：记住时间；睡着就叫醒，醒着就只续命。</summary>
        public void NotifyActivity(DateTime nowUtc)
        {
            _lastActivityUtc = nowUtc;

            if (_state == PetState.Sleeping)
            {
                SetState(_hasSlot(PetSlots.Wake) ? PetState.Waking : PetState.Idle);
            }
        }

        /// <summary>
        /// 点击桌宠：睡着先醒；正在播放醒/反应动画时不打断；
        /// 有 react 片段就播一次，没有就让窗口弹一下。
        /// </summary>
        public void NotifyClick(DateTime nowUtc)
        {
            _lastActivityUtc = nowUtc;

            if (_state == PetState.Sleeping)
            {
                SetState(_hasSlot(PetSlots.Wake) ? PetState.Waking : PetState.Idle);
                return;
            }

            if (_state == PetState.Waking || _state == PetState.Reacting)
            {
                return;
            }

            if (_hasSlot(PetSlots.React))
            {
                SetState(PetState.Reacting);
                return;
            }

            EventHandler handler = HopRequested;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }

        /// <summary>开始拖拽：暂停一切自主行为，拖完回到 idle 并重新计时。</summary>
        public void BeginDrag(DateTime nowUtc)
        {
            _lastActivityUtc = nowUtc;
            if (_state == PetState.Dragging)
            {
                return;
            }

            _stateBeforeDrag = _state;
            SetState(PetState.Dragging);
        }

        /// <summary>拖拽结束。被拖过就算刚活动过，不会马上又睡着。</summary>
        public void EndDrag(DateTime nowUtc)
        {
            _lastActivityUtc = nowUtc;
            if (_state != PetState.Dragging)
            {
                return;
            }

            SetState(PetState.Idle);
        }

        /// <summary>一次性片段播完（wake / react）。宿主在帧走到最后时调用。</summary>
        public void NotifyClipCompleted(DateTime nowUtc)
        {
            if (_state == PetState.Waking || _state == PetState.Reacting)
            {
                SetState(PetState.Idle);
            }
        }

        /// <summary>拖拽前的状态（导出给日志与测试看，不参与决策）。</summary>
        public PetState StateBeforeDrag
        {
            get { return _stateBeforeDrag; }
        }

        private void SetState(PetState next)
        {
            if (_state == next)
            {
                return;
            }

            PetState previous = _state;
            _state = next;

            EventHandler<PetStateChangedEventArgs> handler = StateChanged;
            if (handler != null)
            {
                handler(this, new PetStateChangedEventArgs(previous, next));
            }
        }
    }

    /// <summary>状态变化事件参数。</summary>
    public sealed class PetStateChangedEventArgs : EventArgs
    {
        public PetStateChangedEventArgs(PetState previous, PetState current)
        {
            Previous = previous;
            Current = current;
        }

        public PetState Previous { get; }

        public PetState Current { get; }
    }
}
