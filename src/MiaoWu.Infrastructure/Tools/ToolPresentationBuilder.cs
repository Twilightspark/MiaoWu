using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Text;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.Tools
{
    /// <summary>
    /// 工具展示投影（对齐 DSH 的 presentCall / presentResult 的 C# 等价物）：
    /// 从调用参数里取出“动作对象”，从结果里取出“发生了什么”，供工具行显示。
    /// 只读字符串，不改执行语义；解析失败一律回落到安全摘要。
    /// </summary>
    public static class ToolPresentationBuilder
    {
        /// <summary>调用标题 + 摘要。</summary>
        public static ToolPresentation ProjectCall(string toolName, string argumentsJson)
        {
            var presentation = new ToolPresentation { Title = TitleOf(toolName) };
            string name = (toolName ?? string.Empty).Trim();
            JsonValue root = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(argumentsJson))
                {
                    root = JsonParser.Parse(argumentsJson);
                }
            }
            catch (Exception)
            {
                root = null;
            }

            string summary = null;
            if (root != null)
            {
                switch (name)
                {
                    case ToolNames.Read:
                    case ToolNames.ReadImage:
                    case ToolNames.Write:
                    case ToolNames.Edit:
                        summary = Read(root, "path");
                        break;
                    case ToolNames.Glob:
                        summary = Read(root, "pattern");
                        break;
                    case ToolNames.Grep:
                        summary = Join(Read(root, "pattern"), Read(root, "path"));
                        break;
                    case ToolNames.Pwsh:
                        // 与 DSH 的 pwsh 工具行一致：摘要用模型给的 description（一句话说明这条命令做什么），
                        // 命令本身留在展开后的输出头（“命令：…”）与审批目标里；旧调用没有 description 时退回命令。
                        summary = Read(root, "description");
                        if (string.IsNullOrWhiteSpace(summary))
                        {
                            summary = Read(root, "command");
                        }

                        break;
                    case ToolNames.WebFetch:
                        summary = Read(root, "url");
                        break;
                    case ToolNames.WebSearch:
                        summary = Read(root, "query");
                        break;
                    case ToolNames.JobOutput:
                    case ToolNames.JobKill:
                        summary = Read(root, "id");
                        break;
                    case ToolNames.Present:
                        summary = CountList(root, "files", "个文件");
                        break;
                    case ToolNames.CreateGoal:
                        summary = Read(root, "objective");
                        break;
                    case ToolNames.GetGoal:
                    case ToolNames.UpdateGoal:
                        summary = Join(Read(root, "id"), Read(root, "action"));
                        break;
                    case ToolNames.AskUserQuestion:
                        summary = Read(root, "header");
                        if (string.IsNullOrWhiteSpace(summary))
                        {
                            summary = Read(root, "question");
                        }

                        break;
                    case ToolNames.ScheduleCreate:
                        summary = Read(root, "title");
                        break;
                    case ToolNames.ScheduleEdit:
                        summary = Read(root, "id");
                        break;
                    case ToolNames.ScheduleView:
                        summary = Read(root, "id");
                        break;
                    case ToolNames.Skill:
                        summary = Read(root, "name");
                        break;
                    case ToolNames.WorkingDirectory:
                        summary = Read(root, "path");
                        break;
                    case ToolNames.ComputerState:
                        summary = Read(root, "window_id");
                        if (string.IsNullOrWhiteSpace(summary))
                        {
                            summary = Read(root, "full_screen") == "true" ? "整个屏幕" : "列出窗口";
                        }

                        break;
                    case ToolNames.ComputerAct:
                        summary = Join(Read(root, "action"), Read(root, "element_id"));
                        if (string.IsNullOrWhiteSpace(summary))
                        {
                            summary = Read(root, "action");
                        }

                        break;
                    case ToolNames.ComputerApp:
                        summary = Join(Read(root, "action"), Read(root, "app"));
                        break;
                    case ToolNames.ComputerEnd:
                        summary = "结束电脑操作";
                        break;
                }
            }

            presentation.Summary = Clip(summary, 160);
            return presentation;
        }

        /// <summary>结果摘要；失败时退回错误码 / 首行，永不返回 null。</summary>
        public static string ProjectResult(string toolName, ToolResult result)
        {
            if (result == null)
            {
                return string.Empty;
            }

            if (result.Status != ToolResultStatus.Succeeded)
            {
                if (!string.IsNullOrWhiteSpace(result.ErrorCode))
                {
                    return ErrorText(result.ErrorCode);
                }

                if (result.Status == ToolResultStatus.Denied
                    || result.Status == ToolResultStatus.Blocked
                    || result.Status == ToolResultStatus.Cancelled)
                {
                    return StatusText(result.Status);
                }

                string line = FirstLine(result.Content, 40);
                return string.IsNullOrWhiteSpace(line) ? "失败" : line;
            }

            string name = (toolName ?? string.Empty).Trim();
            string content = result.Content ?? string.Empty;
            switch (name)
            {
                case ToolNames.Read:
                    return "已读取 " + LineCount(content) + " 行";
                case ToolNames.ReadImage:
                    return "已查看图片";
                case ToolNames.Write:
                    return "已写入 " + LineCount(content) + " 行";
                case ToolNames.Edit:
                    return "已修改";
                case ToolNames.Glob:
                    return "找到 " + LineCount(content) + " 项";
                case ToolNames.Grep:
                    return "命中 " + LineCount(content) + " 行";
                case ToolNames.Pwsh:
                    return ExitCodeOf(content);
                case ToolNames.WebFetch:
                    return "已抓取 " + content.Length + " 字";
                case ToolNames.WebSearch:
                    return "搜索完成";
                case ToolNames.JobList:
                    return "后台任务已列出";
                case ToolNames.JobOutput:
                    return content.Length == 0 ? "没有新输出" : "已读取输出";
                case ToolNames.JobKill:
                    return "已终止";
                case ToolNames.Present:
                    return "已交付 " + CountMatches(content, "^- ") + " 个文件";
                case ToolNames.AskUserQuestion:
                    return content.IndexOf("跳过", StringComparison.Ordinal) >= 0 ? "已跳过" : "已回答";
                case ToolNames.ScheduleCreate:
                    return "已创建";
                case ToolNames.ScheduleEdit:
                    return "已更新";
                case ToolNames.ScheduleList:
                case ToolNames.ScheduleView:
                    return "已读取日程";
                case ToolNames.UpdateGoal:
                    return content.IndexOf("blocked", StringComparison.OrdinalIgnoreCase) >= 0
                        ? "目标已阻塞"
                        : "目标已更新";
                case ToolNames.ComputerState:
                    return content.IndexOf("快照：", StringComparison.Ordinal) >= 0 ? "已观察窗口" : "已列出窗口";
                case ToolNames.ComputerAct:
                    return "已投递";
                case ToolNames.ComputerApp:
                    return "已切换应用";
                case ToolNames.ComputerEnd:
                    return "已结束";
                default:
                    return "完成";
            }
        }

        /// <summary>
        /// 结果是否来自工作区之外（网页抓取 / 搜索）。行内「不可信内容」标签只给这几类工具亮：
        /// 本地读文件与执行命令虽然也按不可信处理（模型侧仍会追加提示），但逐条标标签只会变成噪声。
        /// </summary>
        public static bool IsExternalContent(string toolName)
        {
            switch ((toolName ?? string.Empty).Trim())
            {
                case ToolNames.WebFetch:
                case ToolNames.WebSearch:
                case ToolNames.ComputerState:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>工具名 → 中文标题；认不出的退回原始名字（空名给“工具调用”）。</summary>
        public static string TitleOf(string toolName)
        {
            switch ((toolName ?? string.Empty).Trim())
            {
                case ToolNames.Read: return "读取文件";
                case ToolNames.ReadImage: return "查看图片";
                case ToolNames.Write: return "写入文件";
                case ToolNames.Edit: return "编辑文件";
                case ToolNames.Glob: return "查找文件";
                case ToolNames.Grep: return "搜索文件";
                case ToolNames.Pwsh: return "执行命令";
                case ToolNames.Skill: return "加载技能";
                case ToolNames.WorkingDirectory: return "工作目录";
                case ToolNames.WebFetch: return "抓取网页";
                case ToolNames.WebSearch: return "搜索网页";
                case ToolNames.JobList: return "后台任务";
                case ToolNames.JobOutput: return "读取后台输出";
                case ToolNames.JobKill: return "终止后台任务";
                case ToolNames.Present: return "交付文件";
                case ToolNames.CreateGoal: return "建立目标";
                case ToolNames.GetGoal: return "读取目标";
                case ToolNames.UpdateGoal: return "更新目标";
                case ToolNames.AskUserQuestion: return "向你提问";
                case ToolNames.ScheduleCreate: return "新建定时任务";
                case ToolNames.ScheduleEdit: return "编辑定时任务";
                case ToolNames.ScheduleList: return "列出定时任务";
                case ToolNames.ScheduleView: return "查看定时任务";
                case ToolNames.RequestCompaction: return "压缩上下文";
                case ToolNames.KnowledgeSearch: return "检索知识";
                case ToolNames.KnowledgeRead: return "读取知识";
                case ToolNames.KnowledgeList: return "列出知识";
                case ToolNames.KnowledgeIngest: return "收录知识";
                case ToolNames.KnowledgeCompile: return "编译知识";
                case ToolNames.KnowledgeWrite: return "写入知识";
                case ToolNames.KnowledgeLint: return "检查知识";
                case ToolNames.SettingsGet: return "读取设置";
                case ToolNames.SettingsSet: return "修改设置";
                case ToolNames.ComputerState: return "观察桌面";
                case ToolNames.ComputerAct: return "操作窗口";
                case ToolNames.ComputerApp: return "启动应用";
                case ToolNames.ComputerEnd: return "结束电脑操作";
                default: return string.IsNullOrWhiteSpace(toolName) ? "工具调用" : toolName;
            }
        }

        /// <summary>
        /// 工具名 → 主题图标资源键（<c>Ico.*</c>）。先按工具族归类，认不出的回落到 Sparkle，
        /// 不给每个工具单独配图标。App 的图标转换器只做资源键解析。
        /// </summary>
        public static string IconKeyOf(string toolName)
        {
            switch ((toolName ?? string.Empty).Trim())
            {
                case ToolNames.Read:
                case ToolNames.ReadImage:
                case ToolNames.WebFetch:
                case ToolNames.WorkingDirectory:
                case ToolNames.ComputerState:
                    return "Ico.Browse";
                case ToolNames.Grep:
                case ToolNames.Glob:
                case ToolNames.WebSearch:
                case ToolNames.KnowledgeSearch:
                case ToolNames.KnowledgeList:
                    return "Ico.SearchStroke";
                case ToolNames.Edit:
                case ToolNames.Write:
                case ToolNames.KnowledgeWrite:
                case ToolNames.SettingsSet:
                    return "Ico.EditStroke";
                case ToolNames.Pwsh:
                    return "Ico.Api";
                case ToolNames.JobList:
                case ToolNames.JobOutput:
                case ToolNames.JobKill:
                case ToolNames.ScheduleCreate:
                case ToolNames.ScheduleEdit:
                case ToolNames.ScheduleList:
                case ToolNames.ScheduleView:
                    return "Ico.Clock";
                default:
                    return "Ico.Sparkle";
            }
        }

        /// <summary>工具名 → 执行过程摘要用的粗分类（读取 / 搜索 / 写入 / 命令 / 技能 / 其它）。</summary>
        public static ToolCategory CategoryOf(string toolName)
        {
            switch ((toolName ?? string.Empty).Trim())
            {
                case ToolNames.Read:
                case ToolNames.ReadImage:
                case ToolNames.KnowledgeRead:
                case ToolNames.SettingsGet:
                case ToolNames.ComputerState:
                    return ToolCategory.Read;
                case ToolNames.Grep:
                case ToolNames.Glob:
                case ToolNames.WebSearch:
                case ToolNames.WebFetch:
                case ToolNames.KnowledgeSearch:
                case ToolNames.KnowledgeList:
                    return ToolCategory.Search;
                case ToolNames.Write:
                case ToolNames.Edit:
                case ToolNames.KnowledgeWrite:
                case ToolNames.KnowledgeIngest:
                case ToolNames.KnowledgeCompile:
                case ToolNames.SettingsSet:
                    return ToolCategory.Write;
                case ToolNames.Pwsh:
                    return ToolCategory.Command;
                case ToolNames.Skill:
                    return ToolCategory.Skill;
                default:
                    return ToolCategory.Other;
            }
        }

        private static string ErrorText(string code)
        {
            switch (code)
            {
                case "tool_timeout": return "超时";
                case "invalid_arguments": return "参数无效";
                case "permission_denied":
                case "denied": return "已拒绝";
                case "blocked": return "已拦截";
                case "not_found":
                case "file_not_found": return "找不到文件";
                case "schedule_not_found": return "找不到任务";
                case "job_not_found": return "找不到后台任务";
                case "cancelled": return "已取消";
                case "cu_disabled": return "电脑操作未启用";
                case "cu_window_gone": return "窗口已关闭";
                case "cu_stale_snapshot":
                case "cu_stale_element": return "快照已过期";
                case "cu_secure_desktop": return "安全桌面";
                case "cu_session_locked": return "已锁屏";
                case "cu_uipi_blocked": return "目标权限更高";
                case "cu_blocked_app": return "应用被禁用";
                case "cu_capture_denied": return "无法截图";
                case "cu_background_ignored": return "后台消息可能无效";
                case "cu_foreground_denied": return "前台切换失败";
                case "cu_helper_missing":
                case "cu_helper_lost": return "helper 不可用";
                case "cu_timeout": return "电脑操作超时";
                case "cu_password_blocked": return "密码框禁止输入";
                case "image_unsupported_model": return "当前模型不支持图片";
                case "image_unsupported_format": return "不支持的图片格式";
                case "image_too_large": return "图片过大";
                case "image_decode_failed": return "图片无法解码";
                case "image_empty": return "图片是空文件";
                case "image_read_failed": return "图片读取失败";
                case "image_cache_failed": return "图片缓存写入失败";
                default: return code;
            }
        }

        private static string StatusText(ToolResultStatus status)
        {
            switch (status)
            {
                case ToolResultStatus.Denied: return "已拒绝";
                case ToolResultStatus.Blocked: return "已拦截";
                case ToolResultStatus.Cancelled: return "已取消";
                default: return "失败";
            }
        }

        private static string ExitCodeOf(string content)
        {
            Match match = Regex.Match(content ?? string.Empty, @"\[exit code: (-?\d+)\]");
            return match.Success ? "退出码 " + match.Groups[1].Value : "已完成";
        }

        private static int LineCount(string text)
        {
            return TextLines.Count(text);
        }

        private static int CountMatches(string text, string pattern)
        {
            return Regex.Matches(text ?? string.Empty, pattern, RegexOptions.Multiline).Count;
        }

        private static string CountList(JsonValue root, string name, string unit)
        {
            JsonValue node = root.Get(name);
            if (node == null || node.Kind != JsonKind.Array)
            {
                return null;
            }

            return node.Items.Count.ToString(CultureInfo.InvariantCulture) + " " + unit;
        }

        private static string Read(JsonValue root, string name)
        {
            JsonValue node = root == null ? null : root.Get(name);
            return node == null ? null : node.AsString(null);
        }

        private static string Join(string first, string second)
        {
            if (string.IsNullOrWhiteSpace(first))
            {
                return second;
            }

            return string.IsNullOrWhiteSpace(second) ? first : first + " · " + second;
        }

        private static string FirstLine(string text, int max)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            string value = text.Replace("\r", string.Empty);
            int index = value.IndexOf('\n');
            if (index >= 0)
            {
                value = value.Substring(0, index);
            }

            value = value.Trim().TrimStart('#').Trim();
            return value.Length > max ? value.Substring(0, max) + "…" : value;
        }

        private static string Clip(string text, int max)
        {
            string value = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return value.Length > max ? value.Substring(0, max) + "…" : value;
        }
    }

    /// <summary>工具行的一次投影：标题 + 调用摘要。</summary>
    public sealed class ToolPresentation
    {
        public string Title { get; set; }

        public string Summary { get; set; }
    }

    /// <summary>工具粗分类：执行过程组的摘要计数用它，新增工具只改一处分组。</summary>
    public enum ToolCategory
    {
        Read,
        Search,
        Write,
        Command,
        Skill,
        Other
    }
}
