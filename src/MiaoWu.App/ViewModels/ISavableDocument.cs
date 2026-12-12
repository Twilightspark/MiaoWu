namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 可保存的文档内容（文本编辑器 / Markdown 编辑器）。
    /// 画布用它决定操作栏右侧是否出现保存按钮，并把 Ctrl+S 转给当前标签。
    /// </summary>
    public interface ISavableDocument
    {
        /// <summary>当前文件是否允许保存（只读、过大、二进制时为 false）。</summary>
        bool CanSave { get; }

        /// <summary>是否有未保存的修改。</summary>
        bool IsDirty { get; }

        /// <summary>保存按钮的提示文字。</summary>
        string SaveToolTip { get; }

        /// <summary>请求保存（内部异步落盘，失败写状态行）。</summary>
        void RequestSave();

        /// <summary>最近一次读到 / 写入的磁盘时间戳（UTC），画布用它区分“自己刚保存”与“外部修改”。</summary>
        System.DateTime DiskStampUtc { get; }

        /// <summary>最近一次读到 / 写入的磁盘字节数。</summary>
        long DiskLength { get; }
    }
}
