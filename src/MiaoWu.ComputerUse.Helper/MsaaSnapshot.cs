using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Accessibility;
using MiaoWu.Core.ComputerUse;

namespace MiaoWu.ComputerUse.Helper
{
    /// <summary>
    /// MSAA（IAccessible）兜底：部分 Win7 应用、旧版 Qt / MFC 程序没有可用的 UIA 树，
    /// 但仍有 MSAA 名称 / 角色 / 位置。这里只读名称、角色与矩形，不读 value（避免密码框），
    /// 也不提供元素动作；模型拿到树后仍可用坐标点击。
    /// </summary>
    internal static class MsaaSnapshotService
    {
        private const uint ObjidClient = 0xFFFFFFFC;
        private const uint StateSystemUnavailable = 0x00000001;
        private const uint StateSystemOffscreen = 0x00010000;
        private const uint StateSystemInvisible = 0x00008000;

        private static readonly Guid IidAccessible =
            new Guid("618736E0-3C3D-11CF-810C-00AA00389B71");

        /// <summary>读取一个窗口的 MSAA 树；拿不到根对象时返回空结果。</summary>
        public static UiaSnapshotResult Capture(
            IntPtr hwnd,
            string windowId,
            int maxElements,
            int maxDepth)
        {
            int limit = maxElements <= 0 ? 400 : Math.Min(maxElements, 1000);
            int depthLimit = maxDepth <= 0 ? 10 : Math.Min(maxDepth, 15);
            var result = new UiaSnapshotResult
            {
                SnapshotId = UiaSnapshotService.NextSnapshotId(),
                Capability = "vision_only"
            };

            IAccessible root = null;
            try
            {
                object value;
                Guid iid = IidAccessible;
                int hr = AccessibleObjectFromWindow(hwnd, ObjidClient, ref iid, out value);
                root = value as IAccessible;
                if (hr != 0 || root == null)
                {
                    return result;
                }
            }
            catch (Exception exception)
            {
                result.Warnings.Add("MSAA 根元素读取失败：" + exception.Message);
                return result;
            }

            var builder = new StringBuilder();
            int count = 0;
            try
            {
                int rootRole = RoleOf(root, 0);
                string rootName = NameOf(root, 0);
                int left;
                int top;
                int width;
                int height;
                root.accLocation(out left, out top, out width, out height, 0);
                builder.Append("[m0] ").Append(RoleName(rootRole));
                if (!string.IsNullOrWhiteSpace(rootName))
                {
                    builder.Append(" \"").Append(Escape(rootName, 120)).Append('"');
                }

                builder.Append(" bounds=")
                    .Append(left.ToString(CultureInfo.InvariantCulture))
                    .Append(',')
                    .Append(top.ToString(CultureInfo.InvariantCulture))
                    .Append(' ')
                    .Append(width.ToString(CultureInfo.InvariantCulture))
                    .Append('x')
                    .Append(height.ToString(CultureInfo.InvariantCulture));
                count = 1;

                WalkChildren(
                    root,
                    root,
                    0,
                    1,
                    depthLimit,
                    limit,
                    builder,
                    result,
                    ref count);
                result.Capability = count > 1 ? "uia_partial" : "vision_only";
            }
            catch (Exception exception)
            {
                result.Warnings.Add("MSAA 树读取中断：" + exception.Message);
            }

            result.Tree = builder.ToString();
            result.ElementCount = count;
            if (count >= limit)
            {
                result.Truncated = true;
                result.Warnings.Add("MSAA 树达到 " + limit + " 个节点上限，已截断。");
            }

            return result;
        }

        private static void WalkChildren(
            IAccessible container,
            IAccessible parent,
            int childId,
            int depth,
            int maxDepth,
            int maxElements,
            StringBuilder builder,
            UiaSnapshotResult result,
            ref int count)
        {
            if (container == null || depth > maxDepth || count >= maxElements)
            {
                return;
            }

            object[] children;
            int obtained;
            try
            {
                int childCount = container.accChildCount;
                if (childCount <= 0)
                {
                    return;
                }

                children = new object[childCount];
                AccessibleChildren(container, 0, childCount, children, out obtained);
            }
            catch (Exception)
            {
                return;
            }

            for (int i = 0; i < obtained && count < maxElements; i++)
            {
                object child = children[i];
                if (child == null)
                {
                    continue;
                }

                var childAccessible = child as IAccessible;
                object childKey = child;
                IAccessible owner = childAccessible;
                if (childAccessible == null)
                {
                    // AccessibleChildren 对简单元素返回 int 子 id，名称 / 角色要向父对象查。
                    owner = parent;
                    childKey = child;
                }

                if (owner == null)
                {
                    continue;
                }

                int role;
                string name;
                int left;
                int top;
                int width;
                int height;
                int state;
                try
                {
                    role = RoleOf(owner, childKey);
                    name = NameOf(owner, childKey);
                    state = StateOf(owner, childKey);
                    owner.accLocation(out left, out top, out width, out height, childKey);
                }
                catch (Exception)
                {
                    continue;
                }

                if ((state & (int)StateSystemInvisible) != 0
                    || (state & (int)StateSystemOffscreen) != 0
                    || width <= 0
                    || height <= 0)
                {
                    continue;
                }

                string id = "m" + count.ToString(CultureInfo.InvariantCulture);
                count++;
                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(new string(' ', Math.Min(depth, 14) * 2));
                builder.Append('[').Append(id).Append("] ").Append(RoleName(role));
                if (!string.IsNullOrWhiteSpace(name))
                {
                    builder.Append(" \"").Append(Escape(name, 120)).Append('"');
                }

                builder.Append(" bounds=")
                    .Append(left.ToString(CultureInfo.InvariantCulture))
                    .Append(',')
                    .Append(top.ToString(CultureInfo.InvariantCulture))
                    .Append(' ')
                    .Append(width.ToString(CultureInfo.InvariantCulture))
                    .Append('x')
                    .Append(height.ToString(CultureInfo.InvariantCulture));
                builder.Append(" enabled=")
                    .Append((state & (int)StateSystemUnavailable) == 0 ? "1" : "0");
                builder.Append(" msaa=1");

                if (childAccessible != null)
                {
                    WalkChildren(
                        childAccessible,
                        childAccessible,
                        0,
                        depth + 1,
                        maxDepth,
                        maxElements,
                        builder,
                        result,
                        ref count);
                }
            }
        }

        private static int RoleOf(IAccessible accessible, object child)
        {
            object role = accessible.get_accRole(child);
            if (role is int)
            {
                return (int)role;
            }

            int parsed;
            return role != null && int.TryParse(role.ToString(), out parsed) ? parsed : 0;
        }

        private static string NameOf(IAccessible accessible, object child)
        {
            try
            {
                return accessible.get_accName(child);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static int StateOf(IAccessible accessible, object child)
        {
            try
            {
                object state = accessible.get_accState(child);
                return state is int ? (int)state : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static string RoleName(int role)
        {
            // oleacc.h 的 ROLE_SYSTEM_*：只翻常见角色，其余给数字，避免维护整张表。
            switch (role)
            {
                case 0x09: return "Window";
                case 0x0A: return "Client";
                case 0x0B: return "MenuBar";
                case 0x0C: return "MenuItem";
                case 0x0D: return "PopupMenu";
                case 0x0F: return "Pane";
                case 0x10: return "Grouping";
                case 0x11: return "Document";
                case 0x12: return "Alert";
                case 0x13: return "Frame";
                case 0x14: return "Text";
                case 0x15: return "CheckBox";
                case 0x16: return "RadioButton";
                case 0x17: return "ComboBox";
                case 0x18: return "DropList";
                case 0x19: return "ProgressBar";
                case 0x1A: return "Slider";
                case 0x1B: return "SpinButton";
                case 0x1C: return "Diagram";
                case 0x1D: return "Animation";
                case 0x1E: return "Equation";
                case 0x1F: return "Button";
                case 0x20: return "ButtonDropDown";
                case 0x21: return "ButtonMenu";
                case 0x22: return "ButtonDropDownGrid";
                case 0x23: return "WhiteSpace";
                case 0x24: return "PageTab";
                case 0x25: return "PropertyPage";
                case 0x26: return "Indicator";
                case 0x27: return "Graphic";
                case 0x28: return "StaticText";
                case 0x29: return "Text";
                case 0x2A: return "PushButton";
                case 0x2B: return "ToolBar";
                case 0x2C: return "StatusBar";
                case 0x2D: return "Table";
                case 0x2E: return "ColumnHeader";
                case 0x2F: return "RowHeader";
                case 0x30: return "Column";
                case 0x31: return "Row";
                case 0x32: return "Cell";
                case 0x33: return "Link";
                case 0x34: return "HelpBalloon";
                case 0x35: return "Character";
                case 0x36: return "List";
                case 0x37: return "ListItem";
                case 0x38: return "Outline";
                case 0x39: return "OutlineItem";
                case 0x3A: return "PageTabList";
                case 0x3B: return "Clock";
                default: return "Role" + role.ToString(CultureInfo.InvariantCulture);
            }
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

        [DllImport("oleacc.dll")]
        private static extern int AccessibleObjectFromWindow(
            IntPtr hwnd,
            uint id,
            ref Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out object accessible);

        [DllImport("oleacc.dll")]
        private static extern int AccessibleChildren(
            IAccessible container,
            int childStart,
            int childCount,
            [Out] object[] children,
            out int obtained);
    }
}
