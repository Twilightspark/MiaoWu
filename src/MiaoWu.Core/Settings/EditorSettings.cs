namespace MiaoWu.Core.Settings
{
    /// <summary>
    /// 右栏编辑器的用户偏好（<c>ui.editor</c>）。自动保存默认关闭：
    /// 打开后正文改动静默一段时间就落盘，关闭时只由保存按钮 / Ctrl+S 写文件。
    /// </summary>
    public sealed class EditorSettings
    {
        /// <summary>自动保存。默认 <c>false</c>，与设置 → 通用 → 侧边栏里“关”一致。</summary>
        public bool AutoSave { get; set; }

        public EditorSettings Clone()
        {
            return new EditorSettings { AutoSave = AutoSave };
        }
    }
}
