using System;
using System.Collections.Generic;
using System.Linq;

namespace MiaoWu.Core.Documents
{
    /// <summary>中栏标签页类型。P4 直接增加“工具”标签，不改宿主结构。</summary>
    public enum DocumentTabKind
    {
        File,
        Diff,
        CommandOutput,
        ToolTimeline,

        /// <summary>右栏“查看文件”：工作区文件树，不参与配置持久化。</summary>
        FileBrowser,

        /// <summary>右栏“新建终端”：命令面板，不参与配置持久化。</summary>
        Terminal,

        /// <summary>右栏“版本历史”：工作区快照列表，不参与配置持久化。</summary>
        Versions,

        /// <summary>右栏“知识图谱”：知识库页面与内链的可视化，不参与配置持久化。</summary>
        KnowledgeGraph,

        /// <summary>
        /// 右栏“开始页”：从空白页抽出来的入口目录。它是一个标签，但不带关闭按钮、
        /// 不参与配置持久化；任一真实页面被选中或打开时自动收起，+/展开右栏时再打开。
        /// </summary>
        Start
    }

    /// <summary>
    /// 一个中栏标签。P2 只持久化打开集合与滚动位置，内容由对应的文档视图重建。
    /// </summary>
    public sealed class DocumentTab
    {
        public string Id { get; set; }

        public DocumentTabKind Kind { get; set; }

        public string Title { get; set; }

        /// <summary>文件标签的完整路径；Diff / 命令输出等静态标签为 null。</summary>
        public string FilePath { get; set; }

        public double ScrollOffset { get; set; }

        public bool IsFileTab
        {
            get { return Kind == DocumentTabKind.File && !string.IsNullOrEmpty(FilePath); }
        }

        public DocumentTab Clone()
        {
            return new DocumentTab
            {
                Id = Id,
                Kind = Kind,
                Title = Title,
                FilePath = FilePath,
                ScrollOffset = ScrollOffset
            };
        }

        public static DocumentTab CreateFile(string filePath, string title)
        {
            return new DocumentTab
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = DocumentTabKind.File,
                Title = title,
                FilePath = filePath
            };
        }

        public static DocumentTab CreateStatic(DocumentTabKind kind, string title, string id = null)
        {
            return new DocumentTab
            {
                Id = string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N") : id,
                Kind = kind,
                Title = title
            };
        }

        public override string ToString()
        {
            return Title ?? string.Empty;
        }
    }

    /// <summary>
    /// 标签行规则：每个标签固定 168 宽（图标 16 + 固定长度标题 100 + 关闭 24 + 内衬与缝），
    /// 6 间距、行尾 ＋；关闭后焦点落到相邻标签。文档标签与右栏功能页共用同一宽度，
    /// 标题超长只在自己的定宽里省略，标签不随标题伸缩。
    /// 数值来自 docs/02-ui-design.md 第 4、6、8.5 节。
    /// </summary>
    public static class TabStripPolicy
    {
        public const double TabWidth = 168;

        /// <summary>标题文本的固定宽度；短标题不会被撑宽，长标题以省略号收尾。</summary>
        public const double TabTitleWidth = 100;

        public const double TabHeight = 28;

        public const double TabGap = 6;

        public const double PlusButtonWidth = 28;

        public const int MaxTabs = 24;

        /// <summary>关闭第 index 个标签后应选中的下标；没有标签时返回 -1。</summary>
        public static int GetNextSelectionAfterClose(int closedIndex, int remainingCount)
        {
            if (remainingCount <= 0)
            {
                return -1;
            }

            if (closedIndex < 0)
            {
                return 0;
            }

            return Math.Min(closedIndex, remainingCount - 1);
        }
    }
}
