using System;
using System.Globalization;
using MiaoWu.App.Mvvm;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 设置页的行内小数编辑（与「宠物大小」同一套交互）：收起态是「0.90」这样的
    /// 只读文字，点一下变成输入框；Enter / 失焦保存，Esc 取消。
    /// </summary>
    /// <remarks>
    /// 值域在提交时夹取，输入允许 0.9 / .9 / 0,9 这几种写法。
    /// </remarks>
    public sealed class InlineDecimalEditor : ObservableObject, IInlineEditor
    {
        private readonly Func<double> _read;
        private readonly Action<double> _write;
        private readonly double _min;
        private readonly double _max;
        private bool _isEditing;
        private string _editText;

        public InlineDecimalEditor(
            Func<double> read,
            Action<double> write,
            double min,
            double max)
        {
            if (read == null)
            {
                throw new ArgumentNullException(nameof(read));
            }

            _read = read;
            _write = write;
            _min = min;
            _max = max;
            BeginEditCommand = new RelayCommand(BeginEdit);
        }

        /// <summary>点只读文字进入编辑。</summary>
        public RelayCommand BeginEditCommand { get; }

        /// <summary>收起态显示的文字：两位小数。</summary>
        public string Display
        {
            get { return _read().ToString("0.00", CultureInfo.InvariantCulture); }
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

            EditText = _read().ToString("0.##", CultureInfo.InvariantCulture);
            IsEditing = true;
        }

        /// <summary>提交输入：解析不出数字就保持原值并退出编辑，越界夹到值域。</summary>
        public void CommitEdit()
        {
            if (!IsEditing)
            {
                return;
            }

            double value;
            bool parsed = TryParse(EditText, out value);
            IsEditing = false;
            EditText = null;

            if (!parsed)
            {
                OnPropertyChanged(nameof(Display));
                return;
            }

            double clamped = Math.Max(_min, Math.Min(_max, value));
            if (Math.Abs(clamped - _read()) > 0.0005 && _write != null)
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

        /// <summary>外部（settings_set / 托盘）改过值后刷新只读文字。</summary>
        public void Refresh()
        {
            OnPropertyChanged(nameof(Display));
        }

        /// <summary>解析输入；允许前后空白与逗号小数点，非数字返回 false。</summary>
        private static bool TryParse(string text, out double value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string raw = text.Trim().Replace(',', '.');
            double parsed;
            if (!double.TryParse(
                raw,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out parsed)
                || double.IsNaN(parsed)
                || double.IsInfinity(parsed))
            {
                return false;
            }

            value = parsed;
            return true;
        }
    }
}
