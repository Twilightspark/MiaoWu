using System;
using MiaoWu.Core.Text;

namespace MiaoWu.Core.Versions
{
    /// <summary>一个文件在一轮里的改动计数；行数缺失时 <see cref="Binary"/> / <see cref="Oversized"/> 说明原因。</summary>
    public sealed class TurnFileCounts
    {
        public int Added { get; set; }

        public int Deleted { get; set; }

        public bool Binary { get; set; }

        public bool Oversized { get; set; }

        /// <summary>超过编辑距离或单侧行数上限，行数按整段替换计。</summary>
        public bool Truncated { get; set; }

        public bool HasCounts
        {
            get { return !Binary && !Oversized; }
        }
    }

    /// <summary>
    /// 轮次改动卡片的单文件计行入口：先判二进制 / 过大，再走
    /// <see cref="UnifiedDiffBuilder.CountChanges"/>。判定顺序固定，避免大文件被整段解码。
    /// </summary>
    public static class TurnChangeCounter
    {
        /// <summary>二进制探测只看前 8 KB；命中 NUL 或非法 UTF-8 就不再读全文。</summary>
        public const int BinaryProbeBytes = 8 * 1024;

        /// <summary>
        /// 统计一次改动。<paramref name="before"/> / <paramref name="after"/> 缺失一侧表示新增 / 删除。
        /// </summary>
        public static TurnFileCounts Count(byte[] before, byte[] after, int maxFileBytes)
        {
            int limit = maxFileBytes > 0 ? maxFileBytes : 2 * 1024 * 1024;
            var counts = new TurnFileCounts();

            if (IsBinary(before) || IsBinary(after))
            {
                counts.Binary = true;
                return counts;
            }

            if (IsOversized(before, limit) || IsOversized(after, limit))
            {
                counts.Oversized = true;
                return counts;
            }

            string oldText;
            string newText;
            if (!TryDecode(before, out oldText) || !TryDecode(after, out newText))
            {
                counts.Binary = true;
                return counts;
            }

            DiffCounts diff = UnifiedDiffBuilder.CountChanges(oldText, newText);
            counts.Added = diff.Added;
            counts.Deleted = diff.Removed;
            counts.Truncated = diff.Truncated;
            return counts;
        }

        private static bool IsOversized(byte[] content, int limit)
        {
            return content != null && content.Length > limit;
        }

        private static bool IsBinary(byte[] content)
        {
            if (content == null || content.Length == 0)
            {
                return false;
            }

            int probe = Math.Min(content.Length, BinaryProbeBytes);
            for (int i = 0; i < probe; i++)
            {
                if (content[i] == 0)
                {
                    return true;
                }
            }

            // 只校验样本；末尾可能正好切在多字节序列中间，允许不完整。
            Utf8TextInfo sample = Utf8Text.Read(content, probe, probe < content.Length);
            return !sample.IsValid;
        }

        private static bool TryDecode(byte[] content, out string text)
        {
            if (content == null || content.Length == 0)
            {
                text = string.Empty;
                return true;
            }

            Utf8TextInfo full = Utf8Text.Read(content);
            text = full.Text;
            return full.IsValid;
        }
    }
}
