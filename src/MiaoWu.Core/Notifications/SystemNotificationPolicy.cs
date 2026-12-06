namespace MiaoWu.Core.Notifications
{
    /// <summary>
    /// 系统通知的触发边界。只有用户此刻看不到的内容才值得打扰：
    /// 窗口在前台、提醒的又是当前会话时，界面上已经有弹窗或回答，不再叠一条系统通知；
    /// 其余组合（窗口在后台 / 最小化 / 收进托盘，或者提醒的是别的会话）都要发。
    /// </summary>
    public static class SystemNotificationPolicy
    {
        /// <param name="windowInForeground">主窗口是否可见、未最小化且处于激活状态。</param>
        /// <param name="activeSessionOnScreen">
        /// 要提醒的会话是否正摆在用户眼前：是当前会话，并且没有被设置浮层 / 确认卡片挡住。
        /// </param>
        public static bool ShouldRaiseSystemNotice(bool windowInForeground, bool activeSessionOnScreen)
        {
            return !(windowInForeground && activeSessionOnScreen);
        }
    }
}
