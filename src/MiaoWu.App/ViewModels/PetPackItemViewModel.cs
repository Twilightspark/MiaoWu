using System;
using System.Globalization;
using MiaoWu.App.Mvvm;
using MiaoWu.Infrastructure.Pets;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 设置 → 宠物 → 扩展动作 里的一行：一个远程动作包。
    ///
    /// 一行的状态只有四种：未安装（下载）、已安装未启用（启用 / 删除）、
    /// 已安装已启用（停用 / 删除）、下载中（按钮文字「正在下载 N%」）。
    /// 按钮文字与可见性都由这几个布尔量算出来，模板里不再写触发器；
    /// 行内只留名称，下载进度不另起一行。
    /// </summary>
    public sealed class PetPackItemViewModel : ObservableObject
    {
        private readonly Action<PetPackItemViewModel> _install;
        private readonly Action<PetPackItemViewModel> _remove;
        private readonly Action<PetPackItemViewModel> _toggle;

        private bool _installed;
        private bool _enabled;
        private bool _busy;
        private string _status;
        private double _progress;

        public PetPackItemViewModel(
            PetPackInfo info,
            Action<PetPackItemViewModel> install,
            Action<PetPackItemViewModel> remove,
            Action<PetPackItemViewModel> toggle)
        {
            Info = info ?? throw new ArgumentNullException(nameof(info));
            _install = install;
            _remove = remove;
            _toggle = toggle;

            ToggleCommand = new RelayCommand(() => _toggle?.Invoke(this));
            ActionCommand = new RelayCommand(
                () =>
                {
                    if (_busy)
                    {
                        return;
                    }

                    if (_installed)
                    {
                        _remove?.Invoke(this);
                    }
                    else
                    {
                        _install?.Invoke(this);
                    }
                },
                () => !_busy);
        }

        public PetPackInfo Info { get; }

        public string Id
        {
            get { return Info.Id; }
        }

        public string Title
        {
            get { return Info.Title; }
        }

        public bool Installed
        {
            get { return _installed; }
            set
            {
                if (SetProperty(ref _installed, value))
                {
                    RaiseState();
                }
            }
        }

        public bool Enabled
        {
            get { return _enabled; }
            set
            {
                if (SetProperty(ref _enabled, value))
                {
                    RaiseState();
                }
            }
        }

        public bool Busy
        {
            get { return _busy; }
            set
            {
                if (SetProperty(ref _busy, value))
                {
                    RaiseState();
                }
            }
        }

        /// <summary>下载进度 0..1，只在 Busy 时并进按钮文字。</summary>
        public double Progress
        {
            get { return _progress; }
            set
            {
                if (SetProperty(ref _progress, value))
                {
                    OnPropertyChanged(nameof(ActionText));
                }
            }
        }

        /// <summary>失败原因；空表示没有额外信息。</summary>
        public string Status
        {
            get { return _status; }
        }

        public bool HasStatus
        {
            get { return !string.IsNullOrEmpty(Status); }
        }

        public string ToggleText
        {
            get { return _enabled ? "已启用" : "已停用"; }
        }

        public bool ShowToggle
        {
            get { return _installed; }
        }

        public string ActionText
        {
            get
            {
                if (_busy)
                {
                    return "正在下载 " + Math.Round(_progress * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
                }

                return _installed ? "删除" : "下载";
            }
        }

        public RelayCommand ToggleCommand { get; }

        public RelayCommand ActionCommand { get; }

        /// <summary>由宿主写入一次性提示（例如「下载失败：…」）；null 清空。</summary>
        public void SetStatus(string text)
        {
            _status = string.IsNullOrWhiteSpace(text) ? null : text;
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(HasStatus));
        }

        private void RaiseState()
        {
            OnPropertyChanged(nameof(ToggleText));
            OnPropertyChanged(nameof(ShowToggle));
            OnPropertyChanged(nameof(ActionText));
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(HasStatus));
            ActionCommand.RaiseCanExecuteChanged();
        }
    }
}
