using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MiaoWu.Core.Versions
{
    /// <summary>一轮改动的收尾状态。取消 / 失败的轮次只要写过文件也照样统计。</summary>
    public enum TurnChangeStatus
    {
        Completed = 0,
        Cancelled = 1,
        Failed = 2,
        Partial = 3
    }

    /// <summary>
    /// 本轮一个文件的变化。行数缺失时用 <see cref="Binary"/> / <see cref="Oversized"/> /
    /// <see cref="CountsSkipped"/> 说明原因，而不是记 0 行假装没改。
    /// </summary>
    public sealed class TurnChangedFile
    {
        /// <summary>相对工作区根、以 <c>/</c> 分隔。</summary>
        public string Path { get; set; }

        /// <summary>展示用路径（当前与 <see cref="Path"/> 相同，保留给未来的 ~ / ../ 形态）。</summary>
        public string Display { get; set; }

        public VersionChangeKind Kind { get; set; }

        public int Added { get; set; }

        public int Deleted { get; set; }

        /// <summary>任一侧是二进制（含 NUL 或非严格 UTF-8），不计行数。</summary>
        public bool Binary { get; set; }

        /// <summary>任一侧超过单文件计行上限，不计行数。</summary>
        public bool Oversized { get; set; }

        /// <summary>超过统计护栏（文件数 / 字节 / 时间），只列路径不计行数。</summary>
        public bool CountsSkipped { get; set; }

        public TurnChangedFile Clone()
        {
            return new TurnChangedFile
            {
                Path = Path,
                Display = Display,
                Kind = Kind,
                Added = Added,
                Deleted = Deleted,
                Binary = Binary,
                Oversized = Oversized,
                CountsSkipped = CountsSkipped
            };
        }
    }

    /// <summary>一轮改动的摘要；落进会话 JSONL 的 <c>turn.changes</c> 事件，不含 diff 正文。</summary>
    public sealed class TurnChanges
    {
        public TurnChanges()
        {
            Files = new List<TurnChangedFile>();
        }

        public string SessionId { get; set; }

        public int Turn { get; set; }

        /// <summary>轮前快照；版本历史关闭或检查点失败时为 <c>null</c>。</summary>
        public string BaselineSnapshotId { get; set; }

        /// <summary>轮末快照；只有写捕获时为 <c>null</c>。</summary>
        public string AfterSnapshotId { get; set; }

        public TurnChangeStatus Status { get; set; }

        /// <summary>卡片实际携带的文件（最多 <c>agent.turnChanges.maxFiles</c> 条）。</summary>
        public List<TurnChangedFile> Files { get; set; }

        /// <summary>截断前的真实文件数。</summary>
        public int Total { get; set; }

        /// <summary>全量新增行数（含被 maxFiles 截掉的文件）。</summary>
        public int Added { get; set; }

        /// <summary>全量删除行数（含被 maxFiles 截掉的文件）。</summary>
        public int Deleted { get; set; }

        public DateTimeOffset At { get; set; }

        public TurnChanges Clone()
        {
            var copy = new TurnChanges
            {
                SessionId = SessionId,
                Turn = Turn,
                BaselineSnapshotId = BaselineSnapshotId,
                AfterSnapshotId = AfterSnapshotId,
                Status = Status,
                Files = new List<TurnChangedFile>(),
                Total = Total,
                Added = Added,
                Deleted = Deleted,
                At = At
            };

            if (Files != null)
            {
                foreach (TurnChangedFile file in Files)
                {
                    if (file != null)
                    {
                        copy.Files.Add(file.Clone());
                    }
                }
            }

            return copy;
        }
    }

    /// <summary>按需读取的单文件对比结果。</summary>
    public sealed class TurnFileDiff
    {
        public TurnFileDiffKind Kind { get; set; }

        /// <summary>统一 diff 文本；<see cref="Kind"/> 不是 <see cref="TurnFileDiffKind.Text"/> 时为空。</summary>
        public string Text { get; set; }

        public bool Truncated { get; set; }

        public static TurnFileDiff OfKind(TurnFileDiffKind kind)
        {
            return new TurnFileDiff { Kind = kind, Text = string.Empty };
        }

        public TurnFileDiff Clone()
        {
            return new TurnFileDiff
            {
                Kind = Kind,
                Text = Text,
                Truncated = Truncated
            };
        }
    }

    /// <summary>单文件对比不可用的原因。</summary>
    public enum TurnFileDiffKind
    {
        Text = 0,
        Binary = 1,
        Oversized = 2,

        /// <summary>快照已被 GC，或版本库不可用。</summary>
        Unavailable = 3
    }

    /// <summary>轮末统计的输入。由会话在轮次开始时记下基线快照与轮号。</summary>
    public sealed class TurnChangesRequest
    {
        public string SessionId { get; set; }

        public int Turn { get; set; }

        public string BaselineSnapshotId { get; set; }

        public TurnChangeStatus Status { get; set; }
    }

    /// <summary>
    /// 每轮改动统计：轮末快照对 + 写工具捕获的合并、行数统计与按需 diff。
    /// 所有方法都不把异常抛给调用方（会话收尾不能被统计拖垮）。
    /// </summary>
    public interface ITurnChangesService
    {
        /// <summary>轮末统计；返回 <c>null</c> 表示本轮没有改动（不出卡片）。</summary>
        Task<TurnChanges> RecordAsync(TurnChangesRequest request, CancellationToken cancellationToken);

        /// <summary>按需读取某个文件的对比；失败以 <see cref="TurnFileDiff.Kind"/> 表达，不抛。</summary>
        Task<TurnFileDiff> GetFileDiffAsync(
            TurnChanges changes,
            int index,
            CancellationToken cancellationToken);

        /// <summary>等待该会话的统计收尾（下一轮拍基线前先等它，避免基线混进下一轮写入）。</summary>
        Task WaitForIdleAsync(string sessionId, CancellationToken cancellationToken);
    }

    /// <summary>写工具成功落盘后的一次捕获：同一轮同一路径只保留第一次的 before 与最后一次的 after。</summary>
    public sealed class CapturedWrite
    {
        /// <summary>绝对路径（已规范化）；由统计方转成相对工作区的路径。</summary>
        public string Path { get; set; }

        /// <summary>写入前文件是否已存在（新文件与「已存在的空文件」靠它区分）。</summary>
        public bool Existed { get; set; }

        public byte[] Before { get; set; }

        public byte[] After { get; set; }
    }

    /// <summary>
    /// 写工具的改动捕获（版本扫描排除的路径上的改动只能靠它兜底）。
    /// 定义在 Core、实现放 Infrastructure；会话把它的实现透传给工具上下文。
    /// </summary>
    public interface ITurnChangeCapture
    {
        /// <summary>记录一次成功写入的前后内容；同一轮同一路径只保留首尾。</summary>
        void RecordWrite(
            string sessionId,
            int turn,
            string absolutePath,
            bool existed,
            byte[] before,
            byte[] after);

        /// <summary>取走并清空某轮的捕获；没有时返回空集合。</summary>
        IReadOnlyList<CapturedWrite> Take(string sessionId, int turn);

        /// <summary>丢弃一个会话的全部捕获（会话关闭 / 删除时调用，防止无限增长）。</summary>
        void Drop(string sessionId);
    }
}
