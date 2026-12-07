namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 设置页行内数值编辑的公共契约（整数 / 小数两套实现）：视图只关心
    /// 「是否处于编辑态」「草稿文本」以及提交 / 取消，读写在编辑器内部完成。
    /// </summary>
    public interface IInlineEditor
    {
        bool IsEditing { get; }

        string EditText { get; set; }

        void BeginEdit();

        void CommitEdit();

        void CancelEdit();

        void Refresh();
    }
}
