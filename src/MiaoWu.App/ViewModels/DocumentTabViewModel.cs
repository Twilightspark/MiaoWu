using System;
using System.IO;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Resources;
using MiaoWu.Core.Documents;

namespace MiaoWu.App.ViewModels
{
    /// <summary>中栏的一个标签：持久化模型 + 当前内容。</summary>
    public sealed class DocumentTabViewModel : ObservableObject
    {
        private readonly CanvasViewModel _owner;
        private DocumentContentViewModel _content;
        private bool _isSelected;

        public DocumentTabViewModel(
            CanvasViewModel owner,
            DocumentTab model,
            DocumentContentViewModel content,
            string toolTip)
        {
            _owner = owner;
            Model = model;
            _content = content;
            ToolTip = toolTip ?? model.Title ?? string.Empty;

            CloseCommand = new RelayCommand(() => _owner.CloseTab(this));
            ActivateCommand = new RelayCommand(() => _owner.SelectedTab = this);
        }

        public DocumentTab Model { get; }

        public string Id
        {
            get { return Model.Id; }
        }

        public DocumentTabKind Kind
        {
            get { return Model.Kind; }
        }

        public string Title
        {
            get { return Model.Title; }
        }

        public string FilePath
        {
            get { return Model.FilePath; }
        }

        public bool IsFileTab
        {
            get { return Model.IsFileTab; }
        }

        /// <summary>开始页标签：没有关闭按钮，选中任何真实页面时自动收起。</summary>
        public bool IsStart
        {
            get { return Kind == DocumentTabKind.Start; }
        }

        /// <summary>开始页不是内容页，不给关闭按钮；Ctrl+W 也不作用于它。</summary>
        public bool ShowCloseButton
        {
            get { return !IsStart; }
        }

        /// <summary>文件 / diff / 命令输出：沿用中栏文档操作栏与查找条。</summary>
        public bool IsDocumentTab
        {
            get
            {
                return Kind == DocumentTabKind.File
                    || Kind == DocumentTabKind.Diff
                    || Kind == DocumentTabKind.CommandOutput;
            }
        }

        /// <summary>右栏功能页：文件树 / 终端 / 版本，不写配置、不参与查找。</summary>
        public bool IsFunctionTab
        {
            get { return !IsDocumentTab; }
        }

        public string ToolTip { get; private set; }

        /// <summary>上次读取时文件的最后写入时间（UTC），与 <see cref="LastLength"/> 一起判断磁盘变化。</summary>
        public DateTime LastWriteUtc { get; private set; }

        public long LastLength { get; private set; }

        public bool HasFileStamp { get; private set; }

        /// <summary>在开始读取前记录磁盘戳；读不到就保持“没有戳”，定时检查会跳过这个标签。</summary>
        public void CaptureFileStamp()
        {
            if (!IsFileTab || string.IsNullOrEmpty(FilePath))
            {
                return;
            }

            try
            {
                var info = new FileInfo(FilePath);
                if (!info.Exists)
                {
                    HasFileStamp = false;
                    return;
                }

                LastWriteUtc = info.LastWriteTimeUtc;
                LastLength = info.Length;
                HasFileStamp = true;
            }
            catch (Exception)
            {
                HasFileStamp = false;
            }
        }

        /// <summary>编辑器保存成功后同步标签的磁盘戳，下一轮检查就不会把这次保存当成“外部修改”重载。</summary>
        public void UpdateFileStamp(DateTime lastWriteUtc, long length)
        {
            LastWriteUtc = lastWriteUtc;
            LastLength = length;
            HasFileStamp = true;
        }

        public DocumentContentViewModel Content
        {
            get { return _content; }
            private set
            {
                if (ReferenceEquals(_content, value))
                {
                    return;
                }

                _content = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(MetaText));
            }
        }

        public string MetaText
        {
            get { return _content == null ? string.Empty : _content.MetaText; }
        }

        public bool IsSelected
        {
            get { return _isSelected; }
            set { SetProperty(ref _isSelected, value); }
        }

        public string AutomationName
        {
            get { return Title + " 标签"; }
        }

        public string CloseToolTip
        {
            get { return Strings.CloseTab; }
        }

        public RelayCommand CloseCommand { get; }

        public RelayCommand ActivateCommand { get; }

        public void ReplaceContent(DocumentContentViewModel content)
        {
            Content = content;
        }

        /// <summary>页签被选中时把激活信号转给内容；内容自己决定是否重读。</summary>
        public void ActivateContent()
        {
            if (_content != null)
            {
                _content.OnActivated();
            }
        }

        public void NotifyMetaChanged()
        {
            OnPropertyChanged(nameof(MetaText));
        }

        /// <summary>文件在磁盘上重命名后同步标签路径与标题。</summary>
        public void ApplyRename(string filePath, string title)
        {
            Model.FilePath = filePath;
            Model.Title = title ?? string.Empty;
            ToolTip = title ?? string.Empty;
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(FilePath));
            OnPropertyChanged(nameof(ToolTip));
            OnPropertyChanged(nameof(AutomationName));
        }
    }
}
