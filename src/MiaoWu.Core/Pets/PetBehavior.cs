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
        Dragging = 4,

        /// <summary>智能体在等模型（思考中）。</summary>
        Thinking = 5,

        /// <summary>工具执行中。</summary>
        Working = 6,

        /// <summary>一轮正常完成，正在播一次性庆祝片段。</summary>
        Finished = 7,

        /// <summary>这一轮失败，正在播一次性出错片段。</summary>
        Failed = 8,

        /// <summary>
        /// 被甩出去、正在空中飞。飞行期间播待机（初始状态）而不是拖拽片段，
        /// 落地（<see cref="EndThrow"/>）后再回到工作档或空闲。
        /// </summary>
        Thrown = 9,

        /// <summary>
        /// 逗猫模式：用户在晃逗猫棒。窗口位置由宿主按 <see cref="PetTeaserChase"/> 推进，
        /// 片段固定为跑 / 扑抓；不睡、不响应点击，工作档位只记下来等退出后补。
        /// </summary>
        Teasing = 10
    }

    /// <summary>
    /// 智能体工作状态。桌宠据此挑 think / work / done / error 片段；
    /// <see cref="None"/> 表示没有正在跑的一轮，回到 idle。
    /// 六档里的「整理 / 等待」还没有对应片段与事件，暂不建模。
    /// </summary>
    public enum PetWorkState
    {
        None = 0,
        Thinking = 1,
        Working = 2,
        Done = 3,
        Error = 4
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
        private PetWorkState _work;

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

        /// <summary>
        /// 当前工作档位（思考 / 干活 / 完成 / 出错）。为 <see cref="PetWorkState.None"/>
        /// 表示桌宠只在待机、睡觉与点击反应之间切换。
        /// </summary>
        public PetWorkState WorkState
        {
            get { return _work; }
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

        /// <summary>
        /// 智能体的工作状态变化。睡着时不响应（醒来按空闲处理）；正被拖拽 / 播醒或反应片段时
        /// 先记下，等片段结束再落到对应状态。没有对应片段时整档忽略，桌宠保持原样。
        /// </summary>
        public void NotifyWork(PetWorkState work, DateTime nowUtc)
        {
            // 没有 work 片段时用「思考」顶上：工具执行期间保持同一个循环，
            // 而不是每一步都掉回 idle 再切回来（那会抖成闪烁）。
            if (work == PetWorkState.Working
                && !_hasSlot(PetSlots.Work)
                && _hasSlot(PetSlots.Think))
            {
                work = PetWorkState.Thinking;
            }

            if (work != PetWorkState.None && !_hasSlot(SlotFor(work)))
            {
                work = PetWorkState.None;
            }

            if (_state == PetState.Sleeping)
            {
                // 睡着时静默：不因为后台在跑就突然醒来，也不在醒来后补播过期的状态。
                return;
            }

            _lastActivityUtc = nowUtc;
            _work = work;

            if (IsTransient())
            {
                return;
            }

            ApplyWork();
        }

        /// <summary>在播的是「盖住工作态」的临时状态（醒 / 反应 / 拖拽 / 飞行 / 睡觉 / 逗猫）。</summary>
        private bool IsTransient()
        {
            return _state == PetState.Sleeping
                || _state == PetState.Waking
                || _state == PetState.Reacting
                || _state == PetState.Dragging
                || _state == PetState.Thrown
                || _state == PetState.Teasing;
        }

        /// <summary>
        /// 把当前工作档落到状态机；没有工作就是回到空闲。
        /// 调用方负责判断「现在是不是被临时状态盖住」，这里只负责落状态——
        /// 片段播完 / 松手时状态仍是 Waking / Reacting / Dragging，必须能在这里退出。
        /// </summary>
        private void ApplyWork()
        {
            switch (_work)
            {
                case PetWorkState.Thinking:
                    SetState(PetState.Thinking);
                    return;
                case PetWorkState.Working:
                    SetState(PetState.Working);
                    return;
                case PetWorkState.Done:
                    SetState(PetState.Finished);
                    return;
                case PetWorkState.Error:
                    SetState(PetState.Failed);
                    return;
                default:
                    SetState(PetState.Idle);
                    return;
            }
        }

        private static string SlotFor(PetWorkState work)
        {
            switch (work)
            {
                case PetWorkState.Thinking:
                    return PetSlots.Think;
                case PetWorkState.Working:
                    return PetSlots.Work;
                case PetWorkState.Done:
                    return PetSlots.Done;
                case PetWorkState.Error:
                    return PetSlots.Error;
                default:
                    return PetSlots.Idle;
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

            // 逗猫模式里所有点击都归逗猫棒窗口（右键 / 双击退出），不再叠加点击反应。
            if (_state == PetState.Teasing)
            {
                return;
            }

            if (_state == PetState.Sleeping)
            {
                SetState(_hasSlot(PetSlots.Wake) ? PetState.Waking : PetState.Idle);
                return;
            }

            if (_state == PetState.Waking || _state == PetState.Reacting)
            {
                return;
            }

            // 完成 / 出错是一次性反馈：被点一下或拖走就当作已经看过，别再补播一遍。
            if (_work == PetWorkState.Done || _work == PetWorkState.Error)
            {
                _work = PetWorkState.None;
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

        /// <summary>开始拖拽：暂停一切自主行为，拖完回到工作档或空闲并重新计时。</summary>
        public void BeginDrag(DateTime nowUtc)
        {
            _lastActivityUtc = nowUtc;
            if (_state == PetState.Dragging || _state == PetState.Teasing)
            {
                return;
            }

            if (_work == PetWorkState.Done || _work == PetWorkState.Error)
            {
                _work = PetWorkState.None;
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

            ApplyWork();
        }

        /// <summary>
        /// 松手后按速度判定为「抛出」：从拖拽态切到飞行态，飞行期间只播待机片段，
        /// 不再保持抓取姿势。着陆后由 <see cref="EndThrow"/> 回到工作档或空闲。
        /// </summary>
        public void BeginThrow(DateTime nowUtc)
        {
            _lastActivityUtc = nowUtc;
            if (_state != PetState.Dragging)
            {
                return;
            }

            SetState(PetState.Thrown);
        }

        /// <summary>抛掷停稳（或飞行被抓住 / 点一下 / 隐藏打断）：退出飞行态，恢复工作档。</summary>
        public void EndThrow(DateTime nowUtc)
        {
            if (_state != PetState.Thrown)
            {
                return;
            }

            _lastActivityUtc = nowUtc;
            ApplyWork();
        }

        /// <summary>
        /// 进入逗猫模式：无论睡着还是正在播完成 / 出错反馈，都直接切到逗猫；
        /// 工作档位保留在 <see cref="WorkState"/> 里，退出时再落回对应状态。
        /// </summary>
        public void BeginTease(DateTime nowUtc)
        {
            _lastActivityUtc = nowUtc;

            // 完成 / 出错是一次性反馈，逗猫比它更「当下」，看过就算了。
            if (_work == PetWorkState.Done || _work == PetWorkState.Error)
            {
                _work = PetWorkState.None;
            }

            SetState(PetState.Teasing);
        }

        /// <summary>退出逗猫模式：回到空闲，或者补上逗猫期间智能体已经进入的工作档位。</summary>
        public void EndTease(DateTime nowUtc)
        {
            if (_state != PetState.Teasing)
            {
                return;
            }

            _lastActivityUtc = nowUtc;
            ApplyWork();
        }

        /// <summary>一次性片段播完（wake / react / done / error）。宿主在帧走到最后时调用。</summary>
        public void NotifyClipCompleted(DateTime nowUtc)
        {
            // 逗猫模式下的跑 / 扑抓是循环片段；真拿到一次性素材也不该由它结束模式。
            if (_state == PetState.Teasing)
            {
                return;
            }

            if (_state == PetState.Waking || _state == PetState.Reacting)
            {
                // 醒 / 反应播完：有正在跑的一轮就回到对应工作档，否则回空闲。
                ApplyWork();
                return;
            }

            if (_state == PetState.Finished || _state == PetState.Failed)
            {
                _work = PetWorkState.None;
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
