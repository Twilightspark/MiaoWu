using System;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Settings;

namespace MiaoWu.Infrastructure.Tools
{
    /// <summary>设置工具的文本输出：列表行、单项详情与改值结果共用一套写法。</summary>
    public static class SettingsText
    {
        /// <summary>一行紧凑描述：<c>key = value (type, default ..., UI ..., 需要重启/只读)</c>。</summary>
        public static string DescribeLine(SettingDescriptor descriptor)
        {
            if (descriptor == null)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            builder.Append(descriptor.Key).Append(" = ");
            builder.Append(string.IsNullOrEmpty(descriptor.CurrentValue) ? "（空）" : descriptor.CurrentValue);
            builder.Append(" (");
            builder.Append(string.IsNullOrEmpty(descriptor.Type) ? "?" : descriptor.Type);
            if (descriptor.Values != null && descriptor.Values.Count > 0)
            {
                builder.Append(" ").Append(string.Join("|", descriptor.Values));
            }

            builder.Append(", default ").Append(EmptyAsDash(descriptor.Default));
            builder.Append(", UI ").Append(EmptyAsDash(descriptor.Ui));
            if (descriptor.RestartRequired)
            {
                builder.Append(", 需要重启");
            }

            if (!descriptor.Writable)
            {
                builder.Append(", 只读");
            }

            builder.Append(")");
            return builder.ToString();
        }

        /// <summary>单个键的完整元信息：类型、默认、UI、可写、是否重启与 updatedAt。</summary>
        public static string DescribeDetail(SettingDescriptor descriptor)
        {
            if (descriptor == null)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            builder.Append("设置：").Append(descriptor.Key).Append('\n');
            builder.Append("值：")
                .Append(string.IsNullOrEmpty(descriptor.CurrentValue) ? "（空）" : descriptor.CurrentValue)
                .Append('\n');
            builder.Append("类型：").Append(EmptyAsDash(descriptor.Type));
            if (descriptor.Values != null && descriptor.Values.Count > 0)
            {
                builder.Append("（取值 ").Append(string.Join(" | ", descriptor.Values)).Append("）");
            }

            builder.Append('\n');
            builder.Append("默认：").Append(EmptyAsDash(descriptor.Default)).Append('\n');
            builder.Append("设置页：").Append(EmptyAsDash(descriptor.Ui)).Append('\n');
            builder.Append("可写：").Append(descriptor.Writable ? "是" : "否").Append('\n');
            builder.Append("需要重启：").Append(descriptor.RestartRequired ? "是" : "否").Append('\n');
            builder.Append("updatedAt：").Append(EmptyAsDash(descriptor.UpdatedAt));
            if (!descriptor.Writable && !string.IsNullOrWhiteSpace(descriptor.DeniedHint))
            {
                builder.Append('\n');
                builder.Append("说明：").Append(descriptor.DeniedHint);
            }

            return builder.ToString();
        }

        private static string EmptyAsDash(string text)
        {
            return string.IsNullOrWhiteSpace(text) ? "—" : text;
        }
    }

    /// <summary>
    /// settings_get：读取一项或一组设置（键支持前缀），返回当前值、类型、默认值、
    /// 设置页位置、是否可写与是否需重启。只读工具，不需要审批。
    /// </summary>
    public sealed class SettingsGetTool : IAgentTool
    {
        private const int MaxKeyLength = 200;

        private readonly SettingsService _settings;

        public SettingsGetTool(SettingsService settings)
        {
            _settings = settings;
        }

        public string Name
        {
            get { return ToolNames.SettingsGet; }
        }

        public string Description
        {
            get
            {
                return "读取设置：key 支持前缀（例如 agent.knowledge），不传返回全部可改项；"
                    + "返回当前值、类型、默认值、设置页位置、是否可写与 updatedAt。";
            }
        }

        public ToolRisk Risk
        {
            get { return ToolRisk.Low; }
        }

        public bool RequiresApproval
        {
            get { return false; }
        }

        public ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            return null;
        }

        public Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            string key;
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                key = arguments.GetOptionalString("key", null, MaxKeyLength);
            }
            catch (ToolArgumentException exception)
            {
                return Task.FromResult(ToolResultFactory.InvalidArguments(call, exception));
            }

            if (_settings == null)
            {
                return Task.FromResult(ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "settings_unavailable",
                    "当前会话没有设置服务。"));
            }

            SettingsGetResult result;
            try
            {
                result = _settings.Get(key);
            }
            catch (Exception exception)
            {
                return Task.FromResult(ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "settings_failed",
                    "读取设置失败：" + exception.Message));
            }

            if (!string.IsNullOrEmpty(result.ErrorCode))
            {
                return Task.FromResult(ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    result.ErrorCode,
                    result.Message ?? "没有找到设置项。"));
            }

            string content;
            if (result.Items.Count == 1)
            {
                content = SettingsText.DescribeDetail(result.Items[0]);
            }
            else
            {
                var builder = new StringBuilder();
                builder.Append("设置")
                    .Append(string.IsNullOrWhiteSpace(result.Key) ? string.Empty : "（" + result.Key + "）")
                    .Append("：").Append(result.Items.Count).Append(" 项");
                if (!string.IsNullOrWhiteSpace(result.UpdatedAt))
                {
                    builder.Append("；updatedAt ").Append(result.UpdatedAt);
                }

                builder.Append('\n');
                foreach (SettingDescriptor descriptor in result.Items)
                {
                    builder.AppendLine(SettingsText.DescribeLine(descriptor));
                }

                content = builder.ToString().TrimEnd();
            }

            content += "\n\n改值用 settings_set，并带上这里给出的 updatedAt 作为 expectedUpdatedAt。";

            return Task.FromResult(ToolResult.Success(
                call,
                content,
                string.IsNullOrWhiteSpace(result.Key)
                    ? "读取设置（" + result.Items.Count + " 项）"
                    : "读取设置 " + result.Key,
                false,
                false));
        }
    }

    /// <summary>
    /// settings_set：修改一项设置。走 <see cref="SettingsService"/> 的白名单校验、备份与保存，
    /// 旧值 → 新值写审计；写入前用 expectedUpdatedAt 拦住“读到旧配置再覆盖”的冲突。
    /// </summary>
    public sealed class SettingsSetTool : IAgentTool, IToolAuditRedactor, IToolExplicitApproval
    {
        private const int MaxKeyLength = 200;
        private const int MaxTimestampLength = 80;

        private readonly SettingsService _settings;

        public SettingsSetTool(SettingsService settings)
        {
            _settings = settings;
        }

        public string Name
        {
            get { return ToolNames.SettingsSet; }
        }

        public string Description
        {
            get
            {
                return "修改一项设置：校验类型 / 范围 / 枚举，备份 config.json 后原子保存，返回旧值 → 新值、"
                    + "是否需重启与新的 updatedAt。只支持 settings_get 列出的键。";
            }
        }

        public ToolRisk Risk
        {
            get { return ToolRisk.High; }
        }

        public bool RequiresApproval
        {
            get { return true; }
        }

        /// <summary>
        /// 电脑操作的开关 / 黑名单属于能力放大：即使会话在“完全权限”，也要用户显式批准。
        /// 其他设置键维持原来的权限档位行为。
        /// </summary>
        public bool RequiresExplicitApproval(ToolCall call, ToolContext context)
        {
            try
            {
                ToolArguments args = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                string key = args.GetOptionalString("key", null, 200);
                return key != null
                    && key.StartsWith("agent.computerUse", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            string key = null;
            string expectedUpdatedAt = null;
            string newValue = null;
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                key = arguments.GetOptionalString("key", null, MaxKeyLength);
                expectedUpdatedAt = arguments.GetOptionalString("expectedUpdatedAt", null, MaxTimestampLength);
            }
            catch (ToolArgumentException)
            {
            }

            try
            {
                newValue = ReadValueText(call == null ? null : call.ArgumentsJson);
            }
            catch (ToolArgumentException)
            {
            }

            string oldValue = null;
            if (_settings != null && !string.IsNullOrWhiteSpace(key))
            {
                try
                {
                    SettingsGetResult current = _settings.Get(key);
                    if (current != null
                        && string.IsNullOrEmpty(current.ErrorCode)
                        && current.Items != null
                        && current.Items.Count == 1)
                    {
                        oldValue = current.Items[0].CurrentValue;
                    }
                }
                catch (Exception)
                {
                }
            }

            string summary;
            if (oldValue != null && newValue != null)
            {
                summary = oldValue + " → " + newValue;
            }
            else if (newValue != null)
            {
                summary = "改为 " + newValue;
            }
            else
            {
                summary = "修改设置值";
            }

            return new ToolApprovalPreview
            {
                Title = "修改设置",
                Target = key ?? string.Empty,
                Summary = summary,
                StateToken = string.IsNullOrEmpty(expectedUpdatedAt) ? null : expectedUpdatedAt
            };
        }

        public Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            string key;
            string expectedUpdatedAt;
            string value;
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                key = arguments.GetRequiredString("key", MaxKeyLength);
                expectedUpdatedAt = arguments.GetOptionalString("expectedUpdatedAt", null, MaxTimestampLength);
                value = ReadValueText(call == null ? null : call.ArgumentsJson);
            }
            catch (ToolArgumentException exception)
            {
                return Task.FromResult(ToolResultFactory.InvalidArguments(call, exception));
            }

            if (_settings == null)
            {
                return Task.FromResult(ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "settings_unavailable",
                    "当前会话没有设置服务。"));
            }

            if (value == null)
            {
                return Task.FromResult(ToolResult.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    "missing_argument",
                    "缺少必需参数 value（布尔、数字或字符串）。"));
            }

            SettingsSetResult result;
            try
            {
                result = _settings.Set(key, value, expectedUpdatedAt);
            }
            catch (Exception exception)
            {
                return Task.FromResult(ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "settings_failed",
                    "修改设置失败：" + exception.Message));
            }

            if (!result.Success)
            {
                return Task.FromResult(ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    result.ErrorCode ?? "settings_failed",
                    WithGuidance(result.Message ?? "修改设置失败。", result.ErrorCode, result.Key ?? key)));
            }

            var builder = new StringBuilder();
            builder.Append("已修改 ").Append(result.Key).Append("：")
                .Append(result.OldValue).Append(" → ").Append(result.NewValue);
            builder.Append(result.RestartRequired ? "（需要重启后生效）" : "（已生效）");
            if (!string.IsNullOrWhiteSpace(result.UpdatedAt))
            {
                builder.Append('\n').Append("updatedAt：").Append(result.UpdatedAt);
            }

            return Task.FromResult(ToolResult.Success(
                call,
                builder.ToString(),
                "修改设置 " + result.Key,
                false,
                false));
        }

        public string GetAuditArguments(ToolCall call, ToolContext context)
        {
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                string key = arguments.GetOptionalString("key", null, MaxKeyLength);
                return string.IsNullOrWhiteSpace(key) ? "settings_set" : "key=" + key;
            }
            catch (Exception)
            {
                return "settings_set";
            }
        }

        /// <summary>
        /// 读取 value 参数的原始 JSON 文本：字符串原样、布尔转 true/false、数字按不变文化格式化。
        /// 数组 / 对象 / 缺失返回 null（由调用方转成结构化错误）。
        /// </summary>
        private static string ReadValueText(string argumentsJson)
        {
            if (string.IsNullOrWhiteSpace(argumentsJson))
            {
                return null;
            }

            JsonValue root;
            try
            {
                root = JsonParser.Parse(argumentsJson);
            }
            catch (JsonParseException exception)
            {
                throw new ToolArgumentException(
                    "invalid_arguments",
                    "工具参数不是合法 JSON：" + exception.Message);
            }

            if (root == null || root.Kind != JsonKind.Object)
            {
                throw new ToolArgumentException("invalid_arguments", "工具参数必须是 JSON 对象。");
            }

            JsonValue value = root.Get("value");
            if (value == null || value.IsNull)
            {
                return null;
            }

            switch (value.Kind)
            {
                case JsonKind.String:
                    return value.AsString(string.Empty);
                case JsonKind.Boolean:
                    return value.AsBoolean(false) ? "true" : "false";
                case JsonKind.Number:
                    double number = value.AsDouble(double.NaN);
                    if (double.IsNaN(number) || double.IsInfinity(number))
                    {
                        return null;
                    }

                    return number.ToString("0.####", CultureInfo.InvariantCulture);
                default:
                    throw new ToolArgumentException(
                        "invalid_arguments",
                        "参数 value 只能是布尔、数字或字符串。");
            }
        }

        /// <summary>失败结果后面补一条可执行建议；没有对应规则时原样返回。</summary>
        private static string WithGuidance(string message, string errorCode, string key)
        {
            string hint = null;
            if (string.Equals(errorCode, "settings_conflict", StringComparison.Ordinal))
            {
                hint = "重新 settings_get 拿当前值与 updatedAt 再试。";
            }
            else if (string.Equals(errorCode, "settings_denied", StringComparison.Ordinal)
                && string.Equals(key, "agent.knowledge.root", StringComparison.OrdinalIgnoreCase))
            {
                hint = "让用户走 设置 → 通用 → 知识库 → 知识位置。";
            }
            else if (string.Equals(errorCode, "settings_unknown_key", StringComparison.Ordinal))
            {
                hint = "先 settings_get 不带 key 列出可用设置键，不要猜键名。";
            }
            else if (string.Equals(errorCode, "settings_invalid_value", StringComparison.Ordinal))
            {
                hint = "按 settings_get 返回的类型与范围重写 value（布尔用 true/false，枚举用列出的取值）。";
            }

            return string.IsNullOrEmpty(hint)
                ? message
                : message + ToolFailureGuidance.Marker + hint;
        }
    }
}
