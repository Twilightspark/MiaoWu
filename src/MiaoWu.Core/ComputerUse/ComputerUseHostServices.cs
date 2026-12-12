using System;
using System.Threading;
using System.Threading.Tasks;

namespace MiaoWu.Core.ComputerUse
{
    /// <summary>
    /// 会话级确认：用户第一次让某个会话操作桌面时弹一次确认卡（独立于工具审批）。
    /// 允许后本次会话内的观察与动作不再逐次询问；没有 UI 订阅者时按“无确认要求”处理，
    /// 便于测试与无头宿主。
    /// </summary>
    public interface IComputerUseAuthorization
    {
        /// <summary>这次工具调用是否已经拿到本会话的确认；没有时挂起并触发 <see cref="IComputerUseControl.ConsentChanged"/>。</summary>
        Task<bool> EnsureConsentAsync(string sessionId, CancellationToken cancellationToken);

        bool IsConsentGranted(string sessionId);

        bool HasPendingConsent(string sessionId);

        /// <summary>UI 答复确认卡：允许 / 拒绝（拒绝只对本次调用生效，下次会重新询问）。</summary>
        void ResolveConsent(string sessionId, bool allow);

        /// <summary>会话结束：取消挂起确认并清掉该会话的确认。</summary>
        void ClearSessionConsent(string sessionId);
    }

    /// <summary>
    /// 电脑操作的状态面：操作胶囊、用户接管暂停 / 继续、虚拟光标与全局停止都读这里。
    /// 由宿主服务实现，工具只依赖 <see cref="IComputerUseService"/>。
    /// </summary>
    public interface IComputerUseControl
    {
        /// <summary>当前活动状态快照；没有操作时为 <c>null</c>。</summary>
        ComputerUseActivity Activity { get; }

        /// <summary>活动状态变化（开始操作、动作完成、暂停、继续、停止）。</summary>
        event EventHandler<ComputerUseActivityEventArgs> ActivityChanged;

        /// <summary>会话确认卡请求 / 答复。</summary>
        event EventHandler<ComputerUseConsentEventArgs> ConsentChanged;

        /// <summary>用户接管：暂停后续动作，并要求恢复后重新观察。</summary>
        Task PauseAsync(string reason, CancellationToken cancellationToken);

        /// <summary>用户点「继续」：清除暂停并要求模型重新 computer_state。</summary>
        Task ResumeAsync(string sessionId, CancellationToken cancellationToken);

        /// <summary>全局停止（快捷键 / 托盘 / 胶囊）：结束 helper、隐藏光标、清空快照。</summary>
        Task StopAsync(CancellationToken cancellationToken);
    }

    /// <summary>电脑操作的活动状态快照；UI 只读。</summary>
    public sealed class ComputerUseActivity
    {
        /// <summary>是否正在进行电脑操作（观察 / 动作 / 启动应用期间为 true）。</summary>
        public bool IsActive { get; set; }

        public string SessionId { get; set; }

        /// <summary>正在操作的应用（进程名），例如 <c>notepad.exe</c>。</summary>
        public string AppName { get; set; }

        public string WindowTitle { get; set; }

        /// <summary>本次动作是否走前台（SendInput）。</summary>
        public bool IsForeground { get; set; }

        public bool IsPaused { get; set; }

        public string PausedReason { get; set; }

        /// <summary>最近一次动作的屏幕坐标（物理像素）；没有坐标动作时为空。</summary>
        public int? CursorX { get; set; }

        public int? CursorY { get; set; }

        /// <summary>虚拟光标当前是否应该显示。</summary>
        public bool CursorVisible { get; set; }

        /// <summary>正在截图观察；虚拟光标必须暂时隐藏，避免被截进画面。</summary>
        public bool CaptureInProgress { get; set; }

        public DateTimeOffset LastActionAt { get; set; }

        public ComputerUseActivity Clone()
        {
            return new ComputerUseActivity
            {
                IsActive = IsActive,
                SessionId = SessionId,
                AppName = AppName,
                WindowTitle = WindowTitle,
                IsForeground = IsForeground,
                IsPaused = IsPaused,
                PausedReason = PausedReason,
                CursorX = CursorX,
                CursorY = CursorY,
                CursorVisible = CursorVisible,
                CaptureInProgress = CaptureInProgress,
                LastActionAt = LastActionAt
            };
        }
    }

    public sealed class ComputerUseActivityEventArgs : EventArgs
    {
        public ComputerUseActivityEventArgs(ComputerUseActivity activity)
        {
            Activity = activity;
        }

        public ComputerUseActivity Activity { get; }
    }

    public enum ComputerUseConsentChangeKind
    {
        Requested = 0,
        Resolved = 1
    }

    public sealed class ComputerUseConsentEventArgs : EventArgs
    {
        public ComputerUseConsentEventArgs(
            ComputerUseConsentChangeKind kind,
            string sessionId,
            bool allowed)
        {
            Kind = kind;
            SessionId = sessionId ?? string.Empty;
            Allowed = allowed;
        }

        public ComputerUseConsentChangeKind Kind { get; }

        public string SessionId { get; }

        /// <summary>仅 <see cref="ComputerUseConsentChangeKind.Resolved"/> 有意义。</summary>
        public bool Allowed { get; }
    }
}
