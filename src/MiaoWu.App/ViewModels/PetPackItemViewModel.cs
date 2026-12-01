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
    /// 已安装已启用（停用 / 删除）、下载中（进度）。按钮文字与可见性都由
    /// 这几个布尔量算出来，模板里不再写触发器。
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

        /// <summary>副标题：版本、体积、片段数、简介合成一行，够看就不用再点开。</summary>
        public string Subtitle
        {
            get
            {
                string text = "v" + Info.Version.ToString(CultureInfo.InvariantCulture)
                    + " · " + Info.SizeText;
                if (Info.Clips > 0)
                {
                    text += " · " + Info.Clips + " 个动作";
                }

                if (!string.IsNullOrWhiteSpace(Info.Description))
                {
                    text += " · " + Info.Description;
                }

                return text;
            }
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

        /// <summary>下载进度 0..1，只在 Busy 时显示成百分比。</summary>
        public double Progress
        {
            get { return _progress; }
            set
            {
                if (SetProperty(ref _progress, value))
                {
                    OnPropertyChanged(nameof(Status));
                }
            }
        }

        /// <summary>失败原因或下载进度；空表示没有额外信息。</summary>
        public string Status
        {
            get
            {
                if (_busy)
                {
                    return "正在下载 " + Math.Round(_progress * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
                }

                return _status;
            }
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
                    return "下载中";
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
