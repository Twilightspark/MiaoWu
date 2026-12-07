using System;
using System.Globalization;
using MiaoWu.App.Mvvm;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 设置页的行内整数编辑（与「宠物大小」同一套交互）：收起态是一段只读文字
    /// 「8 个」，点一下才变成输入框；Enter / 失焦保存，Esc 取消。
    /// </summary>
    /// <remarks>
    /// 读取与写回都交给宿主提供的委托，值域在这里夹取，避免页面里再写一套校验。
    /// </remarks>
    public sealed class InlineNumberEditor : ObservableObject, IInlineEditor
    {
        private readonly Func<int> _read;
        private readonly Action<int> _write;
        private readonly int _min;
        private readonly int _max;
        private readonly string _unit;
        private bool _isEditing;
        private string _editText;

        public InlineNumberEditor(
            Func<int> read,
            Action<int> write,
            int min,
            int max,
            string unit)
        {
            if (read == null)
            {
                throw new ArgumentNullException(nameof(read));
            }

            _read = read;
            _write = write;
            _min = min;
            _max = max;
            _unit = unit ?? string.Empty;
            BeginEditCommand = new RelayCommand(BeginEdit);
        }

        /// <summary>点只读文字进入编辑。</summary>
        public RelayCommand BeginEditCommand { get; }

        /// <summary>收起态显示的文字，例如「8 个」/「512 MB」。</summary>
        public string Display
        {
            get
            {
                return _read().ToString(CultureInfo.InvariantCulture)
                    + (_unit.Length == 0 ? string.Empty : " " + _unit);
            }
        }

        public bool IsEditing
        {
            get { return _isEditing; }
            private set
            {
                if (SetProperty(ref _isEditing, value))
                {
                    OnPropertyChanged(nameof(IsReading));
                }
            }
        }

        /// <summary>给 XAML 的反向可见性用：收起态显示数字，输入态显示输入框。</summary>
        public bool IsReading
        {
            get { return !_isEditing; }
        }

        /// <summary>输入框里的草稿（只有数字，不带单位）。</summary>
        public string EditText
        {
            get { return _editText; }
            set { SetProperty(ref _editText, value); }
        }

        /// <summary>把当前值填进输入框并进入编辑态，由视图聚焦并全选。</summary>
        public void BeginEdit()
        {
            if (IsEditing)
            {
                return;
            }

            EditText = _read().ToString(CultureInfo.InvariantCulture);
            IsEditing = true;
        }

        /// <summary>
        /// 提交输入：允许「8」「8 个」「8个」这几种写法，越界夹到值域；
        /// 解析不出数字就保持原值并退出编辑。
        /// </summary>
        public void CommitEdit()
        {
            if (!IsEditing)
            {
                return;
            }

            int value;
            bool parsed = TryParse(EditText, out value);
            IsEditing = false;
            EditText = null;

            if (!parsed)
            {
                OnPropertyChanged(nameof(Display));
                return;
            }

            int clamped = Math.Max(_min, Math.Min(_max, value));
            if (clamped != _read() && _write != null)
            {
                _write(clamped);
            }

            OnPropertyChanged(nameof(Display));
        }

        /// <summary>放弃输入（Esc 或重新打开设置）：回到只读数字，不改设置。</summary>
        public void CancelEdit()
        {
            if (!IsEditing && EditText == null)
            {
                return;
            }

            IsEditing = false;
            EditText = null;
            OnPropertyChanged(nameof(Display));
        }

        /// <summary>外部（settings_set / 会话切换）改过值后刷新只读文字。</summary>
        public void Refresh()
        {
            OnPropertyChanged(nameof(Display));
        }

        /// <summary>解析输入；尾部允许跟单位，前后空白忽略，非整数返回 false。</summary>
        private bool TryParse(string text, out int value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string raw = text.Trim();
            if (_unit.Length > 0)
            {
                raw = raw.Replace(" ", string.Empty);
                if (raw.EndsWith(_unit, StringComparison.OrdinalIgnoreCase))
                {
                    raw = raw.Substring(0, raw.Length - _unit.Length);
                }
            }

            int parsed;
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
            {
                return false;
            }

            value = parsed;
            return true;
        }
    }
}
