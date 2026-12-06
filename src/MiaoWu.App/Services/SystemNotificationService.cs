using System;
using System.Windows.Forms;
using MiaoWu.Core.Notifications;

namespace MiaoWu.App.Services
{
    /// <summary>系统通知的语气：决定托盘气泡的图标与停留时长。</summary>
    public enum SystemNotificationKind
    {
        /// <summary>普通提示（回答完成等）。</summary>
        Info = 0,

        /// <summary>需要用户处理（审批 / 提问）或运行失败，用警告图标。</summary>
        Attention = 1
    }

    /// <summary>
    /// 系统通知能力。回答完成、运行失败这类提示不再占应用内的输入区，交给操作系统去提醒；
    /// 审批与提问仍走覆盖输入卡的弹窗（必须显式处理），但窗口不在前台时也补一条系统通知。
    /// 什么时候该发由调用方按 <see cref="SystemNotificationPolicy"/> 决定。
    /// </summary>
    public interface ISystemNotificationService
    {
        /// <summary>当前进程能否发系统通知（需要托盘图标；低完整性进程为 false）。</summary>
        bool IsAvailable { get; }

        /// <summary>主窗口是否在前台；最小化、收进托盘或被别的窗口盖住时为 false。</summary>
        bool IsWindowInForeground { get; }

        /// <summary>
        /// 发一条系统通知；<paramref name="activated"/> 是用户点击气泡时的动作（可为 null）。
        /// 返回值表示是否真的发出；托盘不可用时为 false，调用方不必再兜底。
        /// </summary>
        bool Notify(string title, string text, SystemNotificationKind kind, Action activated);
    }

    /// <summary>
    /// 托盘气泡实现（<c>Shell_NotifyIcon</c> 的 <c>NIF_INFO</c>）：Win7 起可用，
    /// 不引入运行时依赖。低完整性进程没有托盘图标，静默降级为不发。
    /// </summary>
    public sealed class SystemNotificationService : ISystemNotificationService
    {
        private readonly Func<bool> _isAppInForeground;
        private TrayService _tray;

        /// <param name="isAppInForeground">
        /// 主窗口是否在前台；只用于给调用方判断要不要发，不再在这里偷偷压掉通知——
        /// “别的会话在前台时也要提醒”与“当前会话在前台时不提醒”是两条不同的规则。
        /// </param>
        public SystemNotificationService(Func<bool> isAppInForeground = null)
        {
            _isAppInForeground = isAppInForeground;
        }

        public bool IsAvailable
        {
            get { return _tray != null && _tray.IsAvailable; }
        }

        public bool IsWindowInForeground
        {
            get { return _isAppInForeground != null && _isAppInForeground(); }
        }

        /// <summary>托盘创建后接上；托盘不可用时保持为 null，通知静默丢弃。</summary>
        public void Attach(TrayService tray)
        {
            _tray = tray;
        }

        public bool Notify(string title, string text, SystemNotificationKind kind, Action activated)
        {
            if (!IsAvailable)
            {
                return false;
            }

            bool attention = kind == SystemNotificationKind.Attention;
            _tray.ShowBalloon(
                title,
                text,
                attention ? ToolTipIcon.Warning : ToolTipIcon.Info,
                attention ? 5000 : 3000,
                activated);
            return true;
        }
    }
}
