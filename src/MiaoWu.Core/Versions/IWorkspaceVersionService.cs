using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MiaoWu.Core.Versions
{
    /// <summary>
    /// 工作区版本历史的服务契约。实现负责锁、扫描、存储与回退编排；
    /// 调用方（调度器 / 会话 / 右栏）只依赖这里，不碰文件路径。
    /// </summary>
    /// <remarks>
    /// 所有方法在版本库忙（另一个快照 / 回退 / GC 正在跑）时抛
    /// <see cref="VersionStoreException"/>（<see cref="VersionErrorKind.Busy"/>），
    /// 不排队等待，避免 UI 线程被锁住。
    /// </remarks>
    public interface IWorkspaceVersionService
    {
        /// <summary>当前工作区版本库位置（<c>.miaowu\versions</c>）。</summary>
        string LibraryPath { get; }

        /// <summary>
        /// 拍一个快照。自动触发且没有任何变化时返回 <c>null</c>（不产生空版本）；
        /// 手动保存即使没有变化也会留下一个有说明的版本。
        /// </summary>
        Task<VersionSnapshot> CreateSnapshotAsync(
            VersionSnapshotRequest request,
            CancellationToken cancellationToken);

        /// <summary>列出快照摘要（不带文件清单），按创建时间从新到旧。</summary>
        Task<IReadOnlyList<VersionSnapshot>> ListAsync(
            int limit,
            CancellationToken cancellationToken);

        /// <summary>读取一个快照（含文件清单）；不存在或损坏时抛 <see cref="VersionStoreException"/>。</summary>
        Task<VersionSnapshot> GetAsync(string snapshotId, CancellationToken cancellationToken);

        /// <summary>
        /// 按哈希读一份 blob（只读，不推进 HEAD、不影响锁之外的任何状态）。
        /// 哈希非法、对象缺失、超过 <paramref name="maxBytes"/> 或内容校验失败时返回 <c>null</c>。
        /// 供每轮改动卡片的按需 diff 预览使用。
        /// </summary>
        Task<byte[]> ReadBlobAsync(
            string hash,
            long maxBytes,
            CancellationToken cancellationToken);

        /// <summary>两个版本之间的文件差异；<paramref name="parentId"/> 为空时用清单里的 parent。</summary>
        Task<VersionDiff> DiffAsync(
            string snapshotId,
            string parentId,
            CancellationToken cancellationToken);

        /// <summary>只读预演回退会做什么；用于确认弹窗里的真实数字。</summary>
        Task<RestorePlan> PlanRestoreAsync(
            string snapshotId,
            RestoreMode mode,
            string relativePath,
            CancellationToken cancellationToken);

        /// <summary>执行回退：先拍当前状态，再写回目标版本，最后把结果拍成新版本。</summary>
        Task<RestoreResult> RestoreAsync(
            VersionRestoreRequest request,
            CancellationToken cancellationToken);

        /// <summary>删除一个版本（只允许叶子或分支最老的根；分支 head 先删引用）。</summary>
        Task DeleteAsync(string snapshotId, CancellationToken cancellationToken);

        /// <summary>固定 / 取消固定；固定的版本不会被自动清理。</summary>
        Task SetPinnedAsync(string snapshotId, bool pinned, CancellationToken cancellationToken);

        Task<IReadOnlyList<VersionBranch>> ListBranchesAsync(CancellationToken cancellationToken);

        /// <summary>从某个版本新建分支引用；不切换当前分支，也不复制文件。</summary>
        Task<VersionBranch> CreateBranchAsync(
            string name,
            string fromSnapshotId,
            CancellationToken cancellationToken);

        /// <summary>切换分支：先把当前磁盘拍成当前分支的版本，再把目标分支 head 写回磁盘。</summary>
        Task SwitchBranchAsync(string name, CancellationToken cancellationToken);

        /// <summary>删除分支引用（不允许删当前分支）；它的独有版本交给 GC。</summary>
        Task DeleteBranchAsync(string name, CancellationToken cancellationToken);

        Task<VersionsStatus> GetStatusAsync(CancellationToken cancellationToken);

        /// <summary>标记-清扫：删除未被引用且超过宽限期的 blob，清理 tmp / 旧回收区。</summary>
        Task<int> GcAsync(CancellationToken cancellationToken);

        /// <summary>
        /// 每轮提问前的检查点。自动保存或「每轮提问前保存」关闭时返回 <c>null</c>；
        /// 没有变化时不重复拍（返回当前 head 的 id 也可以，由实现决定并保持一致）。
        /// </summary>
        Task<TurnCheckpoint> CaptureTurnCheckpointAsync(
            string sessionId,
            int turn,
            CancellationToken cancellationToken);
    }
}
