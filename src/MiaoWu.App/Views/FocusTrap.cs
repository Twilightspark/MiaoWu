using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 浮层的焦点陷阱：收集可视树里的可聚焦元素、Tab / Shift+Tab 在容器内循环。
    /// 关闭确认、通用确认与设置浮层共用这一份，避免三处各写一遍（改一处忘另一处）。
    /// </summary>
    internal static class FocusTrap
    {
        /// <summary>按可视树顺序收集可聚焦元素（可见、可用、是 Tab 停靠点）。</summary>
        public static List<UIElement> CollectFocusable(DependencyObject root)
        {
            var result = new List<UIElement>();
            if (root != null)
            {
                Collect(root, result);
            }

            return result;
        }

        /// <summary>
        /// 处理一次 Tab：最后一个元素上 Tab 回到第一个，第一个元素上 Shift+Tab 到最后一个，
        /// 焦点不在容器内时落到首 / 尾。返回 true 表示已经吃掉这次按键。
        /// </summary>
        public static bool MoveFocus(DependencyObject root, bool shift)
        {
            List<UIElement> focusable = CollectFocusable(root);
            if (focusable.Count == 0)
            {
                return false;
            }

            UIElement focused = Keyboard.FocusedElement as UIElement;
            int index = focused == null ? -1 : focusable.IndexOf(focused);

            if (index < 0)
            {
                focusable[shift ? focusable.Count - 1 : 0].Focus();
                return true;
            }

            if (!shift && index == focusable.Count - 1)
            {
                focusable[0].Focus();
                return true;
            }

            if (shift && index == 0)
            {
                focusable[focusable.Count - 1].Focus();
                return true;
            }

            return false;
        }

        /// <summary>把焦点放到容器内的第一个（或最后一个）可聚焦元素；没有可聚焦元素时返回 false。</summary>
        public static bool FocusEdge(DependencyObject root, bool last)
        {
            List<UIElement> focusable = CollectFocusable(root);
            if (focusable.Count == 0)
            {
                return false;
            }

            focusable[last ? focusable.Count - 1 : 0].Focus();
            return true;
        }

        private static void Collect(DependencyObject parent, List<UIElement> result)
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                var element = child as UIElement;
                if (element != null)
                {
                    var control = element as Control;
                    bool focusable = element.Focusable
                        && element.IsVisible
                        && element.IsEnabled
                        && (control == null || control.IsTabStop);
                    if (focusable)
                    {
                        result.Add(element);
                    }
                }

                Collect(child, result);
            }
        }
    }
}
