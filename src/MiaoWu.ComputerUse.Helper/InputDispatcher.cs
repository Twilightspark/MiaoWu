using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using MiaoWu.Core.ComputerUse;

namespace MiaoWu.ComputerUse.Helper
{
    /// <summary>
    /// 输入分发：元素优先走 UIA Pattern；坐标动作默认 PostMessage（后台，不动物理鼠标），
    /// 只有显式前台模式才用 SendInput。
    /// </summary>
    internal static class InputDispatcher
    {
        private const int StepDelayMs = 15;

        public static ComputerActionResult Execute(
            ComputerUseActionRequest request,
            IntPtr hwnd,
            ComputerWindowInfo window,
            ComputerUseSettings settings)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Action))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidAction,
                    "缺少 action。");
            }

            string action = request.Action.Trim();
            if (!ComputerUsePolicy.IsSupportedAction(action))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidAction,
                    "不支持的 action：" + action);
            }

            bool foreground = string.Equals(request.Mode, "foreground", StringComparison.OrdinalIgnoreCase);
            if (foreground)
            {
                if (settings == null || !settings.AllowsForeground)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.ForegroundDenied,
                        "设置只允许后台操作；前台动作需要用户先把输入模式改成“前台操作”（设置 → 代理 → 电脑操作）。");
                }

                if (!EnsureForeground(hwnd, window))
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.ForegroundDenied,
                        "无法把目标窗口切到前台；请用户先点一下目标窗口。");
                }
            }

            UiaElementRef element = ResolveElement(request);
            if (string.Equals(action, "wait", StringComparison.Ordinal))
            {
                int delay = request.WaitMs < 0 ? 0 : Math.Min(request.WaitMs, 30000);
                if (delay > 0)
                {
                    Thread.Sleep(delay);
                }

                return new ComputerActionResult
                {
                    Dispatched = true,
                    Mode = "none",
                    SnapshotId = request.SnapshotId
                };
            }

            string keyText = request.Key;
            ComputerUseKeyStroke stroke = null;
            if (string.Equals(action, "key", StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(keyText))
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.InvalidArguments,
                        "key 动作必须给 key，例如 enter 或 ctrl+a。");
                }

                if (!ComputerUseKeyStroke.TryParse(keyText, out stroke))
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.InvalidArguments,
                        "无法解析按键：" + keyText);
                }

                stroke = stroke.Merge(request.Modifiers);
                if (stroke.IsBlocked)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.BlockedApp,
                        "禁止发送系统保留组合（Ctrl+Alt+Del / Win+L）。");
                }
            }

            if (string.Equals(action, "invoke", StringComparison.Ordinal))
            {
                RequireElement(element);
                InvokeElement(element, request.ActionName);
                return BuildResult(request, foreground, element);
            }

            if (string.Equals(action, "set_value", StringComparison.Ordinal))
            {
                RequireElement(element);
                SetElementValue(element, request.Value);
                return BuildResult(request, foreground, element);
            }

            if (string.Equals(action, "type", StringComparison.Ordinal))
            {
                if (request.Text == null)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.InvalidArguments,
                        "type 动作必须给 text。");
                }

                if (element != null)
                {
                    if (element.IsPassword)
                    {
                        throw new ComputerUseException(
                            ComputerUseErrorCodes.PasswordBlocked,
                            "目标是密码框，禁止输入。");
                    }

                    TryFocus(element);
                }

                TypeText(hwnd, window, request.Text, foreground);
                return BuildResult(request, foreground, element);
            }

            if (string.Equals(action, "key", StringComparison.Ordinal))
            {
                if (element != null)
                {
                    TryFocus(element);
                }

                SendKey(hwnd, window, stroke, foreground);
                return BuildResult(request, foreground, element);
            }

            int? actionX = null;
            int? actionY = null;
            switch (action)
            {
                case "click":
                {
                    if (element != null
                        && string.Equals(
                            string.IsNullOrWhiteSpace(request.Button) ? "left" : request.Button,
                            "left",
                            StringComparison.OrdinalIgnoreCase)
                        && request.ClickCount <= 1
                        && request.HoldMs <= 0
                        && (request.Modifiers == null || request.Modifiers.Count == 0)
                        && element.Actions != null
                        && element.Actions.Contains("Invoke"))
                    {
                        InvokeElement(element, null);
                        break;
                    }

                    int screenX;
                    int screenY;
                    ResolvePoint(request, element, window, out screenX, out screenY);
                    actionX = screenX;
                    actionY = screenY;
                    Click(
                        hwnd,
                        window,
                        screenX,
                        screenY,
                        request.Button,
                        request.ClickCount,
                        request.HoldMs,
                        foreground);
                    break;
                }

                case "move":
                {
                    int screenX;
                    int screenY;
                    ResolvePoint(request, element, window, out screenX, out screenY);
                    actionX = screenX;
                    actionY = screenY;
                    Move(hwnd, screenX, screenY, foreground);
                    break;
                }

                case "drag":
                {
                    int fromX;
                    int fromY;
                    int toX;
                    int toY;
                    ResolveDragPoints(request, window, out fromX, out fromY, out toX, out toY);
                    actionX = toX;
                    actionY = toY;
                    Drag(hwnd, window, fromX, fromY, toX, toY, request.Button, foreground);
                    break;
                }

                case "scroll":
                {
                    int screenX;
                    int screenY;
                    ResolvePoint(request, element, window, out screenX, out screenY);
                    actionX = screenX;
                    actionY = screenY;
                    int deltaX = request.DeltaX == 0 ? 0 : request.DeltaX;
                    int deltaY = request.DeltaY == 0 ? 0 : request.DeltaY;
                    Scroll(hwnd, window, screenX, screenY, deltaX, deltaY, foreground);
                    break;
                }

                default:
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.InvalidAction,
                        "不支持的 action：" + action);
            }

            return actionX.HasValue
                ? BuildResult(request, foreground, actionX, actionY)
                : BuildResult(request, foreground, element);
        }

        private static ComputerActionResult BuildResult(
            ComputerUseActionRequest request,
            bool foreground,
            UiaElementRef element)
        {
            ComputerRect bounds = element == null ? null : element.Bounds;
            bool hasBounds = bounds != null && bounds.Width > 0 && bounds.Height > 0;
            return BuildResult(
                request,
                foreground,
                hasBounds ? (int?)bounds.CenterX : null,
                hasBounds ? (int?)bounds.CenterY : null);
        }

        private static ComputerActionResult BuildResult(
            ComputerUseActionRequest request,
            bool foreground,
            int? cursorX = null,
            int? cursorY = null)
        {
            return new ComputerActionResult
            {
                Dispatched = true,
                Mode = foreground ? "foreground" : "background",
                SnapshotId = request == null ? null : request.SnapshotId,
                CursorX = cursorX,
                CursorY = cursorY
            };
        }

        private static UiaElementRef ResolveElement(ComputerUseActionRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.ElementId))
            {
                return null;
            }

            string snapshotId = request.SnapshotId;
            if (string.IsNullOrWhiteSpace(snapshotId))
            {
                snapshotId = UiaSnapshotService.CurrentSnapshotId;
            }

            UiaElementRef element;
            if (!UiaSnapshotService.TryGetElement(snapshotId, request.ElementId, out element))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.StaleElement,
                    "元素 id 已过期或不属于当前快照；重新 computer_state 读树。");
            }

            return element;
        }

        private static void RequireElement(UiaElementRef element)
        {
            if (element == null)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidArguments,
                    "这个动作必须给 element_id。");
            }
        }

        private static void ResolvePoint(
            ComputerUseActionRequest request,
            UiaElementRef element,
            ComputerWindowInfo window,
            out int screenX,
            out int screenY)
        {
            screenX = 0;
            screenY = 0;
            if (element != null)
            {
                ComputerRect bounds = element.Bounds;
                if (bounds == null || bounds.Width <= 0 || bounds.Height <= 0)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.StaleElement,
                        "元素没有可用的屏幕矩形；重新观察。");
                }

                screenX = bounds.CenterX;
                screenY = bounds.CenterY;
                return;
            }

            if (!request.X.HasValue || !request.Y.HasValue)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidArguments,
                    "这个动作需要 element_id 或 x/y。");
            }

            string space = string.IsNullOrWhiteSpace(request.Coordinate)
                ? "relative"
                : request.Coordinate.Trim();
            if (string.Equals(space, "screen", StringComparison.OrdinalIgnoreCase))
            {
                screenX = (int)Math.Round(request.X.Value);
                screenY = (int)Math.Round(request.Y.Value);
                return;
            }

            if (string.Equals(space, "screenshot", StringComparison.OrdinalIgnoreCase))
            {
                SnapshotGeometry geometry = SnapshotStore.Get(request.SnapshotId);
                if (geometry == null)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.ScreenshotRequired,
                        "没有可用的截图；先 computer_state 并带截图。");
                }

                if (!string.IsNullOrWhiteSpace(geometry.WindowId)
                    && !string.Equals(geometry.WindowId, window.Id, StringComparison.Ordinal))
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.WindowChanged,
                        "截图属于另一个窗口；重新截图。");
                }

                if (!string.IsNullOrWhiteSpace(geometry.WindowId)
                    && geometry.WindowBounds != null
                    && !SameRect(geometry.WindowBounds, window.Bounds))
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.WindowChanged,
                        "窗口尺寸在截图后变了；重新截图。");
                }

                screenX = ComputerUsePolicy.ScreenshotToScreen(
                    request.X.Value,
                    geometry.CaptureBounds.Left,
                    geometry.CaptureBounds.Width,
                    geometry.ImageWidth);
                screenY = ComputerUsePolicy.ScreenshotToScreen(
                    request.Y.Value,
                    geometry.CaptureBounds.Top,
                    geometry.CaptureBounds.Height,
                    geometry.ImageHeight);
                return;
            }

            screenX = ComputerUsePolicy.RelativeToScreen(
                request.X.Value,
                window.Bounds.Left,
                window.Bounds.Width);
            screenY = ComputerUsePolicy.RelativeToScreen(
                request.Y.Value,
                window.Bounds.Top,
                window.Bounds.Height);
        }

        private static void ResolveDragPoints(
            ComputerUseActionRequest request,
            ComputerWindowInfo window,
            out int fromX,
            out int fromY,
            out int toX,
            out int toY)
        {
            if (!request.FromX.HasValue || !request.FromY.HasValue
                || !request.ToX.HasValue || !request.ToY.HasValue)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidArguments,
                    "drag 需要 from_x/from_y 与 to_x/to_y（v1 只支持坐标拖拽）。");
            }

            fromX = ComputerUsePolicy.RelativeToScreen(
                request.FromX.Value,
                window.Bounds.Left,
                window.Bounds.Width);
            fromY = ComputerUsePolicy.RelativeToScreen(
                request.FromY.Value,
                window.Bounds.Top,
                window.Bounds.Height);
            toX = ComputerUsePolicy.RelativeToScreen(
                request.ToX.Value,
                window.Bounds.Left,
                window.Bounds.Width);
            toY = ComputerUsePolicy.RelativeToScreen(
                request.ToY.Value,
                window.Bounds.Top,
                window.Bounds.Height);
        }

        private static bool SameRect(ComputerRect left, ComputerRect right)
        {
            return left != null
                && right != null
                && left.Left == right.Left
                && left.Top == right.Top
                && left.Width == right.Width
                && left.Height == right.Height;
        }

        private static void InvokeElement(UiaElementRef element, string actionName)
        {
            try
            {
                if (element.Actions != null && element.Actions.Contains("Invoke"))
                {
                    var invoke = (System.Windows.Automation.InvokePattern)element.Element.GetCurrentPattern(
                        System.Windows.Automation.InvokePattern.Pattern);
                    invoke.Invoke();
                    return;
                }

                throw new ComputerUseException(
                    ComputerUseErrorCodes.Unsupported,
                    "元素没有 Invoke 动作；改用 click + element_id 或坐标。");
            }
            catch (ComputerUseException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.Unsupported,
                    "元素没有可用的 Invoke 动作：" + exception.Message);
            }
        }

        private static void SetElementValue(UiaElementRef element, string value)
        {
            if (element.IsPassword)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.PasswordBlocked,
                    "目标是密码框，禁止写值。");
            }

            try
            {
                var pattern = (System.Windows.Automation.ValuePattern)element.Element.GetCurrentPattern(
                    System.Windows.Automation.ValuePattern.Pattern);
                if (pattern.Current.IsReadOnly)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.Unsupported,
                        "目标元素是只读的。");
                }

                pattern.SetValue(value ?? string.Empty);
            }
            catch (ComputerUseException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.Unsupported,
                    "元素不支持写值：" + exception.Message);
            }
        }

        private static void TryFocus(UiaElementRef element)
        {
            try
            {
                element.Element.SetFocus();
                Thread.Sleep(30);
            }
            catch (Exception)
            {
                // 焦点切不过去时仍尝试向目标线程的焦点窗口发消息。
            }
        }

        private static IntPtr FindDeepestWindow(IntPtr targetRoot, int screenX, int screenY)
        {
            var point = new Win32.POINT { X = screenX, Y = screenY };
            IntPtr hit = Win32.WindowFromPoint(point);
            if (hit == IntPtr.Zero)
            {
                return targetRoot;
            }

            // 目标窗口被别的窗口盖住时，屏幕坐标会命中覆盖者。绝不能把点击投给它：
            // 要么回到目标窗口本身（后台消息仍然有效），要么让调用方看到失败。
            if (Win32.GetAncestor(hit, Win32.GA_ROOT) != targetRoot)
            {
                return targetRoot;
            }

            IntPtr current = hit;
            for (int i = 0; i < 16; i++)
            {
                var local = new Win32.POINT { X = screenX, Y = screenY };
                if (!Win32.ScreenToClient(current, ref local))
                {
                    break;
                }

                IntPtr child = Win32.ChildWindowFromPointEx(
                    current,
                    local,
                    Win32.CWP_SKIPINVISIBLE | Win32.CWP_SKIPDISABLED | Win32.CWP_SKIPTRANSPARENT);
                if (child == IntPtr.Zero || child == current)
                {
                    break;
                }

                current = child;
            }

            return current;
        }

        private static void PostMouse(IntPtr target, int message, int wParam, int screenX, int screenY)
        {
            var point = new Win32.POINT { X = screenX, Y = screenY };
            Win32.ScreenToClient(target, ref point);
            Win32.PostMessageW(
                target,
                message,
                new IntPtr(wParam),
                Win32.MakeLParam(point.X, point.Y));
        }

        private static void Click(
            IntPtr hwnd,
            ComputerWindowInfo window,
            int screenX,
            int screenY,
            string button,
            int clickCount,
            int holdMs,
            bool foreground)
        {
            string normalized = string.IsNullOrWhiteSpace(button) ? "left" : button.Trim().ToLowerInvariant();
            bool left = normalized != "right" && normalized != "middle";
            bool right = normalized == "right";
            int downMessage = left ? Win32.WM_LBUTTONDOWN : (right ? Win32.WM_RBUTTONDOWN : Win32.WM_MBUTTONDOWN);
            int upMessage = left ? Win32.WM_LBUTTONUP : (right ? Win32.WM_RBUTTONUP : Win32.WM_MBUTTONUP);
            int doubleMessage = left
                ? Win32.WM_LBUTTONDBLCLK
                : (right ? Win32.WM_RBUTTONDBLCLK : Win32.WM_MBUTTONDBLCLK);
            int downFlag = left ? Win32.MK_LBUTTON : (right ? Win32.MK_RBUTTON : Win32.MK_MBUTTON);
            int count = clickCount <= 1 ? 1 : 2;
            int hold = holdMs < 0 ? 0 : Math.Min(holdMs, 5000);

            if (foreground)
            {
                MovePointer(screenX, screenY);
                Thread.Sleep(StepDelayMs);
                for (int i = 0; i < count; i++)
                {
                    MouseButton(normalized, true);
                    if (hold > 0)
                    {
                        Thread.Sleep(hold);
                    }
                    else
                    {
                        Thread.Sleep(30);
                    }

                    MouseButton(normalized, false);
                    if (i == 0 && count > 1)
                    {
                        Thread.Sleep(60);
                    }
                }

                return;
            }

            IntPtr target = FindDeepestWindow(hwnd, screenX, screenY);
            PostMouse(target, Win32.WM_MOUSEMOVE, 0, screenX, screenY);
            Thread.Sleep(StepDelayMs);
            Win32.PostMessageW(
                target,
                downMessage,
                new IntPtr(downFlag),
                ClientLParam(target, screenX, screenY));
            if (hold > 0)
            {
                Thread.Sleep(hold);
            }
            else
            {
                Thread.Sleep(20);
            }

            Win32.PostMessageW(
                target,
                upMessage,
                IntPtr.Zero,
                ClientLParam(target, screenX, screenY));

            if (count > 1)
            {
                Thread.Sleep(40);
                Win32.PostMessageW(
                    target,
                    doubleMessage,
                    new IntPtr(downFlag),
                    ClientLParam(target, screenX, screenY));
                Thread.Sleep(20);
                Win32.PostMessageW(
                    target,
                    upMessage,
                    IntPtr.Zero,
                    ClientLParam(target, screenX, screenY));
            }
        }

        private static IntPtr ClientLParam(IntPtr target, int screenX, int screenY)
        {
            var point = new Win32.POINT { X = screenX, Y = screenY };
            Win32.ScreenToClient(target, ref point);
            return Win32.MakeLParam(point.X, point.Y);
        }

        private static void Move(IntPtr hwnd, int screenX, int screenY, bool foreground)
        {
            if (foreground)
            {
                MovePointer(screenX, screenY);
                return;
            }

            IntPtr target = FindDeepestWindow(hwnd, screenX, screenY);
            PostMouse(target, Win32.WM_MOUSEMOVE, 0, screenX, screenY);
        }

        private static void Drag(
            IntPtr hwnd,
            ComputerWindowInfo window,
            int fromX,
            int fromY,
            int toX,
            int toY,
            string button,
            bool foreground)
        {
            string normalized = string.IsNullOrWhiteSpace(button) ? "left" : button.Trim().ToLowerInvariant();
            if (foreground)
            {
                MovePointer(fromX, fromY);
                Thread.Sleep(30);
                MouseButton(normalized, true);
                Thread.Sleep(60);
                const int foregroundSteps = 12;
                for (int i = 1; i <= foregroundSteps; i++)
                {
                    MovePointer(
                        fromX + (toX - fromX) * i / foregroundSteps,
                        fromY + (toY - fromY) * i / foregroundSteps);
                    Thread.Sleep(20);
                }

                MouseButton(normalized, false);
                return;
            }

            bool left = normalized != "right" && normalized != "middle";
            int downMessage = left ? Win32.WM_LBUTTONDOWN : (normalized == "right" ? Win32.WM_RBUTTONDOWN : Win32.WM_MBUTTONDOWN);
            int upMessage = left ? Win32.WM_LBUTTONUP : (normalized == "right" ? Win32.WM_RBUTTONUP : Win32.WM_MBUTTONUP);
            int flag = left ? Win32.MK_LBUTTON : (normalized == "right" ? Win32.MK_RBUTTON : Win32.MK_MBUTTON);
            IntPtr target = FindDeepestWindow(hwnd, fromX, fromY);
            PostMouse(target, Win32.WM_MOUSEMOVE, 0, fromX, fromY);
            Win32.PostMessageW(target, downMessage, new IntPtr(flag), ClientLParam(target, fromX, fromY));
            const int backgroundSteps = 12;
            for (int i = 1; i <= backgroundSteps; i++)
            {
                int x = fromX + (toX - fromX) * i / backgroundSteps;
                int y = fromY + (toY - fromY) * i / backgroundSteps;
                PostMouse(target, Win32.WM_MOUSEMOVE, flag, x, y);
                Thread.Sleep(18);
            }

            Win32.PostMessageW(target, upMessage, IntPtr.Zero, ClientLParam(target, toX, toY));
        }

        private static void Scroll(
            IntPtr hwnd,
            ComputerWindowInfo window,
            int screenX,
            int screenY,
            int deltaX,
            int deltaY,
            bool foreground)
        {
            if (deltaX == 0 && deltaY == 0)
            {
                return;
            }

            if (foreground)
            {
                MovePointer(screenX, screenY);
                Thread.Sleep(20);
                if (deltaY != 0)
                {
                    SendMouseWheel(unchecked((uint)(-deltaY * 120)), true);
                }

                if (deltaX != 0)
                {
                    SendMouseWheel(unchecked((uint)(deltaX * 120)), false);
                }

                return;
            }

            IntPtr target = FindDeepestWindow(hwnd, screenX, screenY);
            if (deltaY != 0)
            {
                int wheelDelta = -deltaY * 120;
                Win32.PostMessageW(
                    target,
                    Win32.WM_MOUSEWHEEL,
                    new IntPtr((wheelDelta << 16) & unchecked((int)0xFFFF0000)),
                    Win32.MakeLParamSigned(screenX, screenY));
            }

            if (deltaX != 0)
            {
                int wheelDelta = deltaX * 120;
                Win32.PostMessageW(
                    target,
                    Win32.WM_MOUSEHWHEEL,
                    new IntPtr((wheelDelta << 16) & unchecked((int)0xFFFF0000)),
                    Win32.MakeLParamSigned(screenX, screenY));
            }
        }

        private static void TypeText(IntPtr hwnd, ComputerWindowInfo window, string text, bool foreground)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            IntPtr target = FocusHandle(hwnd);
            for (int index = 0; index < text.Length; index++)
            {
                char character = text[index];
                bool newline = character == '\n' || character == '\r';
                if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
                {
                    // CRLF 只发一次回车。
                    index++;
                }

                if (foreground)
                {
                    if (newline)
                    {
                        SendVirtualKey(0x0D, false, true);
                        SendVirtualKey(0x0D, false, false);
                    }
                    else
                    {
                        SendUnicode(character);
                    }
                }
                else if (newline)
                {
                    SendBackgroundKey(target, 0x0D, false, true);
                    SendBackgroundKey(target, 0x0D, false, false);
                }
                else
                {
                    Win32.PostMessageW(target, Win32.WM_CHAR, new IntPtr(character), new IntPtr(1));
                }

                Thread.Sleep(6);
            }
        }

        private static void SendKey(IntPtr hwnd, ComputerWindowInfo window, ComputerUseKeyStroke stroke, bool foreground)
        {
            ushort vk;
            bool extended;
            if (!TryVirtualKey(stroke.Key, out vk, out extended))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidArguments,
                    "不认识的按键名：" + stroke.Key);
            }

            if (foreground)
            {
                if (stroke.Ctrl)
                {
                    SendVirtualKey(0x11, false, true);
                }

                if (stroke.Alt)
                {
                    SendVirtualKey(0x12, false, true);
                }

                if (stroke.Shift)
                {
                    SendVirtualKey(0x10, false, true);
                }

                if (stroke.Win)
                {
                    SendVirtualKey(0x5B, true, true);
                }

                SendVirtualKey(vk, extended, true);
                SendVirtualKey(vk, extended, false);

                if (stroke.Win)
                {
                    SendVirtualKey(0x5B, true, false);
                }

                if (stroke.Shift)
                {
                    SendVirtualKey(0x10, false, false);
                }

                if (stroke.Alt)
                {
                    SendVirtualKey(0x12, false, false);
                }

                if (stroke.Ctrl)
                {
                    SendVirtualKey(0x11, false, false);
                }

                return;
            }

            IntPtr target = FocusHandle(hwnd);
            if (stroke.Ctrl)
            {
                SendBackgroundKey(target, 0x11, false, true);
            }

            if (stroke.Alt)
            {
                SendBackgroundKey(target, 0x12, false, true);
            }

            if (stroke.Shift)
            {
                SendBackgroundKey(target, 0x10, false, true);
            }

            if (stroke.Win)
            {
                SendBackgroundKey(target, 0x5B, true, true);
            }

            SendBackgroundKey(target, vk, extended, true);
            SendBackgroundKey(target, vk, extended, false);

            if (stroke.Win)
            {
                SendBackgroundKey(target, 0x5B, true, false);
            }

            if (stroke.Shift)
            {
                SendBackgroundKey(target, 0x10, false, false);
            }

            if (stroke.Alt)
            {
                SendBackgroundKey(target, 0x12, false, false);
            }

            if (stroke.Ctrl)
            {
                SendBackgroundKey(target, 0x11, false, false);
            }
        }

        private static IntPtr FocusHandle(IntPtr hwnd)
        {
            try
            {
                uint pid;
                uint thread = Win32.GetWindowThreadProcessId(hwnd, out pid);
                var info = new Win32.GUITHREADINFO { cbSize = Marshal.SizeOf(typeof(Win32.GUITHREADINFO)) };
                if (thread != 0 && Win32.GetGUIThreadInfo(thread, ref info) && info.hwndFocus != IntPtr.Zero)
                {
                    return info.hwndFocus;
                }
            }
            catch (Exception)
            {
            }

            return hwnd;
        }

        private static void SendBackgroundKey(IntPtr target, ushort vk, bool extended, bool down)
        {
            uint scan = Win32.MapVirtualKeyW(vk, Win32.MAPVK_VK_TO_VSC);
            long lParam = 1 | ((long)(scan & 0xFF) << 16);
            if (extended)
            {
                lParam |= 1L << 24;
            }

            if (!down)
            {
                lParam |= 1L << 30;
                lParam |= 1L << 31;
            }

            Win32.PostMessageW(
                target,
                down ? Win32.WM_KEYDOWN : Win32.WM_KEYUP,
                new IntPtr(vk),
                new IntPtr(lParam));
            Thread.Sleep(6);
        }

        private static bool TryVirtualKey(string key, out ushort vk, out bool extended)
        {
            vk = 0;
            extended = false;
            if (string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            string name = key.Trim().ToLowerInvariant();
            if (name.Length == 1)
            {
                char ch = name[0];
                if (ch >= 'a' && ch <= 'z')
                {
                    vk = (ushort)(0x41 + (ch - 'a'));
                    return true;
                }

                if (ch >= '0' && ch <= '9')
                {
                    vk = (ushort)(0x30 + (ch - '0'));
                    return true;
                }
            }

            if (name.Length >= 2 && name[0] == 'f'
                && int.TryParse(name.Substring(1), out int function) && function >= 1 && function <= 24)
            {
                vk = (ushort)(0x70 + function - 1);
                return true;
            }

            switch (name)
            {
                case "enter": vk = 0x0D; return true;
                case "tab": vk = 0x09; return true;
                case "esc": vk = 0x1B; return true;
                case "space": vk = 0x20; return true;
                case "backspace": vk = 0x08; return true;
                case "delete": vk = 0x2E; extended = true; return true;
                case "insert": vk = 0x2D; extended = true; return true;
                case "home": vk = 0x24; extended = true; return true;
                case "end": vk = 0x23; extended = true; return true;
                case "pageup": vk = 0x21; extended = true; return true;
                case "pagedown": vk = 0x22; extended = true; return true;
                case "up": vk = 0x26; extended = true; return true;
                case "down": vk = 0x28; extended = true; return true;
                case "left": vk = 0x25; extended = true; return true;
                case "right": vk = 0x27; extended = true; return true;
                case "pause": vk = 0x13; return true;
                case "printscreen": vk = 0x2C; extended = true; return true;
                default: return false;
            }
        }

        private static bool EnsureForeground(IntPtr hwnd, ComputerWindowInfo window)
        {
            if (window == null || window.IsMinimized)
            {
                Win32.ShowWindow(hwnd, Win32.SW_RESTORE);
                Thread.Sleep(80);
            }

            if (Win32.GetForegroundWindow() == hwnd)
            {
                return true;
            }

            try
            {
                Win32.SetForegroundWindow(hwnd);
            }
            catch (Exception)
            {
            }

            for (int i = 0; i < 10; i++)
            {
                if (Win32.GetForegroundWindow() == hwnd)
                {
                    return true;
                }

                Thread.Sleep(30);
            }

            return false;
        }

        private static void MovePointer(int screenX, int screenY)
        {
            int virtualX = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
            int virtualY = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
            int width = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
            int height = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);
            var inputs = new[]
            {
                new Win32.INPUT
                {
                    type = Win32.INPUT_MOUSE,
                    data = new Win32.INPUTUNION
                    {
                        mi = new Win32.MOUSEINPUT
                        {
                            dx = ComputerUsePolicy.ScreenToAbsolute(screenX, virtualX, width),
                            dy = ComputerUsePolicy.ScreenToAbsolute(screenY, virtualY, height),
                            dwFlags = Win32.MOUSEEVENTF_MOVE
                                | Win32.MOUSEEVENTF_ABSOLUTE
                                | Win32.MOUSEEVENTF_VIRTUALDESK
                        }
                    }
                }
            };
            Win32.SendInput(1, inputs, Marshal.SizeOf(typeof(Win32.INPUT)));
        }

        private static void MouseButton(string button, bool down)
        {
            uint flag = 0;
            switch (button)
            {
                case "right":
                    flag = down ? Win32.MOUSEEVENTF_RIGHTDOWN : Win32.MOUSEEVENTF_RIGHTUP;
                    break;
                case "middle":
                    flag = down ? Win32.MOUSEEVENTF_MIDDLEDOWN : Win32.MOUSEEVENTF_MIDDLEUP;
                    break;
                default:
                    flag = down ? Win32.MOUSEEVENTF_LEFTDOWN : Win32.MOUSEEVENTF_LEFTUP;
                    break;
            }

            var inputs = new[]
            {
                new Win32.INPUT
                {
                    type = Win32.INPUT_MOUSE,
                    data = new Win32.INPUTUNION
                    {
                        mi = new Win32.MOUSEINPUT { dwFlags = flag }
                    }
                }
            };
            Win32.SendInput(1, inputs, Marshal.SizeOf(typeof(Win32.INPUT)));
        }

        private static void SendMouseWheel(uint mouseData, bool vertical)
        {
            var inputs = new[]
            {
                new Win32.INPUT
                {
                    type = Win32.INPUT_MOUSE,
                    data = new Win32.INPUTUNION
                    {
                        mi = new Win32.MOUSEINPUT
                        {
                            mouseData = mouseData,
                            dwFlags = vertical ? Win32.MOUSEEVENTF_WHEEL : Win32.MOUSEEVENTF_HWHEEL
                        }
                    }
                }
            };
            Win32.SendInput(1, inputs, Marshal.SizeOf(typeof(Win32.INPUT)));
        }

        private static void SendVirtualKey(ushort vk, bool extended, bool down)
        {
            var inputs = new[]
            {
                new Win32.INPUT
                {
                    type = Win32.INPUT_KEYBOARD,
                    data = new Win32.INPUTUNION
                    {
                        ki = new Win32.KEYBDINPUT
                        {
                            wVk = vk,
                            wScan = (ushort)Win32.MapVirtualKeyW(vk, Win32.MAPVK_VK_TO_VSC),
                            dwFlags = (down ? 0u : Win32.KEYEVENTF_KEYUP)
                                | (extended ? Win32.KEYEVENTF_EXTENDEDKEY : 0u)
                        }
                    }
                }
            };
            Win32.SendInput(1, inputs, Marshal.SizeOf(typeof(Win32.INPUT)));
        }

        private static void SendUnicode(char character)
        {
            var inputs = new[]
            {
                new Win32.INPUT
                {
                    type = Win32.INPUT_KEYBOARD,
                    data = new Win32.INPUTUNION
                    {
                        ki = new Win32.KEYBDINPUT
                        {
                            wVk = 0,
                            wScan = character,
                            dwFlags = Win32.KEYEVENTF_UNICODE
                        }
                    }
                },
                new Win32.INPUT
                {
                    type = Win32.INPUT_KEYBOARD,
                    data = new Win32.INPUTUNION
                    {
                        ki = new Win32.KEYBDINPUT
                        {
                            wVk = 0,
                            wScan = character,
                            dwFlags = Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP
                        }
                    }
                }
            };
            Win32.SendInput(2, inputs, Marshal.SizeOf(typeof(Win32.INPUT)));
        }
    }
}
