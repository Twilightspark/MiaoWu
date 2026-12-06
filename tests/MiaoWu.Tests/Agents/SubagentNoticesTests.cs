using System;
using System.Text;
using MiaoWu.Core.Agents.Subagents;
using Xunit;

namespace MiaoWu.Tests.Agents
{
    /// <summary>
    /// 完成通知文案（docs/07 §6.5）：首行逐字、收尾消息 / 省略 / 无消息三种正文、
    /// 摘要一行化、诊断只放末尾并按字节截断。
    /// </summary>
    public sealed class SubagentNoticesTests
    {
        private const string OutputBodyPrefix = "它的收尾消息：";
        private const string NoOutputBody = "它没有留下收尾消息。";
        private const string MessagedParentBody = "它在结束前刚给你发过消息，因此省略它的收尾消息。";
        private const string DiagnosticPrefix = "诊断：";

        [Theory]
        [InlineData(SubagentStopReason.Completed, "后台子智能体 reviewer 已完成，除非你再给它发消息，它不会继续做事。")]
        [InlineData(SubagentStopReason.Aborted, "后台子智能体 reviewer 在完成前被停止。")]
        [InlineData(SubagentStopReason.MaxTokens, "后台子智能体 reviewer 在完成前用尽了输出空间。")]
        [InlineData(SubagentStopReason.Refusal, "后台子智能体 reviewer 拒绝了这个任务。")]
        [InlineData(SubagentStopReason.Error, "后台子智能体 reviewer 在完成前失败。")]
        public void ChineseHeadLineIsVerbatim(SubagentStopReason reason, string expected)
        {
            SubagentNotice notice = SubagentNotices.Build("reviewer", reason, null, false, null, "zh");

            Assert.Equal(expected, FirstLine(notice.Text));
            Assert.Equal(expected, notice.SourceSummary);
        }

        [Theory]
        [InlineData(SubagentStopReason.Completed, "Background subagent reviewer finished and will do no further work unless you send it more.")]
        [InlineData(SubagentStopReason.Aborted, "Background subagent reviewer was stopped before it finished.")]
        [InlineData(SubagentStopReason.MaxTokens, "Background subagent reviewer ran out of room before it finished.")]
        [InlineData(SubagentStopReason.Error, "Background subagent reviewer failed before it finished.")]
        public void EnglishHeadLineIsVerbatim(SubagentStopReason reason, string expected)
        {
            SubagentNotice notice = SubagentNotices.Build("reviewer", reason, null, false, null, "en");

            Assert.Equal(expected, FirstLine(notice.Text));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("zh")]
        [InlineData("ZH")]
        [InlineData("fr")]
        public void UnknownOrMissingLocaleFallsBackToChinese(string locale)
        {
            SubagentNotice notice = SubagentNotices.Build(
                "reviewer",
                SubagentStopReason.Completed,
                null,
                false,
                null,
                locale);

            Assert.Equal(
                "后台子智能体 reviewer 已完成，除非你再给它发消息，它不会继续做事。",
                FirstLine(notice.Text));
        }

        [Theory]
        [InlineData("EN")]
        [InlineData(" en ")]
        public void EnglishLocaleIsCaseInsensitive(string locale)
        {
            SubagentNotice notice = SubagentNotices.Build(
                "reviewer",
                SubagentStopReason.Aborted,
                null,
                false,
                null,
                locale);

            Assert.Equal(
                "Background subagent reviewer was stopped before it finished.",
                FirstLine(notice.Text));
        }

        [Fact]
        public void OutputIsAppendedUnderClosingMessageLabel()
        {
            SubagentNotice notice = SubagentNotices.Build(
                "reviewer",
                SubagentStopReason.Completed,
                "  三处问题：空指针、泄漏、死代码。  ",
                false,
                null,
                "zh");

            string head = "后台子智能体 reviewer 已完成，除非你再给它发消息，它不会继续做事。";
            Assert.Equal(
                head + "\n\n" + OutputBodyPrefix + "\n\n三处问题：空指针、泄漏、死代码。",
                notice.Text);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   \r\n\t ")]
        public void MissingOutputSaysThereIsNoClosingMessage(string output)
        {
            SubagentNotice notice = SubagentNotices.Build(
                "reviewer",
                SubagentStopReason.Completed,
                output,
                false,
                null,
                "zh");

            Assert.True(
                notice.Text.EndsWith("\n\n" + NoOutputBody, StringComparison.Ordinal),
                "无输出时应以「" + NoOutputBody + "」结尾，实际：" + notice.Text);
            Assert.DoesNotContain(OutputBodyPrefix, notice.Text);
        }

        [Fact]
        public void MessagedParentOmitsClosingMessageEvenWhenOutputExists()
        {
            SubagentNotice notice = SubagentNotices.Build(
                "reviewer",
                SubagentStopReason.Completed,
                "这条收尾消息不该出现",
                true,
                null,
                "zh");

            Assert.True(
                notice.Text.EndsWith("\n\n" + MessagedParentBody, StringComparison.Ordinal),
                "刚发过消息时应省略收尾消息，实际：" + notice.Text);
            Assert.DoesNotContain("这条收尾消息不该出现", notice.Text);
            Assert.DoesNotContain(OutputBodyPrefix, notice.Text);
        }

        [Fact]
        public void EnglishBodyFollowsTheSameThreeShapes()
        {
            SubagentNotice withOutput = SubagentNotices.Build(
                "reviewer", SubagentStopReason.Completed, "done", false, null, "en");
            SubagentNotice withoutOutput = SubagentNotices.Build(
                "reviewer", SubagentStopReason.Completed, null, false, null, "en");
            SubagentNotice messaged = SubagentNotices.Build(
                "reviewer", SubagentStopReason.Completed, "done", true, null, "en");

            Assert.Contains("Its closing message:", withOutput.Text);
            Assert.Contains("done", withOutput.Text);
            Assert.Contains("It left no closing message.", withoutOutput.Text);
            Assert.Contains(
                "It sent you a message just before finishing, so its closing message is omitted.",
                messaged.Text);
        }

        [Fact]
        public void SourceSummaryIsTheHeadLineWhenShort()
        {
            SubagentNotice notice = SubagentNotices.Build(
                "reviewer",
                SubagentStopReason.Aborted,
                "输出",
                false,
                "诊断",
                "zh");

            Assert.Equal("后台子智能体 reviewer 在完成前被停止。", notice.SourceSummary);
            Assert.True(
                notice.Text.StartsWith(notice.SourceSummary, StringComparison.Ordinal),
                "摘要必须是正文首行。");
        }

        [Fact]
        public void SourceSummaryIsTruncatedForLongNames()
        {
            string name = new string('a', 100);
            SubagentNotice notice = SubagentNotices.Build(
                name,
                SubagentStopReason.Completed,
                null,
                false,
                null,
                "zh");

            string head = FirstLine(notice.Text);
            Assert.True(
                notice.SourceSummary.EndsWith("…", StringComparison.Ordinal),
                "超长摘要应以省略号结尾，实际：" + notice.SourceSummary);
            // 截到 119 再补省略号，最终长度正好是 120（docs/07 §6.5 的「≤ 120 字符」）。
            Assert.Equal(
                head.Substring(0, SubagentNotices.MaxSummaryLength - 1) + "…",
                notice.SourceSummary);
            Assert.Equal(SubagentNotices.MaxSummaryLength, notice.SourceSummary.Length);
            Assert.True(head.Length > SubagentNotices.MaxSummaryLength, "这个用例需要超过 120 字符的首行。");
        }

        [Fact]
        public void SourceSummaryCollapsesNewLines()
        {
            string summary = SubagentNotices.BuildSummary("  第一行\n第二行  ");

            Assert.Equal("第一行 第二行", summary);
        }

        [Fact]
        public void DiagnosticOnlyAppearsAtTheEnd()
        {
            SubagentNotice notice = SubagentNotices.Build(
                "reviewer",
                SubagentStopReason.Error,
                "部分输出",
                false,
                "连接中断：socket closed",
                "zh");

            int closing = notice.Text.IndexOf(OutputBodyPrefix, StringComparison.Ordinal);
            int diagnostic = notice.Text.IndexOf(DiagnosticPrefix, StringComparison.Ordinal);

            Assert.True(closing >= 0, "应先有收尾消息段。");
            Assert.True(diagnostic > closing, "诊断必须排在收尾消息之后。");
            Assert.True(
                notice.Text.EndsWith("\n\n" + DiagnosticPrefix + "连接中断：socket closed", StringComparison.Ordinal),
                "诊断必须是正文最后一段，实际：" + notice.Text);
        }

        [Fact]
        public void DiagnosticControlCharactersAreReplaced()
        {
            SubagentNotice notice = SubagentNotices.Build(
                "reviewer",
                SubagentStopReason.Error,
                null,
                false,
                "第一行\u0001第二行\u0007尾巴",
                "zh");

            Assert.DoesNotContain("\u0001", notice.Text);
            Assert.DoesNotContain("\u0007", notice.Text);
            Assert.Contains("第一行 第二行 尾巴", notice.Text);
        }

        [Fact]
        public void DiagnosticIsTruncatedToByteBudget()
        {
            string diagnostic = new string('错', 2000);

            SubagentNotice notice = SubagentNotices.Build(
                "reviewer",
                SubagentStopReason.Error,
                null,
                false,
                diagnostic,
                "zh");

            int index = notice.Text.IndexOf(DiagnosticPrefix, StringComparison.Ordinal);
            Assert.True(index >= 0, "诊断段应该存在。");

            string diagnosticText = notice.Text.Substring(index + DiagnosticPrefix.Length);
            int bytes = new UTF8Encoding(false).GetByteCount(diagnosticText);

            Assert.True(
                bytes <= SubagentNotices.MaxDiagnosticBytes,
                "诊断必须按字节截断到 " + SubagentNotices.MaxDiagnosticBytes + " 以内，实际 " + bytes + " 字节。");
            Assert.True(
                diagnosticText.EndsWith("…", StringComparison.Ordinal),
                "截断后的诊断应以省略号结尾。");
            Assert.True(
                diagnostic.StartsWith(diagnosticText.Substring(0, diagnosticText.Length - 1), StringComparison.Ordinal),
                "截断只能砍掉尾部，不能改写正文。");
        }

        [Fact]
        public void MissingNameFallsBackToGenericAgent()
        {
            SubagentNotice notice = SubagentNotices.Build(
                null,
                SubagentStopReason.Completed,
                null,
                false,
                null,
                "zh");

            Assert.Equal(
                "后台子智能体 agent 已完成，除非你再给它发消息，它不会继续做事。",
                FirstLine(notice.Text));
        }

        [Theory]
        [InlineData(true, false, false, false, SubagentStopReason.Completed)]
        [InlineData(false, false, false, true, SubagentStopReason.MaxTokens)]
        [InlineData(false, false, true, false, SubagentStopReason.Error)]
        [InlineData(false, true, false, false, SubagentStopReason.Aborted)]
        [InlineData(true, true, true, true, SubagentStopReason.Aborted)]
        public void FromRunOutcomeMapsRunSignalsToStopReason(
            bool completed,
            bool cancelled,
            bool failed,
            bool hitOutputLimit,
            SubagentStopReason expected)
        {
            Assert.Equal(
                expected,
                SubagentNotices.FromRunOutcome(completed, cancelled, failed, hitOutputLimit));
        }

        [Theory]
        [InlineData(0, "0秒")]
        [InlineData(12, "12秒")]
        [InlineData(59, "59秒")]
        [InlineData(65, "1分5秒")]
        [InlineData(3599, "59分59秒")]
        [InlineData(3723, "1小时2分3秒")]
        public void FormatDurationUsesChineseUnits(int seconds, string expected)
        {
            Assert.Equal(expected, SubagentNotices.FormatDuration(TimeSpan.FromSeconds(seconds)));
        }

        [Fact]
        public void FormatDurationTreatsNonPositiveAsZero()
        {
            Assert.Equal("0秒", SubagentNotices.FormatDuration(TimeSpan.Zero));
            Assert.Equal("0秒", SubagentNotices.FormatDuration(TimeSpan.FromSeconds(-5)));
        }

        private static string FirstLine(string text)
        {
            int index = text.IndexOf('\n');
            return index < 0 ? text : text.Substring(0, index);
        }
    }
}
