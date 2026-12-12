using System;
using System.Collections.Generic;
using System.Globalization;

namespace MiaoWu.Core.ComputerUse
{
    /// <summary>
    /// 电脑操作（computer use）的错误码。与 docs/01 §17 的模型契约一致：
    /// 错误码是协议的一部分，工具结果里同时给中文说明与下一步建议。
    /// </summary>
    public static class ComputerUseErrorCodes
    {
        public const string Disabled = "cu_disabled";
        public const string NoConsent = "cu_no_consent";
        public const string WindowGone = "cu_window_gone";
        public const string StaleSnapshot = "cu_stale_snapshot";
        public const string StaleElement = "cu_stale_element";
        public const string ScreenshotRequired = "cu_screenshot_required";
        public const string WindowChanged = "cu_window_changed";
        public const string SecureDesktop = "cu_secure_desktop";
        public const string SessionLocked = "cu_session_locked";
        public const string UipiBlocked = "cu_uipi_blocked";
        public const string BackgroundIgnored = "cu_background_ignored";
        public const string ForegroundDenied = "cu_foreground_denied";
        public const string Unsupported = "cu_unsupported";
        public const string CaptureDenied = "cu_capture_denied";
        public const string ImageUnsupported = "cu_image_unsupported";
        public const string Busy = "cu_busy";
        public const string HelperLost = "cu_helper_lost";
        public const string HelperMissing = "cu_helper_missing";
        public const string Timeout = "cu_timeout";
        public const string Cancelled = "cu_cancelled";
        public const string InvalidAction = "cu_invalid_action";
        public const string InvalidArguments = "cu_invalid_arguments";
        public const string PasswordBlocked = "cu_password_blocked";
        public const string BlockedApp = "cu_blocked_app";
        public const string Paused = "cu_paused";

        /// <summary>给模型看的下一步建议；未知错误码返回空串。</summary>
        public static string Guidance(string code)
        {
            switch ((code ?? string.Empty).Trim())
            {
                case Disabled:
                    return "请用户先在设置里打开电脑操作（config.json 的 agent.computerUse.enabled），不要反复调用。";
                case NoConsent:
                    return "本会话还没有允许操作桌面；请用户点「允许本会话」后再试，不要反复调用。";
                case WindowGone:
                    return "窗口已关闭；重新 computer_state 列出窗口，不要沿用旧 id。";
                case StaleSnapshot:
                case StaleElement:
                    return "快照或元素 id 已过期；重新 computer_state 观察，不要猜 id。";
                case ScreenshotRequired:
                    return "先 computer_state 截一张图，再做基于截图坐标的动作。";
                case WindowChanged:
                    return "窗口尺寸变了；重新观察并重新截图。";
                case SecureDesktop:
                case SessionLocked:
                    return "当前是安全桌面或锁屏；停止操作，请用户手动处理。";
                case UipiBlocked:
                    return "目标窗口权限比 MiaoWu 高，不能操作；说明需要管理员权限，不要重试。";
                case BackgroundIgnored:
                    return "后台消息可能被该应用忽略；可以考虑请用户批准前台模式，或改用 UIA 元素动作。";
                case ForegroundDenied:
                    return "前台切换失败；请用户先点一下目标窗口，或改用后台模式。";
                case Unsupported:
                    return "该应用/窗口不支持自动化（游戏、DRM、独占全屏等）；说明限制，不要重试。";
                case CaptureDenied:
                    return "窗口截图被系统拒绝或全黑；只能按元素文本操作，或让用户手动看一眼。";
                case ImageUnsupported:
                    return "当前模型不支持图片；只用 UIA 文本推进，不要反复截图。";
                case Busy:
                    return "另一个会话正在操作桌面；等它结束或先用 computer_end 释放。";
                case HelperLost:
                case HelperMissing:
                    return "桌面 helper 不可用；请用户重新打开电脑操作或重启应用，然后重新观察。";
                case Timeout:
                    return "操作超时；重新观察当前状态，不要重放已经发出的输入。";
                case Cancelled:
                    return "用户停止了电脑操作；立即停止，不要继续调用。";
                case InvalidAction:
                case InvalidArguments:
                    return "检查参数（action、window_id、element_id、坐标）后重试一次。";
                case PasswordBlocked:
                    return "目标是密码框；不要读取或输入密码，请用户自己操作。";
                case BlockedApp:
                    return "该应用在黑名单里（终端、UAC、系统安全窗口等）；改用 pwsh 或请用户手动操作。";
                case Paused:
                    return "用户接管了桌面；等用户点「继续」，然后重新 computer_state，不要重放旧动作。";
                default:
                    return string.Empty;
            }
        }
    }

    /// <summary>屏幕/窗口矩形，单位是物理像素；允许负坐标（副屏在主屏左侧或上方）。</summary>
    public sealed class ComputerRect
    {
        public int Left { get; set; }

        public int Top { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public int Right
        {
            get { return Left + Width; }
        }

        public int Bottom
        {
            get { return Top + Height; }
        }

        public int CenterX
        {
            get { return Left + Width / 2; }
        }

        public int CenterY
        {
            get { return Top + Height / 2; }
        }

        public override string ToString()
        {
            return Left.ToString(CultureInfo.InvariantCulture) + ","
                + Top.ToString(CultureInfo.InvariantCulture) + " "
                + Width.ToString(CultureInfo.InvariantCulture) + "x"
                + Height.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>桌面状态：是否锁屏、是否在安全桌面、当前会话 ID。</summary>
    public sealed class ComputerDesktopState
    {
        public bool Locked { get; set; }

        public bool Secure { get; set; }

        public int SessionId { get; set; }

        /// <summary>当前输入桌面名（正常是 <c>Default</c>）。</summary>
        public string DesktopName { get; set; }

        public static ComputerDesktopState Normal()
        {
            return new ComputerDesktopState { DesktopName = "Default" };
        }
    }

    /// <summary>
    /// 一个可操作窗口。ID 由 <see cref="ComputerUsePolicy.BuildWindowId"/> 生成，
    /// 同时带 HWND 与进程启动时间，避免 HWND 复用；对模型来说它是不透明字符串。
    /// </summary>
    public sealed class ComputerWindowInfo
    {
        public string Id { get; set; }

        public string ProcessName { get; set; }

        public string ExecutablePath { get; set; }

        public int ProcessId { get; set; }

        public string Title { get; set; }

        public string ClassName { get; set; }

        public ComputerRect Bounds { get; set; }

        public ComputerRect ClientBounds { get; set; }

        public bool IsVisible { get; set; }

        public bool IsMinimized { get; set; }

        public bool IsForeground { get; set; }

        public bool IsElevated { get; set; }

        public bool IsBlocked { get; set; }

        /// <summary>能力档案：<c>uia_rich</c> / <c>uia_partial</c> / <c>vision_only</c> / <c>blocked</c>。</summary>
        public string Capability { get; set; }
    }

    /// <summary>一次观察请求（computer_state 的参数）。</summary>
    public sealed class ComputerObserveRequest
    {
        /// <summary>为空表示只列窗口；给出时观察该窗口。</summary>
        public string WindowId { get; set; }

        public bool IncludeScreenshot { get; set; }

        public bool IncludeTree { get; set; }

        public int MaxElements { get; set; }

        public int MaxDepth { get; set; }

        public bool FullScreen { get; set; }

        public bool IncludeMenus { get; set; }

        public ComputerObserveRequest()
        {
            IncludeScreenshot = true;
            IncludeTree = true;
            MaxElements = 400;
            MaxDepth = 10;
        }
    }

    /// <summary>一张截图的位置与尺寸；图片字节不进入 JSONL / 审计。</summary>
    public sealed class ComputerImageInfo
    {
        public string Path { get; set; }

        public string MimeType { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public string Sha256 { get; set; }
    }

    /// <summary>一次窗口快照：几何、截图、UIA 文本与失效信息。</summary>
    public sealed class ComputerSnapshot
    {
        public string Id { get; set; }

        public string WindowId { get; set; }

        public string WindowTitle { get; set; }

        public ComputerRect WindowBounds { get; set; }

        public ComputerRect ClientBounds { get; set; }

        public ComputerImageInfo Image { get; set; }

        /// <summary>紧凑文本形式的 UIA 树；没有 UIA 时为空。</summary>
        public string Tree { get; set; }

        /// <summary>本次快照的能力档案：uia_rich / uia_partial / vision_only。</summary>
        public string Capability { get; set; }

        public int ElementCount { get; set; }

        public bool Truncated { get; set; }

        public List<string> Warnings { get; set; }

        public ComputerSnapshot()
        {
            Warnings = new List<string>();
        }
    }

    /// <summary>一次观察的结果：桌面状态 + 窗口列表 +（可选）窗口快照。</summary>
    public sealed class ComputerObservation
    {
        public ComputerDesktopState Desktop { get; set; }

        public string ActiveWindowId { get; set; }

        public List<ComputerWindowInfo> Windows { get; set; }

        public ComputerSnapshot Snapshot { get; set; }

        public List<string> Warnings { get; set; }

        public ComputerObservation()
        {
            Windows = new List<ComputerWindowInfo>();
            Warnings = new List<string>();
        }
    }

    /// <summary>一次输入/元素动作。字段与 computer_act 的 JSON Schema 一一对应。</summary>
    public sealed class ComputerUseActionRequest
    {
        public string Action { get; set; }

        public string WindowId { get; set; }

        public string ElementId { get; set; }

        public double? X { get; set; }

        public double? Y { get; set; }

        /// <summary>relative（0–999）/ screenshot / screen；默认 relative。</summary>
        public string Coordinate { get; set; }

        public string Button { get; set; }

        public int ClickCount { get; set; }

        public int HoldMs { get; set; }

        public List<string> Modifiers { get; set; }

        public double? FromX { get; set; }

        public double? FromY { get; set; }

        public double? ToX { get; set; }

        public double? ToY { get; set; }

        public int DeltaX { get; set; }

        public int DeltaY { get; set; }

        public string Text { get; set; }

        public string Key { get; set; }

        public string Value { get; set; }

        public string ActionName { get; set; }

        /// <summary>auto / background / foreground；默认 auto（当前按后台处理）。</summary>
        public string Mode { get; set; }

        public int WaitMs { get; set; }

        public string SnapshotId { get; set; }

        public ComputerUseActionRequest()
        {
            ClickCount = 1;
            Coordinate = "relative";
            Button = "left";
            Modifiers = new List<string>();
        }
    }

    /// <summary>一次动作的结果。dispatched 只表示“已投递”，不代表界面已经完成。</summary>
    public sealed class ComputerActionResult
    {
        public bool Dispatched { get; set; }

        /// <summary>background / foreground。</summary>
        public string Mode { get; set; }

        public bool ForegroundChanged { get; set; }

        public string ActiveWindowId { get; set; }

        public string SnapshotId { get; set; }

        public List<string> Warnings { get; set; }

        /// <summary>动作前后的窗口标题是否变化，供模型判断后台消息是否生效。</summary>
        public bool TitleChanged { get; set; }

        /// <summary>动作落点的屏幕坐标（物理像素）；UI 用它摆放虚拟光标。</summary>
        public int? CursorX { get; set; }

        public int? CursorY { get; set; }

        public ComputerActionResult()
        {
            Warnings = new List<string>();
        }
    }

    /// <summary>启动 / 激活应用。</summary>
    public sealed class ComputerAppRequest
    {
        /// <summary>launch / activate。</summary>
        public string Action { get; set; }

        /// <summary>launch：exe 路径或开始菜单里的名字；activate：window_id。</summary>
        public string App { get; set; }

        public string WindowId { get; set; }
    }

    public sealed class ComputerAppResult
    {
        public string WindowId { get; set; }

        public string ProcessName { get; set; }

        public int ProcessId { get; set; }

        public string Message { get; set; }

        public List<string> Warnings { get; set; }

        public ComputerAppResult()
        {
            Warnings = new List<string>();
        }
    }

    /// <summary>helper 或服务返回的结构化错误；工具把它翻译成 ToolResult。</summary>
    public sealed class ComputerUseException : Exception
    {
        public ComputerUseException(string code, string message)
            : base(message ?? string.Empty)
        {
            Code = string.IsNullOrWhiteSpace(code) ? ComputerUseErrorCodes.HelperLost : code;
        }

        public string Code { get; }
    }
}
