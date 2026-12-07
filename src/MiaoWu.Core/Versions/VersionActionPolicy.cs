using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Versions
{
    /// <summary>右栏版本页「删除版本」会被什么挡住。</summary>
    public enum VersionDeleteBlock
    {
        /// <summary>可以删除（真正能不能删仍由存储层的叶子 / 根规则裁决）。</summary>
        None = 0,

        /// <summary>当前分支 head：先从更新的版本开始删，或切到别的分支。</summary>
        Current = 1,

        /// <summary>已固定：固定的版本不参与自动清理，也不允许手动删除。</summary>
        Pinned = 2
    }

    /// <summary>新建分支时名字不合格的原因；文案由 App 层映射到 Strings。</summary>
    public enum VersionBranchNameProblem
    {
        None = 0,
        Empty = 1,
        TooLong = 2,
        Invalid = 3,
        Duplicate = 4
    }

    /// <summary>
    /// 右栏版本页的纯规则：哪些版本能删、新分支名能不能用。
    /// 只做判定不碰存储，单测直接覆盖；真正的写入仍由
    /// <see cref="IWorkspaceVersionService"/> 再校验一遍（服务端是最终裁判）。
    /// </summary>
    public static class VersionActionPolicy
    {
        /// <summary>当前版本与已固定的版本都不在右栏提供删除入口。</summary>
        public static VersionDeleteBlock EvaluateDelete(bool isPinned, bool isCurrent)
        {
            if (isCurrent)
            {
                return VersionDeleteBlock.Current;
            }

            return isPinned ? VersionDeleteBlock.Pinned : VersionDeleteBlock.None;
        }

        /// <summary>能不能删：<see cref="EvaluateDelete"/> 为 <see cref="VersionDeleteBlock.None"/>。</summary>
        public static bool CanDelete(bool isPinned, bool isCurrent)
        {
            return EvaluateDelete(isPinned, isCurrent) == VersionDeleteBlock.None;
        }

        /// <summary>
        /// 新建分支名的判定：空 / 超长 / 字符不合 <see cref="VersionBranchNames"/> / 已有同名。
        /// 同名按不区分大小写算——两个只差大小写的分支并排出现在下拉里只会让人误点，
        /// 存储层虽然区分大小写，界面先挡掉。
        /// </summary>
        public static VersionBranchNameProblem EvaluateBranchName(
            string name,
            IEnumerable<string> existingNames)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return VersionBranchNameProblem.Empty;
            }

            string value = name.Trim();
            if (value.Length > VersionBranchNames.MaxLength)
            {
                return VersionBranchNameProblem.TooLong;
            }

            // 前后空白也算非法：下拉里显示的名字必须与 refs 里存下的完全一致。
            if (!string.Equals(value, name, StringComparison.Ordinal)
                || !VersionBranchNames.IsValid(value))
            {
                return VersionBranchNameProblem.Invalid;
            }

            if (existingNames != null)
            {
                foreach (string existing in existingNames)
                {
                    if (string.Equals(existing, value, StringComparison.OrdinalIgnoreCase))
                    {
                        return VersionBranchNameProblem.Duplicate;
                    }
                }
            }

            return VersionBranchNameProblem.None;
        }
    }
}
