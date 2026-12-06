using System;
using System.Globalization;
using System.Text;
using MiaoWu.Core.Settings;

namespace MiaoWu.Core.Agents.Subagents
{
    /// <summary>一条完成通知的正文与摘要。</summary>
    public sealed class SubagentNotice
    {
        /// <summary>模型可见全文：首行 + 空行 + 收尾消息 / 说明 + 可选诊断。</summary>
        public string Text { get; set; }

        /// <summary>首行（≤120 字符），界面用它画一行通知。</summary>
        public string SourceSummary { get; set; }
    }

    /// <summary>
    /// 子级结算时投递给父级的通知文案（中文 / 英文两套）。
    /// 通知是 <b>user 角色</b>消息（模型必须看到），但来源标记为
    /// <c>subagent-settled</c>，界面因此画成左对齐通知行而不是用户气泡。
    /// </summary>
    public static class SubagentNotices
    {
        /// <summary>诊断段落上限；超出只保留前 4096 字节。</summary>
        public const int MaxDiagnosticBytes = 4096;

        public const int MaxSummaryLength = 120;

        /// <summary>收尾消息过多时截断到 20000 字符，避免一条通知撑爆父级上下文。</summary>
        public const int MaxOutputChars = 20000;

        /// <summary>按语言与结算原因生成通知；<paramref name="locale"/> 取 <c>zh</c> / <c>en</c>。</summary>
        public static SubagentNotice Build(
            string name,
            SubagentStopReason reason,
            string outputText,
            bool messagedParent,
            string diagnostic,
            string locale)
        {
            bool english = string.Equals(
                SubagentSettings.NormalizeLocale(locale),
                SubagentSettings.LocaleEnglish,
                StringComparison.Ordinal);

            string display = string.IsNullOrWhiteSpace(name) ? "agent" : name.Trim();
            string head = english
                ? BuildEnglishHead(display, reason)
                : BuildChineseHead(display, reason);

            var body = new StringBuilder();
            body.Append(head);

            string output = TrimOutput(outputText);
            if (messagedParent)
            {
                body.Append("\n\n");
                body.Append(english
                    ? "It sent you a message just before finishing, so its closing message is omitted."
                    : "它在结束前刚给你发过消息，因此省略它的收尾消息。");
            }
            else if (output.Length > 0)
            {
                body.Append("\n\n");
                body.Append(english ? "Its closing message:" : "它的收尾消息：");
                body.Append("\n\n");
                body.Append(output);
            }
            else
            {
                body.Append("\n\n");
                body.Append(english
                    ? "It left no closing message."
                    : "它没有留下收尾消息。");
            }

            string safeDiagnostic = TrimDiagnostic(diagnostic);
            if (safeDiagnostic.Length > 0)
            {
                body.Append("\n\n");
                body.Append(english ? "Diagnostic: " : "诊断：");
                body.Append(safeDiagnostic);
            }

            return new SubagentNotice
            {
                Text = body.ToString(),
                SourceSummary = BuildSummary(head)
            };
        }

        /// <summary>首行的一句话摘要（界面折叠行）；超长截断。</summary>
        public static string BuildSummary(string headLine)
        {
            string value = (headLine ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (value.Length <= MaxSummaryLength)
            {
                return value;
            }

            int cut = MaxSummaryLength - 1;
            if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
            {
                cut--;
            }

            return value.Substring(0, cut) + "…";
        }

        private static string BuildChineseHead(string name, SubagentStopReason reason)
        {
            switch (reason)
            {
                case SubagentStopReason.Aborted:
                    return "后台子智能体 " + name + " 在完成前被停止。";
                case SubagentStopReason.MaxTokens:
                    return "后台子智能体 " + name + " 在完成前用尽了输出空间。";
                case SubagentStopReason.Refusal:
                    return "后台子智能体 " + name + " 拒绝了这个任务。";
                case SubagentStopReason.Error:
                    return "后台子智能体 " + name + " 在完成前失败。";
                default:
                    return "后台子智能体 " + name + " 已完成，除非你再给它发消息，它不会继续做事。";
            }
        }

        private static string BuildEnglishHead(string name, SubagentStopReason reason)
        {
            switch (reason)
            {
                case SubagentStopReason.Aborted:
                    return "Background subagent " + name + " was stopped before it finished.";
                case SubagentStopReason.MaxTokens:
                    return "Background subagent " + name + " ran out of room before it finished.";
                case SubagentStopReason.Refusal:
                    return "Background subagent " + name + " declined the task.";
                case SubagentStopReason.Error:
                    return "Background subagent " + name + " failed before it finished.";
                default:
                    return "Background subagent " + name
                        + " finished and will do no further work unless you send it more.";
            }
        }

        private static string TrimOutput(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
            {
                return string.Empty;
            }

            string value = output.Trim();
            if (value.Length <= MaxOutputChars)
            {
                return value;
            }

            int cut = MaxOutputChars;
            if (char.IsHighSurrogate(value[cut - 1]))
            {
                cut--;
            }

            return value.Substring(0, cut) + "\n…（已截断）";
        }

        /// <summary>诊断只保留脱敏短句：单行、去控制字符、按字节上限截断。</summary>
        private static string TrimDiagnostic(string diagnostic)
        {
            if (string.IsNullOrWhiteSpace(diagnostic))
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            foreach (char c in diagnostic.Trim())
            {
                builder.Append(char.IsControl(c) && c != '\n' && c != '\t' ? ' ' : c);
            }

            string value = builder.ToString().Trim();
            if (value.Length == 0)
            {
                return string.Empty;
            }

            Encoding utf8 = new UTF8Encoding(false);
            if (utf8.GetByteCount(value) <= MaxDiagnosticBytes)
            {
                return value;
            }

            int length = value.Length;
            while (length > 0 && utf8.GetByteCount(value.Substring(0, length)) > MaxDiagnosticBytes - 3)
            {
                length--;
            }

            return value.Substring(0, length) + "…";
        }

        /// <summary>成功 / 停止 / 上限 / 失败 → 结算原因。供协调器统一判定。</summary>
        public static SubagentStopReason FromRunOutcome(
            bool completed,
            bool cancelled,
            bool failed,
            bool hitOutputLimit)
        {
            if (cancelled)
            {
                return SubagentStopReason.Aborted;
            }

            if (failed)
            {
                return SubagentStopReason.Error;
            }

            if (hitOutputLimit)
            {
                return SubagentStopReason.MaxTokens;
            }

            return completed ? SubagentStopReason.Completed : SubagentStopReason.Error;
        }

        /// <summary>诊断里的时间段写法（界面与通知共用，避免各写一套）。</summary>
        public static string FormatDuration(TimeSpan duration)
        {
            if (duration <= TimeSpan.Zero)
            {
                return "0秒";
            }

            int total = (int)Math.Round(duration.TotalSeconds);
            if (total < 60)
            {
                return total.ToString(CultureInfo.InvariantCulture) + "秒";
            }

            if (total < 3600)
            {
                return (total / 60).ToString(CultureInfo.InvariantCulture)
                    + "分"
                    + (total % 60).ToString(CultureInfo.InvariantCulture)
                    + "秒";
            }

            return (total / 3600).ToString(CultureInfo.InvariantCulture)
                + "小时"
                + ((total % 3600) / 60).ToString(CultureInfo.InvariantCulture)
                + "分"
                + (total % 60).ToString(CultureInfo.InvariantCulture)
                + "秒";
        }
    }
}
