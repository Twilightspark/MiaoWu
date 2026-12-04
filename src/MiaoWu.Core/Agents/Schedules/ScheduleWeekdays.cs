using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Agents.Schedules
{
    /// <summary>定时任务里「星期集合」的共用判断。</summary>
    /// <remarks>
    /// 规则草稿与编辑表单原先各写一份 <c>ContainsDay</c> / <c>Contains</c>，
    /// 都做「null 当没有、线性查找」。放在这里让两边共用，避免一边改了判定另一边没跟。
    /// </remarks>
    public static class ScheduleWeekdays
    {
        /// <summary>判断某一星期是否在集合里；<paramref name="days"/> 为 <c>null</c> 时返回 false。</summary>
        public static bool Contains(IList<DayOfWeek> days, DayOfWeek day)
        {
            if (days == null)
            {
                return false;
            }

            for (int i = 0; i < days.Count; i++)
            {
                if (days[i] == day)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
