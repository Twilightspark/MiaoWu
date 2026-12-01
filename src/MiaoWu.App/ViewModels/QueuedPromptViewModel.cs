using System;
using System.Collections.ObjectModel;
using System.Text;
using MiaoWu.App.Mvvm;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Input;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 输入卡上方排队条里的一条消息。数据来自会话排队区（<see cref="AgentQueuedInput"/>），
    /// 不是消息流里的用户气泡：只有轮次真正领取它之后才进 <c>Items</c>。
    /// <para>
    /// 「已插入」的行是已经人工插到当前轮次下一步、正在等这一步结束的输入；它不能再撤回，
    /// 也不参与普通排队，只在队列条里保留一条状态回执，等 <c>MessageStarted</c> 到达后移除。
    /// </para>
    /// </summary>
    public sealed class QueuedPromptViewModel : ObservableObject
    {
        private bool _isSteering;
        private bool _showSeparator;
        private bool _showLead;
        private bool _isEditing;
        private string _text;
        private string _preview;
        private string _editText;

        public QueuedPromptViewModel(AgentQueuedInput input)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            MessageId = input.MessageId ?? string.Empty;
            _text = input.Text ?? string.Empty;
            Timestamp = input.CreatedAt;
            _preview = BuildPreview(_text, input.Blocks);
            _editText = _text;
            Images = new ObservableCollection<ChatImageViewModel>();

            if (input.Blocks != null)
            {
                foreach (AgentContentBlock block in input.Blocks)
                {
                    if (block == null
                        || !string.Equals(block.Type, "image", StringComparison.Ordinal)
                        || string.IsNullOrEmpty(block.Data))
                    {
                        continue;
                    }

                    var source = ChatImageViewModel.Decode(block.Data);
                    if (source != null)
                    {
                        Images.Add(new ChatImageViewModel(source, block.MimeType));
                    }
                }
            }

            _isSteering = input.IsSteering;
        }

        public string MessageId { get; }

        public string Text
        {
            get { return _text; }
        }

        public DateTimeOffset Timestamp { get; }

        /// <summary>单行预览；文字为空时退回「（图片）」。</summary>
        public string Preview
        {
            get { return _preview; }
        }

        /// <summary>行内编辑中的草稿；保存后由队列快照刷新回 <see cref="Text"/>。</summary>
        public string EditText
        {
            get { return _editText; }
            set { SetProperty(ref _editText, value); }
        }

        /// <summary>是否正在编辑这条排队消息。编辑行里不显示插入 / 撤回。</summary>
        public bool IsEditing
        {
            get { return _isEditing; }
        }

        public bool CanAct
        {
            get { return !_isSteering && !_isEditing; }
        }

        public ObservableCollection<ChatImageViewModel> Images { get; }

        public bool HasImages
        {
            get { return Images.Count > 0; }
        }

        /// <summary>已经人工插到当前轮次下一步，正在等这一步结束。</summary>
        public bool IsSteering
        {
            get { return _isSteering; }
        }

        public string StatusText
        {
            get { return _isSteering ? "已插入，等待当前步骤结束" : null; }
        }

        public bool HasStatus
        {
            get { return _isSteering; }
        }

        /// <summary>多行队列里除第一行外都画一条分隔线；由宿主在重建时写入。</summary>
        public bool ShowSeparator
        {
            get { return _showSeparator; }
            internal set { SetProperty(ref _showSeparator, value); }
        }

        /// <summary>只有一条排队消息时，行首带队列图标（多条时图标在数量头上）。</summary>
        public bool ShowLead
        {
            get { return _showLead; }
            internal set { SetProperty(ref _showLead, value); }
        }

        public string AutomationName
        {
            get
            {
                string text = string.IsNullOrWhiteSpace(Preview) ? "图片消息" : Preview;
                return _isSteering ? "已插入的排队消息：" + text : "排队消息：" + text;
            }
        }

        /// <summary>用同一 id 的新快照刷新状态；编辑保存后文字也会随之更新。</summary>
        internal void Apply(AgentQueuedInput input)
        {
            if (input == null)
            {
                return;
            }

            if (!string.Equals(_text, input.Text ?? string.Empty, StringComparison.Ordinal))
            {
                _text = input.Text ?? string.Empty;
                _preview = BuildPreview(_text, input.Blocks);
                OnPropertyChanged(nameof(Text));
                OnPropertyChanged(nameof(Preview));
                OnPropertyChanged(nameof(AutomationName));
            }

            if (_isSteering == input.IsSteering)
            {
                return;
            }

            _isSteering = input.IsSteering;
            if (_isSteering && _isEditing)
            {
                _isEditing = false;
                OnPropertyChanged(nameof(IsEditing));
            }

            OnPropertyChanged(nameof(IsSteering));
            OnPropertyChanged(nameof(CanAct));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(HasStatus));
            OnPropertyChanged(nameof(AutomationName));
        }

        /// <summary>进入行内编辑；已插入 / 已在编辑的行不再重复进入。</summary>
        internal bool BeginEdit()
        {
            if (_isSteering || _isEditing)
            {
                return false;
            }

            _isEditing = true;
            _editText = _text;
            OnPropertyChanged(nameof(IsEditing));
            OnPropertyChanged(nameof(CanAct));
            OnPropertyChanged(nameof(EditText));
            return true;
        }

        /// <summary>放弃这次编辑，恢复排队里的原文。</summary>
        internal void CancelEdit()
        {
            if (!_isEditing)
            {
                return;
            }

            _isEditing = false;
            _editText = _text;
            OnPropertyChanged(nameof(IsEditing));
            OnPropertyChanged(nameof(CanAct));
            OnPropertyChanged(nameof(EditText));
        }

        /// <summary>保存成功：退出编辑态，文字由随后的队列快照刷新。</summary>
        internal void EndEdit()
        {
            if (!_isEditing)
            {
                return;
            }

            _isEditing = false;
            OnPropertyChanged(nameof(IsEditing));
            OnPropertyChanged(nameof(CanAct));
        }

        private static string BuildPreview(string text, System.Collections.Generic.IReadOnlyList<AgentContentBlock> blocks)
        {
            string source = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            var builder = new StringBuilder(source.Length);
            bool space = false;
            foreach (char ch in source)
            {
                if (char.IsWhiteSpace(ch))
                {
                    space = true;
                    continue;
                }

                if (space && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                space = false;
                builder.Append(ch);
            }

            if (builder.Length > 0)
            {
                return builder.ToString();
            }

            if (blocks != null)
            {
                foreach (AgentContentBlock block in blocks)
                {
                    if (block != null
                        && string.Equals(block.Type, "image", StringComparison.Ordinal)
                        && !string.IsNullOrEmpty(block.Data))
                    {
                        return "（图片）";
                    }
                }
            }

            return string.Empty;
        }
    }
}
