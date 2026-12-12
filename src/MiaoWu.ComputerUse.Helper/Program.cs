using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text;
using MiaoWu.Core.ComputerUse;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.ComputerUse.Helper
{
    /// <summary>
    /// 电脑操作 helper：单进程、单线程（STA）处理主进程通过 stdin/stdout 发来的 JSON 行请求。
    /// 一次只处理一个请求，保证桌面输入严格串行；UIA 卡死时由主进程超时并杀掉本进程。
    /// 协议：每行一个 JSON 对象 <c>{id, method, params}</c>，响应 <c>{id, ok, result|error}</c>。
    /// </summary>
    internal static class Program
    {
        private const int ProtocolVersion = 1;

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                Console.OutputEncoding = new UTF8Encoding(false);
                Console.InputEncoding = new UTF8Encoding(false);
            }
            catch (Exception)
            {
            }

            try
            {
                Win32.SetProcessDPIAware();
            }
            catch (Exception)
            {
            }

            if (args != null && args.Length > 0 && string.Equals(args[0], "--doctor", StringComparison.OrdinalIgnoreCase))
            {
                return RunDoctor();
            }

            string line;
            while ((line = Console.In.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                string id = null;
                bool shouldExit = false;
                string response;
                try
                {
                    JsonValue request = JsonParser.Parse(line);
                    id = Text(request, "id");
                    string method = Text(request, "method");
                    JsonValue parameters = request == null ? null : request.Get("params");
                    JsonValue result = Dispatch(method, parameters, ref shouldExit);
                    response = Success(id, result);
                }
                catch (ComputerUseException exception)
                {
                    response = Failure(id, exception.Code, exception.Message);
                }
                catch (Exception exception)
                {
                    response = Failure(
                        id,
                        ComputerUseErrorCodes.Unsupported,
                        "helper 内部错误：" + exception.Message);
                }

                Console.Out.WriteLine(response);
                Console.Out.Flush();
                if (shouldExit)
                {
                    break;
                }
            }

            return 0;
        }

        private static int RunDoctor()
        {
            var builder = new StringBuilder();
            builder.Append('{');
            Append(builder, "ok", JsonValue.From(true));
            builder.Append(',');
            Append(builder, "hello", Hello());
            try
            {
                ComputerDesktopState desktop = DesktopSession.Probe();
                builder.Append(",\"desktop\":").Append(JsonWriter.Write(DesktopJson(desktop)));
                IntPtr foreground;
                List<ComputerWindowInfo> windows = WindowEnumerator.Enumerate(new ComputerUseSettings(), out foreground);
                builder.Append(",\"windows\":").Append(windows.Count.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception exception)
            {
                builder.Append(",\"error\":").Append(JsonValue.From(exception.Message));
            }

            builder.Append('}');
            Console.Out.WriteLine(builder.ToString());
            return 0;
        }

        private static JsonValue Dispatch(string method, JsonValue parameters, ref bool shouldExit)
        {
            switch ((method ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "hello":
                    return Hello();
                case "state":
                    return State(parameters);
                case "act":
                    return Act(parameters);
                case "app":
                    return App(parameters);
                case "end":
                    shouldExit = true;
                    End();
                    return JsonValue.NewObject();
                default:
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.InvalidArguments,
                        "未知 method：" + method);
            }
        }

        private static void End()
        {
            UiaSnapshotService.Clear();
            SnapshotStore.Clear();
        }

        private static JsonValue Hello()
        {
            int left = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
            int top = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
            int width = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
            int height = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);
            int dpi = 96;
            try
            {
                using (Graphics graphics = Graphics.FromHwnd(IntPtr.Zero))
                {
                    dpi = (int)Math.Round(graphics.DpiX);
                }
            }
            catch (Exception)
            {
            }

            JsonValue result = JsonValue.NewObject();
            result["protocol"] = JsonValue.From(ProtocolVersion);
            result["os"] = JsonValue.From(Environment.OSVersion.VersionString);
            result["arch"] = JsonValue.From(IntPtr.Size == 8 ? "x64" : "x86");
            result["dpi"] = JsonValue.From(dpi);
            result["session"] = JsonValue.From(DesktopSession.CurrentSessionId());
            result["pid"] = JsonValue.From((int)Win32.GetCurrentProcessId());
            result["screen"] = RectJson(new ComputerRect { Left = left, Top = top, Width = width, Height = height });
            result["version"] = JsonValue.From(typeof(Program).Assembly.GetName().Version.ToString());
            return result;
        }

        private static JsonValue State(JsonValue parameters)
        {
            ComputerDesktopState desktop = DesktopSession.Probe();
            if (desktop.Secure)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.SecureDesktop,
                    "当前不是普通桌面（桌面名：" + desktop.DesktopName + "），不能在安全桌面上观察或操作。");
            }

            if (desktop.Locked)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.SessionLocked,
                    "当前会话已锁屏；请先解锁。");
            }

            var settings = ReadSettings(parameters);
            string windowId = Text(parameters, "windowId");
            var observation = new ComputerObservation { Desktop = desktop };

            if (string.IsNullOrWhiteSpace(windowId))
            {
                IntPtr foreground;
                observation.Windows = WindowEnumerator.Enumerate(settings, out foreground);
                observation.ActiveWindowId = FindWindowId(foreground);
                if (Bool(parameters, "fullScreen", false))
                {
                    var fullSnapshot = new ComputerSnapshot
                    {
                        Id = UiaSnapshotService.NextSnapshotId(),
                        WindowId = string.Empty,
                        WindowTitle = "整个屏幕"
                    };
                    string fullImagePath = Text(parameters, "imagePath");
                    fullSnapshot.Image = ScreenCapture.CaptureScreen(
                        fullImagePath,
                        Int(parameters, "imageLongEdge", 1280),
                        fullSnapshot.Warnings);
                    if (fullSnapshot.Image != null)
                    {
                        ComputerRect screen = VirtualScreen();
                        fullSnapshot.WindowBounds = screen;
                        fullSnapshot.ClientBounds = screen;
                        SnapshotStore.Remember(
                            fullSnapshot.Id,
                            string.Empty,
                            screen,
                            fullSnapshot.Image.Width,
                            fullSnapshot.Image.Height,
                            screen);
                    }

                    observation.Snapshot = fullSnapshot;
                }

                return ObservationJson(observation);
            }

            ComputerWindowInfo window;
            IntPtr hwnd = WindowEnumerator.ResolveWindow(windowId, out window, settings);
            if (hwnd == IntPtr.Zero || window == null)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.WindowGone,
                    "窗口已关闭或 id 已失效；重新列窗口。");
            }

            if (window.IsBlocked)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.BlockedApp,
                    "该应用在黑名单里：" + window.ProcessName);
            }

            bool includeScreenshot = Bool(parameters, "includeScreenshot", true);
            bool includeTree = Bool(parameters, "includeTree", true);
            bool fullScreen = Bool(parameters, "fullScreen", false);
            int maxElements = Int(parameters, "maxElements", 400);
            int maxDepth = Int(parameters, "maxDepth", 10);
            bool includeMenus = Bool(parameters, "includeMenus", false);
            string imagePath = Text(parameters, "imagePath");
            int longEdge = Int(parameters, "imageLongEdge", 1280);

            var snapshot = new ComputerSnapshot
            {
                WindowId = window.Id,
                WindowTitle = window.Title,
                WindowBounds = window.Bounds,
                ClientBounds = window.ClientBounds
            };

            // 先读树，拿到密码框矩形，截图时打码；再截图。
            UiaSnapshotResult tree = null;
            if (includeTree)
            {
                tree = UiaSnapshotService.Capture(
                    hwnd,
                    window.Id,
                    null,
                    maxElements,
                    maxDepth,
                    includeMenus);

                // UIA 读不到树（含只剩一个根节点）时退回 MSAA：旧版 Win32 / Qt / MFC
                // 应用通常仍能给出名称、角色与位置。MSAA 只读，不提供元素动作。
                if (tree.ElementCount <= 1)
                {
                    UiaSnapshotResult msaa = MsaaSnapshotService.Capture(
                        hwnd,
                        window.Id,
                        maxElements,
                        maxDepth);
                    if (msaa.ElementCount > 0)
                    {
                        tree = msaa;
                        snapshot.Warnings.Add(
                            "UIA 不可用，已回退 MSAA（只读名称/角色/位置，元素动作改用坐标）。");
                    }
                    else
                    {
                        snapshot.Warnings.Add("uia_unavailable：该窗口没有可用的 UIA / MSAA 树，只能用截图。");
                    }
                }

                snapshot.Id = tree.SnapshotId;
                snapshot.Tree = tree.Tree;
                snapshot.ElementCount = tree.ElementCount;
                snapshot.Truncated = tree.Truncated;
                snapshot.Capability = tree.Capability;
                if (tree.Warnings != null)
                {
                    snapshot.Warnings.AddRange(tree.Warnings);
                }
            }
            else
            {
                snapshot.Id = UiaSnapshotService.NextSnapshotId();
                snapshot.Capability = window.Capability;
            }

            if (includeScreenshot)
            {
                ComputerRect captureBounds = window.Bounds;
                if (fullScreen)
                {
                    captureBounds = VirtualScreen();
                }

                string resolvedPath = ScenePath(imagePath, window.Id);
                IList<ComputerRect> redactions = tree == null ? null : tree.PasswordBounds;
                if (tree == null && includeScreenshot)
                {
                    snapshot.Warnings.Add(
                        "未读取 UIA 树，本次截图没有做密码框打码；不要用它查看含密码的界面。");
                }

                snapshot.Image = fullScreen
                    ? ScreenCapture.CaptureScreen(resolvedPath, longEdge, snapshot.Warnings, redactions)
                    : ScreenCapture.CaptureWindow(
                        hwnd,
                        captureBounds,
                        resolvedPath,
                        longEdge,
                        snapshot.Warnings,
                        redactions);
            }

            if (snapshot.Image != null)
            {
                ComputerRect captureBounds = fullScreen ? VirtualScreen() : window.Bounds;
                SnapshotStore.Remember(
                    snapshot.Id,
                    window.Id,
                    captureBounds,
                    snapshot.Image.Width,
                    snapshot.Image.Height,
                    window.Bounds);
            }

            observation.Snapshot = snapshot;
            observation.ActiveWindowId = FindWindowId(Win32.GetForegroundWindow());
            return ObservationJson(observation);
        }

        private static JsonValue Act(JsonValue parameters)
        {
            ComputerDesktopState desktop = DesktopSession.Probe();
            if (desktop.Secure)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.SecureDesktop,
                    "当前不是普通桌面（桌面名：" + desktop.DesktopName + "），不能在安全桌面上操作。");
            }

            if (desktop.Locked)
            {
                throw new ComputerUseException(ComputerUseErrorCodes.SessionLocked, "当前会话已锁屏；请先解锁。");
            }

            var settings = ReadSettings(parameters);
            string windowId = Text(parameters, "windowId");
            if (string.IsNullOrWhiteSpace(windowId))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidArguments,
                    "computer_act 需要 window_id；先 computer_state 选窗口。");
            }

            ComputerWindowInfo window;
            IntPtr hwnd = WindowEnumerator.ResolveWindow(windowId, out window, settings);
            if (hwnd == IntPtr.Zero || window == null)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.WindowGone,
                    "窗口已关闭或 id 已失效；重新 computer_state。");
            }

            if (window.IsBlocked)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.BlockedApp,
                    "该应用在黑名单里（终端 / UAC / 系统窗口）：" + window.ProcessName);
            }

            if (window.IsElevated)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.UipiBlocked,
                    "目标窗口权限比 MiaoWu 高（UIPI），不能操作；不要尝试提权。");
            }

            var request = ReadAction(parameters);
            string requestedMode = string.IsNullOrWhiteSpace(request.Mode) ? "auto" : request.Mode.Trim();
            if (string.Equals(requestedMode, "foreground", StringComparison.OrdinalIgnoreCase))
            {
                if (!settings.AllowsForeground)
                {
                    // 设置对象在这里只是占位；真正的设置由主进程写进 params.allowForeground。
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.ForegroundDenied,
                        "前台动作需要用户先把输入模式改成“前台操作”；当前只允许后台操作。");
                }

                request.Mode = "foreground";
            }
            else
            {
                request.Mode = "background";
            }

            string beforeTitle = window.Title;
            IntPtr beforeForeground = Win32.GetForegroundWindow();
            var result = InputDispatcher.Execute(request, hwnd, window, settings);
            result.SnapshotId = request.SnapshotId;
            result.ActiveWindowId = FindWindowId(Win32.GetForegroundWindow());
            result.ForegroundChanged = beforeForeground != Win32.GetForegroundWindow();

            string afterTitle = Win32.GetWindowTitle(hwnd);
            result.TitleChanged = !string.Equals(beforeTitle, afterTitle, StringComparison.Ordinal);
            if (string.Equals(result.Mode, "background", StringComparison.Ordinal)
                && !result.TitleChanged
                && (string.Equals(request.Action, "click", StringComparison.Ordinal)
                    || string.Equals(request.Action, "type", StringComparison.Ordinal)
                    || string.Equals(request.Action, "key", StringComparison.Ordinal)))
            {
                result.Warnings.Add(
                    "后台消息已投递，但窗口标题没有变化；如果界面没反应，应用可能忽略合成消息（cu_background_ignored）。");
            }

            return ActionJson(result);
        }

        private static JsonValue App(JsonValue parameters)
        {
            var settings = ReadSettings(parameters);
            string action = Text(parameters, "action");
            if (string.Equals(action, "launch", StringComparison.OrdinalIgnoreCase))
            {
                ComputerAppResult launched = AppLauncher.Launch(Text(parameters, "app"), settings);
                return AppJson(launched);
            }

            if (string.Equals(action, "activate", StringComparison.OrdinalIgnoreCase))
            {
                string windowId = Text(parameters, "windowId");
                if (string.IsNullOrWhiteSpace(windowId))
                {
                    windowId = Text(parameters, "app");
                }

                ComputerWindowInfo window;
                IntPtr hwnd = WindowEnumerator.ResolveWindow(windowId, out window, settings);
                if (hwnd == IntPtr.Zero || window == null)
                {
                    throw new ComputerUseException(ComputerUseErrorCodes.WindowGone, "窗口已关闭。");
                }

                if (window.IsBlocked)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.BlockedApp,
                        "该应用在黑名单里：" + window.ProcessName);
                }

                if (window.IsElevated)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.UipiBlocked,
                        "目标窗口权限比 MiaoWu 高，不能激活；不要尝试提权。");
                }

                return AppJson(AppLauncher.Activate(hwnd, window));
            }

            throw new ComputerUseException(
                ComputerUseErrorCodes.InvalidArguments,
                "app 动作只支持 launch / activate。");
        }

        /// <summary>主进程把当前设置随请求传进来；helper 不读 config.json，避免两套配置。</summary>
        private static ComputerUseSettings ReadSettings(JsonValue parameters)
        {
            var settings = new ComputerUseSettings
            {
                InputMode = Text(parameters, "inputMode") ?? ComputerUseSettings.Background,
                ScreenshotLongEdge = Int(parameters, "imageLongEdge", 1280),
                IncludeScreenshotByDefault = Bool(parameters, "includeScreenshotByDefault", true),
                ExtraBlockedApps = new List<string>()
            };

            JsonValue blocked = parameters == null ? null : parameters.Get("blockedApps");
            if (blocked != null && blocked.Kind == JsonKind.Array)
            {
                foreach (JsonValue item in blocked.Items)
                {
                    if (item != null && item.Kind == JsonKind.String
                        && !string.IsNullOrWhiteSpace(item.AsString()))
                    {
                        settings.ExtraBlockedApps.Add(item.AsString());
                    }
                }
            }

            return settings;
        }

        private static ComputerUseActionRequest ReadAction(JsonValue parameters)
        {
            var request = new ComputerUseActionRequest
            {
                Action = Text(parameters, "action"),
                WindowId = Text(parameters, "windowId"),
                ElementId = Text(parameters, "elementId"),
                X = Number(parameters, "x"),
                Y = Number(parameters, "y"),
                Coordinate = Text(parameters, "coordinate"),
                Button = Text(parameters, "button"),
                ClickCount = Int(parameters, "clickCount", 1),
                HoldMs = Int(parameters, "holdMs", 0),
                FromX = Number(parameters, "fromX"),
                FromY = Number(parameters, "fromY"),
                ToX = Number(parameters, "toX"),
                ToY = Number(parameters, "toY"),
                DeltaX = Int(parameters, "deltaX", 0),
                DeltaY = Int(parameters, "deltaY", 0),
                Text = Text(parameters, "text"),
                Key = Text(parameters, "key"),
                Value = ValueText(parameters, "value"),
                ActionName = Text(parameters, "actionName"),
                Mode = Text(parameters, "mode"),
                WaitMs = Int(parameters, "waitMs", 0),
                SnapshotId = Text(parameters, "snapshotId")
            };

            JsonValue modifiers = parameters == null ? null : parameters.Get("modifiers");
            if (modifiers != null && modifiers.Kind == JsonKind.Array)
            {
                foreach (JsonValue item in modifiers.Items)
                {
                    if (item != null && item.Kind == JsonKind.String)
                    {
                        request.Modifiers.Add(item.AsString());
                    }
                }
            }

            if (string.Equals(request.Coordinate, "screenshot", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(request.SnapshotId))
            {
                SnapshotGeometry geometry = SnapshotStore.Get(null);
                request.SnapshotId = geometry == null ? null : geometry.Id;
            }

            return request;
        }

        private static JsonValue ObservationJson(ComputerObservation observation)
        {
            JsonValue result = JsonValue.NewObject();
            result["desktop"] = DesktopJson(observation.Desktop);
            result["activeWindow"] = StringOrNull(observation.ActiveWindowId);

            var windows = JsonValue.NewArray();
            foreach (ComputerWindowInfo window in observation.Windows)
            {
                windows.Add(WindowJson(window));
            }

            result["windows"] = windows;
            if (observation.Snapshot != null)
            {
                result["snapshot"] = SnapshotJson(observation.Snapshot);
            }

            result["warnings"] = StringArray(observation.Warnings);
            return result;
        }

        private static JsonValue SnapshotJson(ComputerSnapshot snapshot)
        {
            JsonValue value = JsonValue.NewObject();
            value["id"] = JsonValue.From(snapshot.Id ?? string.Empty);
            value["windowId"] = JsonValue.From(snapshot.WindowId ?? string.Empty);
            value["title"] = JsonValue.From(snapshot.WindowTitle ?? string.Empty);
            value["bounds"] = RectJson(snapshot.WindowBounds);
            value["client"] = RectJson(snapshot.ClientBounds);
            if (snapshot.Image != null)
            {
                JsonValue image = JsonValue.NewObject();
                image["path"] = JsonValue.From(snapshot.Image.Path ?? string.Empty);
                image["mime"] = JsonValue.From(snapshot.Image.MimeType ?? "image/jpeg");
                image["width"] = JsonValue.From(snapshot.Image.Width);
                image["height"] = JsonValue.From(snapshot.Image.Height);
                image["sha256"] = StringOrNull(snapshot.Image.Sha256);
                value["image"] = image;
            }

            value["tree"] = JsonValue.From(snapshot.Tree ?? string.Empty);
            value["elements"] = JsonValue.From(snapshot.ElementCount);
            value["capability"] = JsonValue.From(snapshot.Capability ?? string.Empty);
            value["truncated"] = JsonValue.From(snapshot.Truncated);
            value["warnings"] = StringArray(snapshot.Warnings);
            return value;
        }

        private static JsonValue WindowJson(ComputerWindowInfo window)
        {
            JsonValue value = JsonValue.NewObject();
            value["id"] = JsonValue.From(window.Id ?? string.Empty);
            value["app"] = JsonValue.From(window.ProcessName ?? string.Empty);
            value["processId"] = JsonValue.From(window.ProcessId);
            value["title"] = JsonValue.From(window.Title ?? string.Empty);
            value["class"] = JsonValue.From(window.ClassName ?? string.Empty);
            value["bounds"] = RectJson(window.Bounds);
            value["client"] = RectJson(window.ClientBounds);
            value["visible"] = JsonValue.From(window.IsVisible);
            value["minimized"] = JsonValue.From(window.IsMinimized);
            value["foreground"] = JsonValue.From(window.IsForeground);
            value["elevated"] = JsonValue.From(window.IsElevated);
            value["blocked"] = JsonValue.From(window.IsBlocked);
            value["capability"] = JsonValue.From(window.Capability ?? string.Empty);
            return value;
        }

        private static JsonValue ActionJson(ComputerActionResult action)
        {
            JsonValue value = JsonValue.NewObject();
            value["dispatched"] = JsonValue.From(action.Dispatched);
            value["mode"] = JsonValue.From(action.Mode ?? string.Empty);
            value["foregroundChanged"] = JsonValue.From(action.ForegroundChanged);
            value["titleChanged"] = JsonValue.From(action.TitleChanged);
            value["activeWindow"] = StringOrNull(action.ActiveWindowId);
            value["snapshotId"] = StringOrNull(action.SnapshotId);
            if (action.CursorX.HasValue && action.CursorY.HasValue)
            {
                value["cursorX"] = JsonValue.From(action.CursorX.Value);
                value["cursorY"] = JsonValue.From(action.CursorY.Value);
            }

            value["warnings"] = StringArray(action.Warnings);
            return value;
        }

        private static JsonValue AppJson(ComputerAppResult app)
        {
            JsonValue value = JsonValue.NewObject();
            value["windowId"] = StringOrNull(app.WindowId);
            value["processId"] = JsonValue.From(app.ProcessId);
            value["app"] = JsonValue.From(app.ProcessName ?? string.Empty);
            value["message"] = JsonValue.From(app.Message ?? string.Empty);
            value["warnings"] = StringArray(app.Warnings);
            return value;
        }

        private static JsonValue DesktopJson(ComputerDesktopState desktop)
        {
            JsonValue value = JsonValue.NewObject();
            value["locked"] = JsonValue.From(desktop.Locked);
            value["secure"] = JsonValue.From(desktop.Secure);
            value["session"] = JsonValue.From(desktop.SessionId);
            value["name"] = JsonValue.From(desktop.DesktopName ?? string.Empty);
            return value;
        }

        private static JsonValue RectJson(ComputerRect rect)
        {
            JsonValue value = JsonValue.NewArray();
            value.Add(JsonValue.From(rect == null ? 0 : rect.Left));
            value.Add(JsonValue.From(rect == null ? 0 : rect.Top));
            value.Add(JsonValue.From(rect == null ? 0 : rect.Width));
            value.Add(JsonValue.From(rect == null ? 0 : rect.Height));
            return value;
        }

        private static JsonValue StringArray(IReadOnlyList<string> items)
        {
            JsonValue array = JsonValue.NewArray();
            if (items != null)
            {
                foreach (string item in items)
                {
                    if (!string.IsNullOrWhiteSpace(item))
                    {
                        array.Add(JsonValue.From(item));
                    }
                }
            }

            return array;
        }

        private static string FindWindowId(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return null;
            }

            uint pid;
            Win32.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0)
            {
                return null;
            }

            ProcessInfo process = ProcessProbe.TryGet(pid, WindowEnumerator.CurrentIntegrity());
            if (process == null)
            {
                return null;
            }

            return ComputerUsePolicy.BuildWindowId((int)pid, process.StartTicks, hwnd);
        }

        private static ComputerRect VirtualScreen()
        {
            return new ComputerRect
            {
                Left = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN),
                Top = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN),
                Width = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN),
                Height = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN)
            };
        }

        private static string ScenePath(string imagePath, string windowId)
        {
            // 路径完全由主进程决定；helper 只写这个位置，不自己发明缓存目录。
            return string.IsNullOrWhiteSpace(imagePath) ? string.Empty : imagePath;
        }

        private static string Success(string id, JsonValue result)
        {
            JsonValue response = JsonValue.NewObject();
            response["id"] = StringOrNull(id);
            response["ok"] = JsonValue.From(true);
            response["result"] = result ?? JsonValue.NewObject();
            return JsonWriter.Write(response);
        }

        private static string Failure(string id, string code, string message)
        {
            JsonValue response = JsonValue.NewObject();
            response["id"] = StringOrNull(id);
            response["ok"] = JsonValue.From(false);
            JsonValue error = JsonValue.NewObject();
            error["code"] = JsonValue.From(code ?? ComputerUseErrorCodes.Unsupported);
            error["message"] = JsonValue.From(message ?? string.Empty);
            response["error"] = error;
            return JsonWriter.Write(response);
        }

        private static void Append(StringBuilder builder, string key, JsonValue value)
        {
            builder.Append('"').Append(key).Append("\":").Append(JsonWriter.Write(value));
        }

        private static JsonValue StringOrNull(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? JsonValue.Null : JsonValue.From(value);
        }

        private static string Text(JsonValue parent, string key)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null ? null : value.AsString(null);
        }

        private static bool Bool(JsonValue parent, string key, bool fallback)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null ? fallback : value.AsBoolean(fallback);
        }

        private static int Int(JsonValue parent, string key, int fallback)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null ? fallback : value.AsInt(fallback);
        }

        private static double? Number(JsonValue parent, string key)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            if (value == null || value.Kind != JsonKind.Number)
            {
                return null;
            }

            return value.AsDouble(0);
        }

        private static string ValueText(JsonValue parent, string key)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            if (value == null || value.Kind == JsonKind.Null)
            {
                return null;
            }

            if (value.Kind == JsonKind.String)
            {
                return value.AsString(string.Empty);
            }

            if (value.Kind == JsonKind.Number)
            {
                return value.AsDouble(0).ToString(CultureInfo.InvariantCulture);
            }

            if (value.Kind == JsonKind.Boolean)
            {
                return value.AsBoolean() ? "true" : "false";
            }

            return JsonWriter.Write(value);
        }
    }
}
