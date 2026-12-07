using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Knowledge;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Tools;

namespace MiaoWu.Infrastructure.Knowledge
{
    /// <summary>
    /// 知识工具共用的文案、错误映射与参数解析。失败结果统一按 docs/01 §15 追加
    /// <c>[下一步建议]</c>：错误码到「下一步做什么」的映射集中在这里，避免七个工具各写一份。
    /// </summary>
    public static class KnowledgeToolHelpers
    {
        /// <summary>与 <see cref="ToolFailureGuidance.Marker"/> 同一标记，界面会把它从工具卡里裁掉。</summary>
        public const string NextStepMarker = "\n\n[下一步建议] ";

        /// <summary>把知识异常转成结构化失败，并附上下一步建议。</summary>
        public static ToolResult Error(ToolCall call, KnowledgeException exception)
        {
            string code = exception == null ? "knowledge_error" : exception.Code;
            string message = exception == null ? "知识操作失败。" : exception.Message;
            return Failure(call, StatusFor(code), code, message);
        }

        /// <summary>构造失败结果：正文带建议，<see cref="ToolResult.ErrorMessage"/> 只保留一句话。</summary>
        public static ToolResult Failure(
            ToolCall call,
            ToolResultStatus status,
            string code,
            string message)
        {
            ToolResult result = ToolResult.Failure(call, status, code, message);
            string guidance = GuidanceFor(code);
            if (!string.IsNullOrEmpty(guidance))
            {
                result.Content = (message ?? string.Empty) + NextStepMarker + guidance;
            }

            return result;
        }

        /// <summary>错误码 → 下一步建议；没有专门规则时给通用建议。</summary>
        public static string GuidanceFor(string code)
        {
            string value = (code ?? string.Empty).Trim();
            switch (value)
            {
                case "knowledge_invalid_path":
                case "invalid_path":
                case "path_outside_workspace":
                case "unsupported_path":
                case "reparse_point":
                    return "不重试；改成工作区内的路径（相对工作区根，或工作区内的绝对路径），再调用一次。";

                case "knowledge_unavailable":
                    return "先检查知识位置（设置 → 通用 → 知识库 → 知识位置，必须是本地可写目录），并确认 agent.knowledge.enabled 未被关闭，再试。";

                case "knowledge_not_found":
                    return "先用 knowledge_search 或 knowledge_list 拿到正确的页面 id / raw 路径，再重试。";

                case "knowledge_conflict":
                    return "重新 knowledge_read 拿当前哈希（baseHash），再基于新内容重写；不要用旧哈希重试。";

                case "knowledge_invalid_json":
                    return "该块输出不是合法 JSON；可重试同一 raw（会重新编译），仍失败就缩小来源或分批编译。";

                case "knowledge_partial":
                    return "结果已部分写入；可用返回的 jobId 继续处理失败的块，或把来源拆小后重编。";

                case "knowledge_model_unavailable":
                case "knowledge_model_auth":
                case "knowledge_model_rate_limited":
                case "knowledge_model_error":
                    return "先在设置 → 模型确认默认模型可用（密钥、余额、BaseUrl）；不要连续原样重试。";

                case "knowledge_model_timeout":
                    return "编译超时；稍后重试，或把来源拆小（单来源 ≤ 12 块）。";

                case "knowledge_user_section":
                    return "「笔记 / 我的看法 / 待办」是用户段落，只能 appendSection，不要 replaceSection。";

                case "knowledge_page_too_large":
                    return "把内容拆到多页或缩短后再写；单页上限 64 KB。";

                case "knowledge_page_limit":
                    return "在知识设置里调高页数上限，或先归档旧页；不要继续新建。";

                case "knowledge_too_many_operations":
                    return "拆成多次 knowledge_write，每次最多 24 个操作。";

                case "knowledge_invalid_operation":
                case "knowledge_invalid_arguments":
                case "missing_argument":
                    return "按工具参数表修正字段与取值后重试；不要带多余字段。";

                case "unsupported_format":
                    return "先把文件转成 Markdown / 纯文本（可用 office-wps 技能）再导入。";

                case "knowledge_invalid_encoding":
                    return "先把文件转成严格 UTF-8（无 BOM 也可以）再导入；不要用 GBK / UTF-16。";

                case "knowledge_binary_file":
                    return "跳过二进制文件；只导入文本类文件。";

                case "knowledge_file_too_large":
                    return "拆分文件后分批导入；单文件上限 32 MB。";

                case "knowledge_invalid_url":
                    return "改用 http/https 的公网地址；回环、私网与链路本地地址会被拒绝。";

                case "knowledge_fetch_error":
                    return "换一个可访问的来源；或先把内容保存到工作区，再用 knowledge_ingest 的 path 导入。";

                case "knowledge_no_source":
                    return "换一个包含 .md / .txt 的目录，或检查设置里的排除规则。";

                case "knowledge_empty_source":
                    return "换一份有正文的来源；空文件不会生成知识页。";

                case "knowledge_io_error":
                    return "检查磁盘空间与目录只读属性；仍失败就改用只读工具（search / read / list / lint）。";

                case "duplicate":
                    return "不要重编；用返回的 raw 路径调 knowledge_compile（需要重编时再加 force=true）。";

                case "cancelled":
                    return "本次已取消；确实还需要时重新发起一次，不要原样连发。";

                default:
                    return "按错误说明修正参数或换一种做法；不要用相同参数原样重试。";
            }
        }

        /// <summary>知识错误码 → 工具结果状态。</summary>
        public static ToolResultStatus StatusFor(string code)
        {
            switch ((code ?? string.Empty).Trim())
            {
                case "knowledge_invalid_arguments":
                case "missing_argument":
                case "invalid_arguments":
                    return ToolResultStatus.InvalidArguments;
                case "cancelled":
                    return ToolResultStatus.Cancelled;
                default:
                    return ToolResultStatus.Failed;
            }
        }

        /// <summary>ISO 时间 → 本地「yyyy-MM-dd HH:mm」；空值返回「未知」。</summary>
        public static string FormatTime(DateTimeOffset value)
        {
            return value == default(DateTimeOffset)
                ? "未知"
                : value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        /// <summary>类型的中文显示名。</summary>
        public static string TypeName(KnowledgePageType type)
        {
            return KnowledgePageTypes.DisplayName(type);
        }

        /// <summary>状态的中文显示名。</summary>
        public static string StatusName(KnowledgePageStatus status)
        {
            switch (status)
            {
                case KnowledgePageStatus.Stable: return "stable";
                case KnowledgePageStatus.Stale: return "stale";
                case KnowledgePageStatus.Archived: return "archived";
                default: return "draft";
            }
        }

        /// <summary>截断到指定长度（单行）。</summary>
        public static string Shorten(string text, int maxLength)
        {
            string value = (text ?? string.Empty).Replace("\r", " ").Replace('\n', ' ').Trim();
            return value.Length <= maxLength ? value : value.Substring(0, Math.Max(1, maxLength)) + "…";
        }

        /// <summary>把参数里的类型数组解析成枚举；未知类型抛参数异常。</summary>
        public static List<KnowledgePageType> ParseTypes(IReadOnlyList<JsonValue> values)
        {
            var types = new List<KnowledgePageType>();
            if (values == null)
            {
                return types;
            }

            foreach (JsonValue value in values)
            {
                string text = value == null ? null : value.AsString(null);
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                KnowledgePageType type;
                if (!KnowledgePageTypes.TryParse(text, out type))
                {
                    throw new ToolArgumentException(
                        "invalid_arguments",
                        "未知的页面类型：" + text + "（可用 overview / source / entity / concept / comparison / synthesis / query / template）。");
                }

                if (!types.Contains(type))
                {
                    types.Add(type);
                }
            }

            return types;
        }

        /// <summary>把参数里的字符串数组解析出来，去掉空白项。</summary>
        public static List<string> ParseStringArray(IReadOnlyList<JsonValue> values)
        {
            var list = new List<string>();
            if (values == null)
            {
                return list;
            }

            foreach (JsonValue value in values)
            {
                string text = value == null ? null : value.AsString(null);
                if (!string.IsNullOrWhiteSpace(text) && !list.Contains(text.Trim()))
                {
                    list.Add(text.Trim());
                }
            }

            return list;
        }

        /// <summary>把 id 列表拼成一行，便于工具结果直接复制。</summary>
        public static string JoinIds(IReadOnlyList<string> ids)
        {
            if (ids == null || ids.Count == 0)
            {
                return "无";
            }

            var builder = new StringBuilder();
            for (int i = 0; i < ids.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append("、");
                }

                builder.Append(ids[i]);
            }

            return builder.ToString();
        }
    }
}
