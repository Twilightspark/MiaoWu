namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 窗口右下角的一次性轻提示（导入失败等操作结果）：只读文本、不接受操作，
    /// 由主壳在 5 秒后移除。审批 / 提问不走这里，仍由 <see cref="NotificationViewModel"/> 覆盖输入卡。
    /// </summary>
    public sealed class ToastViewModel
    {
        public ToastViewModel(string title, string message)
        {
            Title = title ?? string.Empty;
            Message = message ?? string.Empty;
        }

        public string Title { get; }

        public string Message { get; }

        public bool HasMessage
        {
            get { return !string.IsNullOrWhiteSpace(Message); }
        }

        /// <summary>读屏用：标题与正文合成一句，避免两个独立文本节点被跳读。</summary>
        public string AutomationName
        {
            get { return HasMessage ? Title + "。" + Message : Title; }
        }
    }
}
