using System;
using System.Collections.Generic;
using MiaoWu.Core.Conversations;

namespace MiaoWu.Core.Workspaces
{
    /// <summary>
    /// 工作区遍历的目录忽略名单：文件视图 / <c>@</c> 索引、<c>glob</c> / <c>grep</c> 与版本扫描
    /// 共用同一份，避免成员漂移（以前 <c>.hg</c> 只有 grep 有、<c>TestResults</c> 只有索引与版本
    /// 扫描有、glob 连 <c>.svn</c> / <c>.vs</c> / <c>.artifacts</c> / <c>packages</c> 都不排）。
    /// </summary>
    public static class WorkspaceIgnorePolicy
    {
        /// <summary>非点号的构建 / 依赖目录，以及点号的 VCS / IDE / 产物目录。</summary>
        private static readonly HashSet<string> Directories = new HashSet<string>(
            new[]
            {
                ".git", ".svn", ".hg", ".vs", ".artifacts",
                "node_modules", "packages", "bin", "obj", "TestResults",
                "$RECYCLE.BIN", "System Volume Information"
            },
            StringComparer.OrdinalIgnoreCase);

        /// <summary>是否工作区数据目录（<c>.miaowu</c>，以及旧名 <c>.agent</c>）。</summary>
        public static bool IsDataDirectoryName(string name)
        {
            return AgentWorkspaceLayout.IsDataDirectoryName(name);
        }

        /// <summary>
        /// 遍历时是否跳过这个名字的目录：工作区数据目录 + VCS / IDE / 构建 / 依赖目录。
        /// 数据目录整个跳过（不只看 <c>sessions</c> / <c>cache</c> 几个子目录）：
        /// 否则 <c>grep</c> 会递归 <c>versions</c> 的 Deflate blob 与 <c>goals</c>，
        /// 既烧掉扫描预算，也可能把旧版本内容当成工作区文本返回。
        /// </summary>
        public static bool ShouldSkipDirectory(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            return IsDataDirectoryName(name) || Directories.Contains(name);
        }
    }
}
