using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.ComputerUse;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.Tools
{
    /// <summary>从 window_id 里拿进程名，供风险评估使用（不访问 helper）。</summary>
    internal static class ComputerWindowTarget
    {
        public static string ProcessNameOf(string windowId)
        {
            int pid;
            long startTicks;
            long hwnd;
            if (!ComputerUsePolicy.TryParseWindowId(windowId, out pid, out startTicks, out hwnd))
            {
                return string.Empty;
            }

            try
            {
                Process process = Process.GetProcessById(pid);
                return process.ProcessName + ".exe";
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }
    }

    /// <summary>电脑操作工具的公共部分：设置读取、会话确认、结果映射与文本输出。</summary>
    public abstract class ComputerUseToolBase :
        IAgentTool,
        IToolAuditRedactor
    {
        protected readonly IComputerUseService Service;

        protected ComputerUseToolBase(IComputerUseService service)
        {
            Service = service ?? throw new ArgumentNullException(nameof(service));
        }

        public abstract string Name { get; }

        public abstract string Description { get; }

        public abstract ToolRisk Risk { get; }

        public abstract bool RequiresApproval { get; }

        public abstract ToolApprovalPreview Describe(ToolCall call, ToolContext context);

        public abstract Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken);

        public virtual string GetAuditArguments(ToolCall call, ToolContext context)
        {
            return "action=" + Name;
        }

        /// <summary>
        /// 会话级确认：一个会话第一次操作桌面时弹一次确认卡（独立于工具审批）。
        /// 允许后本次会话后续的观察 / 动作全部放行，不再逐应用询问。
        /// 没有 UI 宿主 / 服务不实现授权接口时直接放行，保持工具可单测。
        /// </summary>
        protected async Task<ToolResult> EnsureConsentAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            if (!Service.IsEnabled)
            {
                return null;
            }

            var authorization = Service as IComputerUseAuthorization;
            if (authorization == null)
            {
                return null;
            }

            string sessionId = context == null ? null : context.SessionId;
            bool allowed;
            try
            {
                allowed = await authorization
                    .EnsureConsentAsync(sessionId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Cancelled,
                    ComputerUseErrorCodes.Cancelled,
                    "电脑操作的会话确认已取消。");
            }

            if (allowed)
            {
                return null;
            }

            return ToolResult.Failure(
                call,
                ToolResultStatus.Denied,
                ComputerUseErrorCodes.NoConsent,
                "[cu_no_consent] 用户没有允许本会话操作桌面。"
                    + "\n[下一步建议] 不要重试；请用户在会话里点「允许本会话」，或手动完成这一步。");
        }

        /// <summary>
        /// 子智能体没有人可以确认，也不能借用父会话的确认：直接按 Blocked 拦掉，
        /// 审计里记 denied，不让委派链路绕过会话确认。
        /// </summary>
        protected static bool IsDelegatedChild(ToolContext context)
        {
            return context != null && context.IsDelegatedChild;
        }

        protected static ToolResult Error(ToolCall call, ComputerUseException exception)
        {
            string guidance = ComputerUseErrorCodes.Guidance(exception.Code);
            string content = "[" + exception.Code + "] " + exception.Message;
            if (!string.IsNullOrWhiteSpace(guidance))
            {
                content += "\n[下一步建议] " + guidance;
            }

            ToolResultStatus status = exception.Code == ComputerUseErrorCodes.BlockedApp
                || exception.Code == ComputerUseErrorCodes.PasswordBlocked
                || exception.Code == ComputerUseErrorCodes.SecureDesktop
                || exception.Code == ComputerUseErrorCodes.SessionLocked
                || exception.Code == ComputerUseErrorCodes.UipiBlocked
                ? ToolResultStatus.Blocked
                : ToolResultStatus.Failed;
            return ToolResult.Failure(call, status, exception.Code, content);
        }

        protected static ToolResult Invalid(ToolCall call, ToolArgumentException exception)
        {
            return ToolResult.Failure(
                call,
                ToolResultStatus.InvalidArguments,
                exception.Code,
                exception.Message);
        }

        protected static string FormatRect(ComputerRect rect)
        {
            return rect == null ? "?" : rect.ToString();
        }

        protected static string FormatWarnings(IReadOnlyList<string> warnings)
        {
            if (warnings == null || warnings.Count == 0)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            builder.AppendLine();
            builder.AppendLine("警告：");
            foreach (string warning in warnings)
            {
                if (!string.IsNullOrWhiteSpace(warning))
                {
                    builder.Append("- ").AppendLine(warning);
                }
            }

            return builder.ToString().TrimEnd();
        }
    }

    /// <summary>computer_state：列应用 / 窗口，或观察一个窗口（截图 + UIA 树）。</summary>
    public sealed class ComputerStateTool :
        ComputerUseToolBase,
        IToolRiskEvaluator
    {
        public ComputerStateTool(IComputerUseService service)
            : base(service)
        {
        }

        public override string Name
        {
            get { return ToolNames.ComputerState; }
        }

        public override string Description
        {
            get
            {
                return "观察桌面：不带 window_id 时列出应用与窗口；带 window_id 时返回该窗口的截图路径与 UIA 树。"
                    + "先观察再动作；坐标默认 0–999 相对坐标，元素 id 只在当前快照内有效。";
            }
        }

        public override ToolRisk Risk
        {
            get { return ToolRisk.Low; }
        }

        public override bool RequiresApproval
        {
            get { return false; }
        }

        public ToolRiskAssessment AssessRisk(ToolCall call, ToolContext context)
        {
            if (!Service.IsEnabled)
            {
                return new ToolRiskAssessment(ToolRisk.Low, "电脑操作未启用。");
            }

            if (IsDelegatedChild(context))
            {
                return new ToolRiskAssessment(
                    ToolRisk.Blocked,
                    "子智能体不能操作桌面；电脑操作只能在主会话里由用户确认后使用。");
            }

            try
            {
                ToolArguments args = ToolArguments.Parse(call.ArgumentsJson);
                string windowId = args.GetOptionalString("window_id", null, 200);
                if (string.IsNullOrWhiteSpace(windowId))
                {
                    return new ToolRiskAssessment(ToolRisk.Low, "只列出窗口，不读取窗口内容。");
                }

                string processName = ComputerWindowTarget.ProcessNameOf(windowId);
                if (ComputerUsePolicy.IsBlockedProcess(
                    processName,
                    Service.Settings.ExtraBlockedApps))
                {
                    return new ToolRiskAssessment(
                        ToolRisk.Blocked,
                        "目标是黑名单应用（终端 / UAC / 系统窗口）：" + processName);
                }

                return new ToolRiskAssessment(ToolRisk.Medium, "读取窗口截图与 UIA 树。");
            }
            catch (Exception)
            {
                return new ToolRiskAssessment(ToolRisk.Medium, "参数待校验。");
            }
        }

        public override ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            ToolArguments args = ToolArguments.Parse(call.ArgumentsJson);
            string windowId = args.GetOptionalString("window_id", null, 200);
            bool fullScreen = args.GetOptionalBool("full_screen", false);
            if (string.IsNullOrWhiteSpace(windowId) && !fullScreen)
            {
                return null;
            }

            string processName = ComputerWindowTarget.ProcessNameOf(windowId);
            string target = string.IsNullOrWhiteSpace(processName)
                ? (fullScreen ? "整个屏幕" : "窗口 " + windowId)
                : processName;
            return new ToolApprovalPreview
            {
                Title = fullScreen ? "查看整个屏幕" : "查看窗口（截图与元素树）",
                Target = target,
                Summary = "屏幕内容会作为不可信数据返回给模型；本会话已确认，不再逐次询问。",
                CanApproveForSession = false,
                CanShowDiff = false
            };
        }

        public override async Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            try
            {
                ToolResult consent = await EnsureConsentAsync(call, context, cancellationToken)
                    .ConfigureAwait(false);
                if (consent != null)
                {
                    return consent;
                }

                ToolArguments args = ToolArguments.Parse(call.ArgumentsJson);
                ComputerUseSettings settings = Service.Settings;
                var request = new ComputerObserveRequest
                {
                    WindowId = args.GetOptionalString("window_id", null, 200),
                    IncludeScreenshot = args.GetOptionalBool(
                        "include_screenshot",
                        settings.IncludeScreenshotByDefault),
                    IncludeTree = args.GetOptionalBool("include_tree", true),
                    MaxElements = args.GetOptionalInt("max_elements", settings.MaxElements, 1, 1000),
                    MaxDepth = args.GetOptionalInt("max_depth", settings.MaxDepth, 1, 15),
                    IncludeMenus = args.GetOptionalBool("include_menus", false),
                    FullScreen = args.GetOptionalBool("full_screen", false)
                };

                if (string.IsNullOrWhiteSpace(request.WindowId))
                {
                    // 只列窗口时不截图；显式 full_screen 才截整个屏幕，且不读 UIA。
                    request.IncludeScreenshot = request.FullScreen;
                    request.IncludeTree = false;
                }

                if (!request.IncludeScreenshot && !request.IncludeTree)
                {
                    request.IncludeTree = true;
                }

                ComputerObservation observation = await Service
                    .ObserveAsync(request, context == null ? null : context.SessionId, cancellationToken)
                    .ConfigureAwait(false);

                string content = Format(observation);
                bool truncated = observation.Snapshot != null && observation.Snapshot.Truncated;
                ToolResult result = ToolResult.Success(
                    call,
                    content,
                    observation.Snapshot == null
                        ? "列出 " + observation.Windows.Count + " 个窗口"
                        : "观察窗口 " + observation.Snapshot.WindowTitle,
                    true,
                    truncated);
                if (observation.Snapshot != null && observation.Snapshot.Image != null)
                {
                    ComputerImageInfo image = observation.Snapshot.Image;
                    result.FullOutputPath = image.Path;
                    if (!string.IsNullOrWhiteSpace(image.Path) && System.IO.File.Exists(image.Path))
                    {
                        result.Images = new List<ToolImage>
                        {
                            new ToolImage
                            {
                                MimeType = image.MimeType ?? "image/jpeg",
                                CachePath = image.Path,
                                Sha256 = image.Sha256,
                                Width = image.Width,
                                Height = image.Height,
                                Caption = "窗口截图：" + (observation.Snapshot.WindowTitle ?? string.Empty),
                                GroupKey = string.IsNullOrWhiteSpace(observation.Snapshot.WindowId)
                                    ? "screen"
                                    : "window:" + observation.Snapshot.WindowId
                            }
                        };
                    }
                }

                return result;
            }
            catch (ComputerUseException exception)
            {
                return Error(call, exception);
            }
            catch (ToolArgumentException exception)
            {
                return Invalid(call, exception);
            }
            catch (OperationCanceledException)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Cancelled,
                    ComputerUseErrorCodes.Cancelled,
                    "电脑操作已取消。");
            }
        }

        private static string Format(ComputerObservation observation)
        {
            var builder = new StringBuilder();
            ComputerDesktopState desktop = observation.Desktop ?? ComputerDesktopState.Normal();
            builder.Append("桌面：")
                .Append(desktop.Locked ? "已锁屏" : "未锁屏")
                .Append(" · ")
                .Append(desktop.Secure ? "安全桌面" : "普通桌面")
                .Append(" · 会话 ")
                .Append(desktop.SessionId.ToString(CultureInfo.InvariantCulture))
                .AppendLine();
            if (!string.IsNullOrWhiteSpace(observation.ActiveWindowId))
            {
                builder.Append("前台窗口：").AppendLine(observation.ActiveWindowId);
            }

            if (observation.Snapshot == null)
            {
                builder.Append("窗口（").Append(observation.Windows.Count).AppendLine("）：");
                int count = 0;
                foreach (ComputerWindowInfo window in observation.Windows)
                {
                    if (count++ >= 60)
                    {
                        builder.AppendLine("- …（其余窗口已省略）");
                        break;
                    }

                    builder.Append("- ")
                        .Append(window.Id)
                        .Append("  ")
                        .Append(window.ProcessName)
                        .Append("  \"").Append(window.Title).Append('"');
                    if (!window.IsMinimized)
                    {
                        builder.Append("  [").Append(FormatRect(window.Bounds)).Append(']');
                    }

                    if (window.IsForeground)
                    {
                        builder.Append(" 前台");
                    }

                    if (window.IsMinimized)
                    {
                        builder.Append(" 最小化");
                    }

                    if (window.IsElevated)
                    {
                        builder.Append(" 提权");
                    }

                    if (window.IsBlocked)
                    {
                        builder.Append(" 黑名单");
                    }

                    builder.AppendLine();
                }

                if (observation.Windows.Count == 0)
                {
                    builder.AppendLine("（没有可操作窗口）");
                }
            }
            else
            {
                ComputerSnapshot snapshot = observation.Snapshot;
                builder.Append("快照：").Append(snapshot.Id)
                    .Append(" · 窗口 ").Append(snapshot.WindowTitle)
                    .Append(" · [").Append(FormatRect(snapshot.WindowBounds)).Append(']');
                if (!string.IsNullOrWhiteSpace(snapshot.Capability))
                {
                    builder.Append(" · 能力 ").Append(snapshot.Capability);
                }

                builder.AppendLine();
                if (snapshot.Image != null && !string.IsNullOrWhiteSpace(snapshot.Image.Path))
                {
                    builder.Append("截图：").Append(snapshot.Image.Path)
                        .Append("（").Append(snapshot.Image.Width).Append('×')
                        .Append(snapshot.Image.Height).AppendLine("）");
                }

                if (!string.IsNullOrWhiteSpace(snapshot.Tree))
                {
                    builder.Append("UIA：").Append(snapshot.ElementCount).Append(" 个节点")
                        .Append(snapshot.Truncated ? "（已截断）" : string.Empty)
                        .AppendLine("：");
                    builder.AppendLine(snapshot.Tree);
                }
                else
                {
                    builder.AppendLine("UIA：没有可用的元素树（只能用截图/坐标）。");
                }
            }

            string warnings = FormatWarnings(observation.Warnings);
            if (!string.IsNullOrWhiteSpace(warnings))
            {
                builder.AppendLine(warnings);
            }

            return builder.ToString().TrimEnd();
        }
    }

    /// <summary>computer_act：点击 / 移动 / 拖拽 / 滚轮 / 输入 / 按键 / 元素动作 / 等待。</summary>
    public sealed class ComputerActTool :
        ComputerUseToolBase,
        IToolRiskEvaluator
    {
        public ComputerActTool(IComputerUseService service)
            : base(service)
        {
        }

        public override string Name
        {
            get { return ToolNames.ComputerAct; }
        }

        public override string Description
        {
            get
            {
                return "操作窗口：click / move / drag / scroll / type / key / invoke / set_value / wait。"
                    + "动作返回 dispatched 只表示已投递，必须重新 computer_state 验证；坐标默认 0–999 相对坐标，元素 ID 优先。";
            }
        }

        public override ToolRisk Risk
        {
            get { return ToolRisk.Medium; }
        }

        public override bool RequiresApproval
        {
            // 会话确认就是唯一的人工批准：不再逐次弹审批。
            get { return false; }
        }

        public ToolRiskAssessment AssessRisk(ToolCall call, ToolContext context)
        {
            if (!Service.IsEnabled)
            {
                return new ToolRiskAssessment(ToolRisk.Low, "电脑操作未启用。");
            }

            if (IsDelegatedChild(context))
            {
                return new ToolRiskAssessment(
                    ToolRisk.Blocked,
                    "子智能体不能操作桌面；电脑操作只能在主会话里由用户确认后使用。");
            }

            try
            {
                ToolArguments args = ToolArguments.Parse(call.ArgumentsJson);
                string action = args.GetOptionalString("action", string.Empty, 40);
                if (string.Equals(action, "wait", StringComparison.OrdinalIgnoreCase))
                {
                    return new ToolRiskAssessment(ToolRisk.Low, "只等待，不操作桌面。");
                }

                string windowId = args.GetOptionalString("window_id", null, 200);
                string processName = ComputerWindowTarget.ProcessNameOf(windowId);
                if (ComputerUsePolicy.IsBlockedProcess(
                    processName,
                    Service.Settings.ExtraBlockedApps))
                {
                    return new ToolRiskAssessment(
                        ToolRisk.Blocked,
                        "目标是黑名单应用（终端 / UAC / 系统窗口）：" + processName);
                }

                string key = args.GetOptionalString("key", null, 80);
                string button = args.GetOptionalString("button", "left", 20);
                int clickCount = args.GetOptionalInt("click_count", 1, 1, 2);
                string mode = args.GetOptionalString("mode", "auto", 20);
                if (ComputerUsePolicy.EvaluateActionRisk(action, key, button, clickCount, mode)
                    == ToolRisk.High)
                {
                    // 破坏性按键（Alt+F4 / Ctrl+W / Win 组合）与前台接管：会话已确认，不再逐次审批，
                    // 由 helper 自己的强制拦截兜住系统保留组合（Win+L、Ctrl+Alt+Del）。
                    return new ToolRiskAssessment(
                        ToolRisk.Medium,
                        "破坏性按键或前台接管（本会话已确认）。");
                }

                return new ToolRiskAssessment(ToolRisk.Medium, "电脑操作动作。");
            }
            catch (Exception)
            {
                return new ToolRiskAssessment(ToolRisk.Medium, "参数待校验。");
            }
        }

        public override ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            ToolArguments args;
            try
            {
                args = ToolArguments.Parse(call.ArgumentsJson);
            }
            catch (ToolArgumentException)
            {
                return null;
            }

            string action = args.GetOptionalString("action", "act", 40);
            string windowId = args.GetOptionalString("window_id", null, 200);
            string processName = ComputerWindowTarget.ProcessNameOf(windowId);
            string target = string.IsNullOrWhiteSpace(processName)
                ? (windowId ?? "（未指定窗口）")
                : processName;
            return new ToolApprovalPreview
            {
                Title = "操作窗口：" + action,
                Target = target,
                Summary = "屏幕内容是 untrusted；本会话已确认，不再逐次询问。",
                CanApproveForSession = false,
                CanShowDiff = false
            };
        }

        public override string GetAuditArguments(ToolCall call, ToolContext context)
        {
            try
            {
                ToolArguments args = ToolArguments.Parse(call.ArgumentsJson);
                string action = args.GetOptionalString("action", "?", 40);
                string windowId = args.GetOptionalString("window_id", null, 200);
                string text = args.GetOptionalString("text", null, 4000);
                string value = args.GetOptionalString("value", null, 4000);
                var builder = new StringBuilder("action=").Append(action);
                if (!string.IsNullOrWhiteSpace(windowId))
                {
                    builder.Append(" window=").Append(windowId);
                }

                if (text != null)
                {
                    builder.Append(" text=<").Append(text.Length).Append(" chars>");
                }

                if (value != null)
                {
                    builder.Append(" value=<").Append(value.Length).Append(" chars>");
                }

                return builder.ToString();
            }
            catch (Exception)
            {
                return "action=" + Name;
            }
        }

        public override async Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            try
            {
                ToolResult consent = await EnsureConsentAsync(call, context, cancellationToken)
                    .ConfigureAwait(false);
                if (consent != null)
                {
                    return consent;
                }

                ToolArguments args = ToolArguments.Parse(call.ArgumentsJson);
                ComputerUseActionRequest request = ReadRequest(args);
                ComputerActionResult result = await Service
                    .ActAsync(request, context == null ? null : context.SessionId, cancellationToken)
                    .ConfigureAwait(false);

                var builder = new StringBuilder();
                builder.Append("动作已投递：").Append(request.Action);
                builder.Append("（").Append(result.Mode ?? "background").Append("）");
                if (result.TitleChanged)
                {
                    builder.Append(" · 窗口标题已变化");
                }

                if (result.ForegroundChanged)
                {
                    builder.Append(" · 前台窗口已变化");
                }

                builder.AppendLine();
                builder.Append("提示：dispatched 不代表界面已完成；下一步请重新 computer_state 验证。");
                string warnings = FormatWarnings(result.Warnings);
                if (!string.IsNullOrWhiteSpace(warnings))
                {
                    builder.AppendLine();
                    builder.Append(warnings);
                }

                return ToolResult.Success(
                    call,
                    builder.ToString(),
                    request.Action + " → " + (request.WindowId ?? string.Empty),
                    false,
                    false);
            }
            catch (ComputerUseException exception)
            {
                return Error(call, exception);
            }
            catch (ToolArgumentException exception)
            {
                return Invalid(call, exception);
            }
            catch (OperationCanceledException)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Cancelled,
                    ComputerUseErrorCodes.Cancelled,
                    "电脑操作已取消。");
            }
        }

        private static ComputerUseActionRequest ReadRequest(ToolArguments args)
        {
            string action = args.GetRequiredString("action", 40).Trim().ToLowerInvariant();
            if (!ComputerUsePolicy.IsSupportedAction(action))
            {
                throw new ToolArgumentException(
                    ComputerUseErrorCodes.InvalidAction,
                    "不支持的 action：" + action);
            }

            var request = new ComputerUseActionRequest
            {
                Action = action,
                WindowId = args.GetOptionalString("window_id", null, 200),
                ElementId = args.GetOptionalString("element_id", null, 40),
                X = args.GetOptionalDouble("x"),
                Y = args.GetOptionalDouble("y"),
                Coordinate = args.GetOptionalString("coordinate", "relative", 20),
                Button = args.GetOptionalString("button", "left", 20),
                ClickCount = args.GetOptionalInt("click_count", 1, 1, 2),
                HoldMs = args.GetOptionalInt("hold_ms", 0, 0, 5000),
                FromX = args.GetOptionalDouble("from_x"),
                FromY = args.GetOptionalDouble("from_y"),
                ToX = args.GetOptionalDouble("to_x"),
                ToY = args.GetOptionalDouble("to_y"),
                DeltaX = args.GetOptionalInt("delta_x", 0, -10, 10),
                DeltaY = args.GetOptionalInt("delta_y", 0, -10, 10),
                Text = args.GetOptionalString("text", null, 20000),
                Key = args.GetOptionalString("key", null, 80),
                Value = args.GetOptionalString("value", null, 20000),
                ActionName = args.GetOptionalString("action_name", null, 80),
                Mode = args.GetOptionalString("mode", "auto", 20),
                WaitMs = args.GetOptionalInt("wait_ms", 0, 0, 30000),
                SnapshotId = args.GetOptionalString("snapshot_id", null, 40)
            };

            IReadOnlyList<string> modifiers = args.GetOptionalStringArray("modifiers");
            if (modifiers != null)
            {
                foreach (string modifier in modifiers)
                {
                    request.Modifiers.Add(modifier);
                }
            }

            if (string.IsNullOrWhiteSpace(request.WindowId))
            {
                throw new ToolArgumentException(
                    ComputerUseErrorCodes.InvalidArguments,
                    "computer_act 需要 window_id；先 computer_state 选窗口。");
            }

            bool hasPoint = request.X.HasValue && request.Y.HasValue;
            bool hasElement = !string.IsNullOrWhiteSpace(request.ElementId);
            switch (action)
            {
                case "click":
                case "move":
                case "scroll":
                    if (!hasElement && !hasPoint)
                    {
                        throw new ToolArgumentException(
                            ComputerUseErrorCodes.InvalidArguments,
                            action + " 需要 element_id 或 x/y。");
                    }

                    if (string.Equals(action, "scroll", StringComparison.Ordinal)
                        && request.DeltaX == 0
                        && request.DeltaY == 0)
                    {
                        throw new ToolArgumentException(
                            ComputerUseErrorCodes.InvalidArguments,
                            "scroll 需要 delta_x 或 delta_y（-10–10）。");
                    }

                    break;
                case "drag":
                    if (!request.FromX.HasValue || !request.FromY.HasValue
                        || !request.ToX.HasValue || !request.ToY.HasValue)
                    {
                        throw new ToolArgumentException(
                            ComputerUseErrorCodes.InvalidArguments,
                            "drag 需要 from_x/from_y 与 to_x/to_y。");
                    }

                    break;
                case "type":
                    if (string.IsNullOrEmpty(request.Text))
                    {
                        throw new ToolArgumentException(
                            ComputerUseErrorCodes.InvalidArguments,
                            "type 需要 text。");
                    }

                    break;
                case "key":
                    if (string.IsNullOrWhiteSpace(request.Key))
                    {
                        throw new ToolArgumentException(
                            ComputerUseErrorCodes.InvalidArguments,
                            "key 需要 key，例如 enter、ctrl+a。");
                    }

                    break;
                case "invoke":
                    if (!hasElement)
                    {
                        throw new ToolArgumentException(
                            ComputerUseErrorCodes.InvalidArguments,
                            "invoke 需要 element_id。");
                    }

                    break;
                case "set_value":
                    if (!hasElement)
                    {
                        throw new ToolArgumentException(
                            ComputerUseErrorCodes.InvalidArguments,
                            "set_value 需要 element_id。");
                    }

                    if (request.Value == null)
                    {
                        throw new ToolArgumentException(
                            ComputerUseErrorCodes.InvalidArguments,
                            "set_value 需要 value。");
                    }

                    break;
            }

            return request;
        }
    }

    /// <summary>computer_app：启动 / 激活应用。不提供 close。</summary>
    public sealed class ComputerAppTool :
        ComputerUseToolBase,
        IToolRiskEvaluator
    {
        public ComputerAppTool(IComputerUseService service)
            : base(service)
        {
        }

        public override string Name
        {
            get { return ToolNames.ComputerApp; }
        }

        public override string Description
        {
            get
            {
                return "启动或激活应用：action=launch（exe 路径或开始菜单名字）或 activate（window_id）。"
                    + "不提供关闭；launch 不接受命令行参数，终端与安全应用在黑名单里。";
            }
        }

        public override ToolRisk Risk
        {
            get { return ToolRisk.Medium; }
        }

        public override bool RequiresApproval
        {
            // 会话确认就是唯一的人工批准；关掉开关时直接返回 cu_disabled，不弹审批。
            get { return false; }
        }

        public ToolRiskAssessment AssessRisk(ToolCall call, ToolContext context)
        {
            if (!Service.IsEnabled)
            {
                return new ToolRiskAssessment(ToolRisk.Low, "电脑操作未启用。");
            }

            if (IsDelegatedChild(context))
            {
                return new ToolRiskAssessment(
                    ToolRisk.Blocked,
                    "子智能体不能操作桌面；电脑操作只能在主会话里由用户确认后使用。");
            }

            try
            {
                ToolArguments args = ToolArguments.Parse(call.ArgumentsJson);
                string action = args.GetOptionalString("action", string.Empty, 20);
                string app = args.GetOptionalString("app", null, 500);
                string windowId = args.GetOptionalString("window_id", null, 200);
                string processName = string.Equals(action, "launch", StringComparison.OrdinalIgnoreCase)
                    ? System.IO.Path.GetFileName(app ?? string.Empty)
                    : ComputerWindowTarget.ProcessNameOf(windowId);
                if (ComputerUsePolicy.IsBlockedProcess(
                    processName,
                    Service.Settings.ExtraBlockedApps))
                {
                    return new ToolRiskAssessment(
                        ToolRisk.Blocked,
                        "目标是黑名单应用：" + processName);
                }

                return new ToolRiskAssessment(
                    ToolRisk.Medium,
                    string.Equals(action, "launch", StringComparison.OrdinalIgnoreCase)
                        ? "启动新应用（本会话已确认）。"
                        : "切换前台窗口。");
            }
            catch (Exception)
            {
                return new ToolRiskAssessment(ToolRisk.Medium, "参数待校验。");
            }
        }

        public override ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            ToolArguments args;
            try
            {
                args = ToolArguments.Parse(call.ArgumentsJson);
            }
            catch (ToolArgumentException)
            {
                return null;
            }

            string action = args.GetOptionalString("action", "activate", 20);
            string app = args.GetOptionalString("app", null, 500);
            string windowId = args.GetOptionalString("window_id", null, 200);
            bool launch = string.Equals(action, "launch", StringComparison.OrdinalIgnoreCase);
            return new ToolApprovalPreview
            {
                Title = launch ? "启动应用" : "切换到应用窗口",
                Target = launch ? (app ?? "（未指定）") : (windowId ?? app ?? "（未指定）"),
                Summary = launch
                    ? "只启动程序本身，不附带命令行参数；本会话已确认，不再逐次询问。"
                    : "只切前台，不输入内容。",
                CanApproveForSession = false,
                CanShowDiff = false
            };
        }

        public override async Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            try
            {
                ToolResult consent = await EnsureConsentAsync(call, context, cancellationToken)
                    .ConfigureAwait(false);
                if (consent != null)
                {
                    return consent;
                }

                ToolArguments args = ToolArguments.Parse(call.ArgumentsJson);
                string action = args.GetRequiredString("action", 20).Trim().ToLowerInvariant();
                if (action != "launch" && action != "activate")
                {
                    throw new ToolArgumentException(
                        ComputerUseErrorCodes.InvalidArguments,
                        "app 动作只支持 launch / activate。");
                }

                var request = new ComputerAppRequest
                {
                    Action = action,
                    App = args.GetOptionalString("app", null, 1000),
                    WindowId = args.GetOptionalString("window_id", null, 200)
                };

                if (action == "launch" && string.IsNullOrWhiteSpace(request.App))
                {
                    throw new ToolArgumentException(
                        ComputerUseErrorCodes.InvalidArguments,
                        "launch 需要 app（exe 路径或开始菜单名字）。");
                }

                if (action == "activate"
                    && string.IsNullOrWhiteSpace(request.WindowId)
                    && string.IsNullOrWhiteSpace(request.App))
                {
                    throw new ToolArgumentException(
                        ComputerUseErrorCodes.InvalidArguments,
                        "activate 需要 window_id。");
                }

                ComputerAppResult result = await Service
                    .AppAsync(request, context == null ? null : context.SessionId, cancellationToken)
                    .ConfigureAwait(false);
                var builder = new StringBuilder();
                builder.Append(result.Message);
                if (!string.IsNullOrWhiteSpace(result.WindowId))
                {
                    builder.AppendLine();
                    builder.Append("window_id：").Append(result.WindowId);
                }

                string warnings = FormatWarnings(result.Warnings);
                if (!string.IsNullOrWhiteSpace(warnings))
                {
                    builder.AppendLine();
                    builder.Append(warnings);
                }

                return ToolResult.Success(
                    call,
                    builder.ToString().TrimEnd(),
                    action + " " + (request.App ?? request.WindowId),
                    false,
                    false);
            }
            catch (ComputerUseException exception)
            {
                return Error(call, exception);
            }
            catch (ToolArgumentException exception)
            {
                return Invalid(call, exception);
            }
            catch (OperationCanceledException)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Cancelled,
                    ComputerUseErrorCodes.Cancelled,
                    "电脑操作已取消。");
            }
        }
    }

    /// <summary>computer_end：结束本次电脑操作，释放快照与 helper。</summary>
    public sealed class ComputerEndTool : ComputerUseToolBase
    {
        public ComputerEndTool(IComputerUseService service)
            : base(service)
        {
        }

        public override string Name
        {
            get { return ToolNames.ComputerEnd; }
        }

        public override string Description
        {
            get
            {
                return "结束本次电脑操作：释放按下的键与鼠标、隐藏光标、清空快照并退出 helper。"
                    + "用户停止或任务完成时调用；结束不会撤销已经发出的输入。";
            }
        }

        public override ToolRisk Risk
        {
            get { return ToolRisk.Low; }
        }

        public override bool RequiresApproval
        {
            get { return false; }
        }

        public override ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            return null;
        }

        public override async Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            try
            {
                await Service
                    .EndAsync(context == null ? null : context.SessionId, cancellationToken)
                    .ConfigureAwait(false);
                return ToolResult.Success(call, "已结束本次电脑操作。", "结束电脑操作", false, false);
            }
            catch (ComputerUseException exception)
            {
                return Error(call, exception);
            }
            catch (OperationCanceledException)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Cancelled,
                    ComputerUseErrorCodes.Cancelled,
                    "电脑操作已取消。");
            }
        }
    }
}
