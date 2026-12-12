using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows.Automation;
using MiaoWu.Core.ComputerUse;

namespace MiaoWu.ComputerUse.Helper
{
    /// <summary>一个 UIA 元素在当前快照里的引用；快照一换就全部失效。</summary>
    internal sealed class UiaElementRef
    {
        public string Id { get; set; }

        public AutomationElement Element { get; set; }

        public ComputerRect Bounds { get; set; }

        public bool IsPassword { get; set; }

        public bool IsEnabled { get; set; }

        public bool IsOffscreen { get; set; }

        public string ControlType { get; set; }

        public string Name { get; set; }

        public HashSet<string> Actions { get; set; }

        public string Value { get; set; }
    }

    internal sealed class UiaSnapshotResult
    {
        public string SnapshotId { get; set; }

        public string Tree { get; set; }

        public int ElementCount { get; set; }

        public bool Truncated { get; set; }

        /// <summary>能力档案：uia_rich / uia_partial / vision_only / blocked。</summary>
        public string Capability { get; set; }

        public List<string> Warnings { get; set; }

        /// <summary>密码框的屏幕矩形；截图前用纯色块盖住。</summary>
        public List<ComputerRect> PasswordBounds { get; } = new List<ComputerRect>();

        public UiaSnapshotResult()
        {
            Warnings = new List<string>();
        }
    }

    /// <summary>
    /// UIA 树读取：ControlView 深度优先，限制节点数与深度；元素 ID 只在当前快照内有效。
    /// 读取失败不阻断截图，返回 <c>uia_unavailable</c> 警告。
    /// </summary>
    internal static class UiaSnapshotService
    {
        private static readonly object Gate = new object();
        private static SnapshotState _current;
        private static int _sequence;

        /// <summary>读取一个窗口的 UIA 树，并替换全局快照。</summary>
        public static UiaSnapshotResult Capture(
            IntPtr hwnd,
            string windowId,
            string snapshotId,
            int maxElements,
            int maxDepth,
            bool includeMenus)
        {
            int limit = maxElements <= 0 ? 400 : Math.Min(maxElements, 1000);
            int depthLimit = maxDepth <= 0 ? 10 : Math.Min(maxDepth, 15);
            var state = new SnapshotState
            {
                Id = string.IsNullOrWhiteSpace(snapshotId) ? NextSnapshotId() : snapshotId,
                WindowId = windowId
            };

            var result = new UiaSnapshotResult { SnapshotId = state.Id, Capability = "vision_only" };
            var builder = new StringBuilder();
            AutomationElement root = null;
            try
            {
                root = AutomationElement.FromHandle(hwnd);
            }
            catch (Exception exception)
            {
                result.Warnings.Add("UIA 根元素读取失败：" + exception.Message);
            }

            if (root == null)
            {
                result.Warnings.Add("uia_unavailable：该窗口没有可用的 UIA 树，只能用截图。");
                result.ElementCount = 0;
                result.Tree = string.Empty;
                lock (Gate)
                {
                    _current = state;
                }

                return result;
            }

            try
            {
                var cache = new CacheRequest();
                cache.Add(AutomationElement.NameProperty);
                cache.Add(AutomationElement.AutomationIdProperty);
                cache.Add(AutomationElement.ClassNameProperty);
                cache.Add(AutomationElement.ControlTypeProperty);
                cache.Add(AutomationElement.BoundingRectangleProperty);
                cache.Add(AutomationElement.IsEnabledProperty);
                cache.Add(AutomationElement.IsOffscreenProperty);
                cache.Add(AutomationElement.IsPasswordProperty);
                cache.Add(AutomationElement.HasKeyboardFocusProperty);
                cache.Add(AutomationElement.IsKeyboardFocusableProperty);
                cache.TreeFilter = Automation.ControlViewCondition;
                cache.AutomationElementMode = AutomationElementMode.Full;

                using (cache.Activate())
                {
                    int count = 0;
                    Walk(
                        root,
                        TreeWalker.ControlViewWalker,
                        0,
                        depthLimit,
                        limit,
                        state,
                        builder,
                        result,
                        ref count,
                        true);
                    result.ElementCount = count;
                    result.Capability = count >= 8 ? "uia_rich" : (count > 0 ? "uia_partial" : "vision_only");
                    if (count >= limit)
                    {
                        result.Truncated = true;
                        result.Warnings.Add("UIA 树达到 " + limit + " 个节点上限，已截断。");
                    }
                }
            }
            catch (Exception exception)
            {
                result.Warnings.Add("UIA 树读取中断：" + exception.Message);
            }

            result.Tree = builder.ToString();
            lock (Gate)
            {
                _current = state;
            }

            return result;
        }

        /// <summary>按快照 ID 与元素 ID 取元素；过期 / 不存在返回 false。</summary>
        public static bool TryGetElement(string snapshotId, string elementId, out UiaElementRef element)
        {
            element = null;
            if (string.IsNullOrWhiteSpace(elementId))
            {
                return false;
            }

            lock (Gate)
            {
                if (_current == null
                    || !string.Equals(_current.Id, snapshotId, StringComparison.Ordinal))
                {
                    return false;
                }

                return _current.Elements.TryGetValue(elementId.Trim(), out element);
            }
        }

        public static string CurrentSnapshotId
        {
            get
            {
                lock (Gate)
                {
                    return _current == null ? null : _current.Id;
                }
            }
        }

        /// <summary>生成快照 ID；即使这次只截图不读树，也要有一个一致的快照 ID。</summary>
        public static string NextSnapshotId()
        {
            lock (Gate)
            {
                return "s" + (++_sequence).ToString(CultureInfo.InvariantCulture);
            }
        }

        public static void Clear()
        {
            lock (Gate)
            {
                _current = null;
            }
        }

        private static void Walk(
            AutomationElement element,
            TreeWalker walker,
            int depth,
            int maxDepth,
            int maxElements,
            SnapshotState state,
            StringBuilder builder,
            UiaSnapshotResult result,
            ref int count,
            bool isRoot)
        {
            if (element == null || count >= maxElements)
            {
                return;
            }

            UiaElementRef reference;
            try
            {
                reference = Describe(element, state.Id);
            }
            catch (ElementNotAvailableException)
            {
                return;
            }
            catch (Exception)
            {
                return;
            }

            if (reference == null)
            {
                return;
            }

            count++;
            string id = "e" + count.ToString(CultureInfo.InvariantCulture);
            reference.Id = id;
            state.Elements[id] = reference;
            if (reference.IsPassword
                && reference.Bounds != null
                && reference.Bounds.Width > 0
                && reference.Bounds.Height > 0)
            {
                result.PasswordBounds.Add(reference.Bounds);
            }

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(new string(' ', Math.Min(depth, 14) * 2));
            builder.Append('[').Append(id).Append("] ");
            builder.Append(reference.ControlType ?? "Element");
            if (!string.IsNullOrEmpty(reference.Name))
            {
                builder.Append(" \"").Append(Escape(reference.Name, 120)).Append('"');
            }

            builder.Append(" bounds=").Append(reference.Bounds);
            builder.Append(" enabled=").Append(reference.IsEnabled ? "1" : "0");
            if (reference.IsOffscreen)
            {
                builder.Append(" offscreen=1");
            }

            if (reference.IsPassword)
            {
                builder.Append(" password=1 value=<redacted>");
            }
            else if (!string.IsNullOrEmpty(reference.Value))
            {
                builder.Append(" value=\"").Append(Escape(reference.Value, 80)).Append('"');
            }

            if (reference.Actions != null && reference.Actions.Count > 0)
            {
                builder.Append(" actions=").Append(string.Join(",", reference.Actions));
            }

            if (depth >= maxDepth)
            {
                return;
            }

            AutomationElement child;
            try
            {
                child = walker.GetFirstChild(element);
            }
            catch (Exception)
            {
                child = null;
            }

            while (child != null && count < maxElements)
            {
                Walk(child, walker, depth + 1, maxDepth, maxElements, state, builder, result, ref count, false);
                try
                {
                    child = walker.GetNextSibling(child);
                }
                catch (Exception)
                {
                    child = null;
                }
            }
        }

        private static UiaElementRef Describe(AutomationElement element, string snapshotId)
        {
            AutomationElement.AutomationElementInformation current = element.Current;
            string controlType = current.ControlType == null
                ? "Element"
                : current.ControlType.ProgrammaticName.Replace("ControlType.", string.Empty);
            var reference = new UiaElementRef
            {
                Element = element,
                ControlType = controlType,
                Name = current.Name,
                IsEnabled = current.IsEnabled,
                IsOffscreen = current.IsOffscreen,
                IsPassword = current.IsPassword,
                Bounds = ToRect(current.BoundingRectangle),
                Actions = new HashSet<string>(StringComparer.Ordinal)
            };

            if (IsActionable(controlType))
            {
                try
                {
                    AutomationPattern[] patterns = element.GetSupportedPatterns();
                    foreach (AutomationPattern pattern in patterns)
                    {
                        string name = PatternName(pattern);
                        if (name != null)
                        {
                            reference.Actions.Add(name);
                        }
                    }
                }
                catch (Exception)
                {
                }
            }

            if (!reference.IsPassword
                && (reference.Actions.Contains("Value")
                    || string.Equals(controlType, "Edit", StringComparison.Ordinal)))
            {
                try
                {
                    var value = (ValuePattern)element.GetCurrentPattern(ValuePattern.Pattern);
                    reference.Value = value.Current.Value;
                }
                catch (Exception)
                {
                }
            }

            return reference;
        }

        private static bool IsActionable(string controlType)
        {
            switch (controlType)
            {
                case "Button":
                case "CheckBox":
                case "RadioButton":
                case "ComboBox":
                case "Edit":
                case "Hyperlink":
                case "ListItem":
                case "MenuItem":
                case "TabItem":
                case "TreeItem":
                case "Slider":
                case "Spinner":
                case "Document":
                case "SplitButton":
                    return true;
                default:
                    return false;
            }
        }

        private static string PatternName(AutomationPattern pattern)
        {
            if (pattern == InvokePattern.Pattern)
            {
                return "Invoke";
            }

            if (pattern == ValuePattern.Pattern)
            {
                return "Value";
            }

            if (pattern == TogglePattern.Pattern)
            {
                return "Toggle";
            }

            if (pattern == SelectionItemPattern.Pattern)
            {
                return "Select";
            }

            if (pattern == ExpandCollapsePattern.Pattern)
            {
                return "Expand";
            }

            if (pattern == ScrollPattern.Pattern)
            {
                return "Scroll";
            }

            if (pattern == TextPattern.Pattern)
            {
                return "Text";
            }

            if (pattern == RangeValuePattern.Pattern)
            {
                return "Range";
            }

            return null;
        }

        private static ComputerRect ToRect(System.Windows.Rect rect)
        {
            if (rect.IsEmpty || double.IsInfinity(rect.Width) || double.IsInfinity(rect.Height))
            {
                return new ComputerRect();
            }

            return new ComputerRect
            {
                Left = (int)Math.Round(rect.Left),
                Top = (int)Math.Round(rect.Top),
                Width = (int)Math.Round(rect.Width),
                Height = (int)Math.Round(rect.Height)
            };
        }

        private static string Escape(string text, int max)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            string value = text.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
            if (value.Length > max)
            {
                value = value.Substring(0, max) + "…";
            }

            return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private sealed class SnapshotState
        {
            public string Id { get; set; }

            public string WindowId { get; set; }

            public Dictionary<string, UiaElementRef> Elements { get; } =
                new Dictionary<string, UiaElementRef>(StringComparer.Ordinal);
        }
    }
}
