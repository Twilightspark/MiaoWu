using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Knowledge
{
    /// <summary>内置写作模板。首次使用时由宿主复制成 <c>type: template</c> 的知识页。</summary>
    public static class KnowledgeTemplates
    {
        public const string WeeklyReportId = "kn_template_weekly-report";
        public const string MonthlyReportId = "kn_template_monthly-report";
        public const string MeetingNotesId = "kn_template_meeting-notes";
        public const string RetrospectiveId = "kn_template_retrospective";

        public static IReadOnlyList<KnowledgePage> CreateAll()
        {
            return new[]
            {
                WeeklyReport(),
                MonthlyReport(),
                MeetingNotes(),
                Retrospective()
            };
        }

        private static KnowledgePage Base(string id, string title, string summary, IReadOnlyList<string> variables)
        {
            DateTimeOffset now = DateTimeOffset.Now;
            return new KnowledgePage
            {
                Id = id,
                Type = KnowledgePageType.Template,
                Title = title,
                Summary = summary,
                Status = KnowledgePageStatus.Stable,
                Confidence = KnowledgeConfidence.None,
                Review = KnowledgeReviewState.Approved,
                Created = now,
                Updated = now,
                Output = "markdown",
                Variables = new List<string>(variables),
                Tags = new List<string> { "写作模板" },
                Sources = new List<string>()
            };
        }

        private static KnowledgePage WeeklyReport()
        {
            KnowledgePage page = Base(
                WeeklyReportId,
                "周报",
                "一周工作、进展、风险与下周计划。",
                new[] { "period_start", "period_end", "audience" });
            page.Tags.Add("周报");
            page.Body =
@"## 适用场景
个人 / 团队周报；默认读者是直属上级。

## 变量
- period_start：周期开始日期
- period_end：周期结束日期
- audience：读者（默认直属上级）

## 写作要求
- 先结论后细节；每项写清「做了什么、结果、影响」。
- 风险写「影响 + 需要谁支持」。
- 下周计划不超过 5 项。

## 结构
# {{period_start}} 至 {{period_end}} 周报

## 本周概览
{{summary}}

## 完成事项
- …

## 进行中
- …

## 风险与需要支持
- …

## 下周计划
1. …

## 示例
# 2026-11-24 至 2026-11-30 周报

## 本周概览
完成知识库工具链第一版，导入与检索链路可用。

## 完成事项
- 个人知识工具族落地，支持检索、导入与编译。
";
            return page;
        }

        private static KnowledgePage MonthlyReport()
        {
            KnowledgePage page = Base(
                MonthlyReportId,
                "月报",
                "一个月的目标、成果、数据与下月重点。",
                new[] { "period", "audience" });
            page.Tags.Add("月报");
            page.Body =
@"## 适用场景
月度复盘、向上汇报；默认读者是直属上级或团队。

## 变量
- period：月份（例如 2026-11）
- audience：读者

## 写作要求
- 用数据说明结果；没有数据时写清判断依据。
- 亮点不超过 3 项，问题不超过 3 项。

## 结构
# {{period}} 月报

## 本月目标
- …

## 关键结果
- …

## 数据与证据
- …

## 问题与风险
- …

## 下月重点
1. …
";
            return page;
        }

        private static KnowledgePage MeetingNotes()
        {
            KnowledgePage page = Base(
                MeetingNotesId,
                "会议纪要",
                "议题、结论、待办与责任人。",
                new[] { "meeting_title", "meeting_date", "attendees" });
            page.Tags.Add("会议纪要");
            page.Body =
@"## 适用场景
项目会、评审会、周会；需要留下决定与待办。

## 变量
- meeting_title：会议名称
- meeting_date：会议时间
- attendees：参会人

## 写作要求
- 只写结论与决定，不复述讨论过程。
- 待办必须有责任人与截止时间。

## 结构
# {{meeting_title}}（{{meeting_date}}）

参会：{{attendees}}

## 议题
- …

## 结论
- …

## 待办
| 事项 | 责任人 | 截止 |
|---|---|---|
| … | … | … |
";
            return page;
        }

        private static KnowledgePage Retrospective()
        {
            KnowledgePage page = Base(
                RetrospectiveId,
                "复盘",
                "做对了什么、哪里不对、下次怎么改。",
                new[] { "topic", "period" });
            page.Tags.Add("复盘");
            page.Body =
@"## 适用场景
项目结束、事故复盘、阶段回顾。

## 变量
- topic：复盘对象
- period：时间范围

## 写作要求
- 区分「事实」与「推断」。
- 改进项必须可执行、有负责人。

## 结构
# {{topic}} 复盘（{{period}}）

## 事实
- …

## 做对了什么
- …

## 哪里不对
- …

## 改进项
| 改进 | 负责人 | 期限 |
|---|---|---|
| … | … | … |
";
            return page;
        }
    }
}
