using MiaoWu.Core.Notifications;
using Xunit;

namespace MiaoWu.Tests.Notifications
{
    public sealed class SystemNotificationPolicyTests
    {
        /// <summary>
        /// 只有「窗口在前台 + 当前会话正摆在眼前」这一种组合不弹：弹窗或回答已经在眼前。
        /// 窗口在后台 / 最小化 / 收进托盘，提醒的是别的会话，或者当前会话被设置浮层挡住，
        /// 都要走系统通知。
        /// </summary>
        [Theory]
        [InlineData(true, true, false)]
        [InlineData(true, false, true)]
        [InlineData(false, true, true)]
        [InlineData(false, false, true)]
        public void RaisesOnlyWhenTheNoticeIsNotAlreadyOnScreen(
            bool windowInForeground,
            bool activeSessionOnScreen,
            bool expected)
        {
            Assert.Equal(
                expected,
                SystemNotificationPolicy.ShouldRaiseSystemNotice(windowInForeground, activeSessionOnScreen));
        }
    }
}
