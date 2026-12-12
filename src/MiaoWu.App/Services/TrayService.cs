using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace MiaoWu.App.Services
{
    /// <summary>
    /// 托盘图标与菜单。关闭窗口后智能体继续在后台运行，托盘是唯一的可见入口。
    /// Win7 下必须 Visible=false + Dispose，否则会留下幽灵图标。
    /// </summary>
    public sealed class TrayService : IDisposable
    {
        private readonly NotifyIcon _icon;
        private readonly ToolStripMenuItem _showItem;
        private readonly ToolStripMenuItem _newSessionItem;
        private readonly ToolStripMenuItem _petItem;
        private readonly ToolStripMenuItem _stopComputerUseItem;

        /// <summary>
        /// 最近一条气泡的点击动作。不在 BalloonTipClosed 里清：新气泡顶掉旧气泡时，
        /// 旧气泡的关闭事件会把新气泡的动作一起抹掉；只在点击消费时清，或由下一次
        /// ShowBalloon 覆盖。
        /// </summary>
        private Action _balloonActivated;
        private bool _disposed;

        public TrayService(string tooltip)
        {
            // 低完整性进程的 Shell_NotifyIcon 会被系统拒绝（Access Denied），
            // 此时不创建幽灵 NotifyIcon，由 AppHost 降级为“最小化到任务栏”。
            IsAvailable = ProcessIntegrity.IsAtLeastMedium();
            if (!IsAvailable)
            {
                return;
            }

            Icon icon = LoadIcon();
            string text = NormalizeTooltip(tooltip);

            var menu = new ContextMenuStrip();
            _showItem = new ToolStripMenuItem("打开主窗口");
            _showItem.Click += (sender, args) => Raise(OpenRequested);
            menu.Items.Add(_showItem);

            _newSessionItem = new ToolStripMenuItem("新建会话");
            _newSessionItem.Click += (sender, args) => Raise(NewSessionRequested);
            menu.Items.Add(_newSessionItem);

            // 桌宠只用勾选态显示开/关，不自己翻转：状态以 config.json 为准。
            _petItem = new ToolStripMenuItem("桌面宠物");
            _petItem.Click += (sender, args) =>
            {
                ToolStripMenuItem item = sender as ToolStripMenuItem;
                if (item != null)
                {
                    item.Checked = !item.Checked;
                }

                Raise(PetToggleRequested);
            };
            menu.Items.Add(_petItem);

            // 电脑操作：关闭时禁用；停止与胶囊 / Ctrl+Alt+Shift+Q 等价。
            _stopComputerUseItem = new ToolStripMenuItem("停止电脑操作");
            _stopComputerUseItem.Enabled = false;
            _stopComputerUseItem.Click += (sender, args) => Raise(StopComputerUseRequested);
            menu.Items.Add(_stopComputerUseItem);

            menu.Items.Add(new ToolStripSeparator());

            var updateItem = new ToolStripMenuItem("检查更新");
            updateItem.Click += (sender, args) => Raise(CheckUpdateRequested);
            menu.Items.Add(updateItem);

            menu.Items.Add(new ToolStripSeparator());

            var exitItem = new ToolStripMenuItem("退出");
            exitItem.Click += (sender, args) => Raise(ExitRequested);
            menu.Items.Add(exitItem);

            _icon = new NotifyIcon
            {
                Icon = icon,
                Text = text,
                Visible = true,
                ContextMenuStrip = menu
            };
            _icon.DoubleClick += (sender, args) => Raise(OpenRequested);
            _icon.BalloonTipClicked += (sender, args) => RaiseBalloonActivated();
        }

        public event EventHandler OpenRequested;

        public event EventHandler NewSessionRequested;

        public event EventHandler CheckUpdateRequested;

        public event EventHandler PetToggleRequested;

        public event EventHandler StopComputerUseRequested;

        public event EventHandler ExitRequested;

        /// <summary>当前进程是否具备注册托盘图标的权限；false 时为低完整性/受限环境。</summary>
        public bool IsAvailable { get; private set; }

        public void ShowBalloon(string title, string text)
        {
            ShowBalloon(title, text, ToolTipIcon.Info, 3000, null);
        }

        /// <summary>
        /// 弹一条托盘气泡（Win10 起由系统显示成通知中心里的 toast）。
        /// 标题 / 正文按 Shell 的上限截断，<paramref name="activated"/> 是点击气泡时的动作。
        /// </summary>
        public void ShowBalloon(string title, string text, ToolTipIcon icon, int timeout, Action activated)
        {
            if (_disposed || _icon == null)
            {
                return;
            }

            _balloonActivated = activated;
            try
            {
                _icon.ShowBalloonTip(timeout, Truncate(title, 63), Truncate(text, 255), icon);
            }
            catch (Exception)
            {
                _balloonActivated = null;
            }
        }

        /// <summary>同步托盘里「桌面宠物」的勾选态。</summary>
        public void UpdatePetChecked(bool enabled)
        {
            if (_disposed || _petItem == null)
            {
                return;
            }

            try
            {
                _petItem.Checked = enabled;
            }
            catch (Exception)
            {
            }
        }

        /// <summary>电脑操作关闭时把「停止电脑操作」置灰。</summary>
        public void UpdateComputerUseEnabled(bool enabled)
        {
            if (_disposed || _stopComputerUseItem == null)
            {
                return;
            }

            try
            {
                _stopComputerUseItem.Enabled = enabled;
            }
            catch (Exception)
            {
            }
        }

        /// <summary>更新悬停提示；Win7 的 NotifyIcon.Text 上限 63 字符，超长截断。</summary>
        public void UpdateTooltip(string tooltip)
        {
            if (_disposed || _icon == null)
            {
                return;
            }

            try
            {
                _icon.Text = NormalizeTooltip(tooltip);
            }
            catch (Exception)
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                if (_icon != null)
                {
                    _icon.Visible = false;
                    _icon.Dispose();
                }
            }
            catch (Exception)
            {
            }
        }

        private void Raise(EventHandler handler)
        {
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }

        /// <summary>点击气泡：只消费一次，回调里再抛异常也不能落进 WinForms 的消息循环。</summary>
        private void RaiseBalloonActivated()
        {
            Action activated = _balloonActivated;
            _balloonActivated = null;
            if (activated == null)
            {
                return;
            }

            try
            {
                activated();
            }
            catch (Exception)
            {
            }
        }

        /// <summary>Shell 对气泡标题 / 正文有长度上限，超长会被拒；截断后加省略号。</summary>
        private static string Truncate(string value, int maxLength)
        {
            string text = (value ?? string.Empty).Trim();
            if (text.Length <= maxLength)
            {
                return text;
            }

            return text.Substring(0, maxLength - 1) + "…";
        }

        private static Icon LoadIcon()
        {
            try
            {
                string path = Process.GetCurrentProcess().MainModule.FileName;
                Icon icon = Icon.ExtractAssociatedIcon(path);
                if (icon != null)
                {
                    return icon;
                }
            }
            catch (Exception)
            {
            }

            return SystemIcons.Application;
        }

        private static string NormalizeTooltip(string tooltip)
        {
            string text = string.IsNullOrWhiteSpace(tooltip) ? "MiaoWu" : tooltip;
            return text.Length > 63 ? text.Substring(0, 63) : text;
        }
    }
}
