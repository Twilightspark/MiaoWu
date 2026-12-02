using System;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Updates;

namespace MiaoWu.Infrastructure.Updates
{
    /// <summary>
    /// 两段式检查：先 GitHub，再国内镜像；每段各自最多尝试
    /// <see cref="ReleaseSources.AttemptsPerSource"/> 次（默认两次）。任何一个源成功就返回，
    /// 全部失败时返回最后一次的结果，由调用方按 <see cref="UpdateCheckResult.Succeeded"/> 处理。
    /// </summary>
    public sealed class MirrorUpdateService : IUpdateService
    {
        private readonly IUpdateService _primary;
        private readonly IUpdateService _mirror;
        private readonly int _attemptsPerSource;

        /// <summary><paramref name="mirror"/> 可以为 null：此时只重试 GitHub。</summary>
        public MirrorUpdateService(
            IUpdateService primary,
            IUpdateService mirror = null,
            int attemptsPerSource = ReleaseSources.AttemptsPerSource)
        {
            _primary = primary ?? throw new ArgumentNullException(nameof(primary));
            _mirror = mirror;
            _attemptsPerSource = attemptsPerSource <= 0 ? 1 : attemptsPerSource;
        }

        public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken)
        {
            UpdateCheckResult last = null;
            for (int round = 0; round < 2; round++)
            {
                IUpdateService service = round == 0 ? _primary : _mirror;
                if (service == null)
                {
                    continue;
                }

                for (int attempt = 0; attempt < _attemptsPerSource; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    last = await service.CheckAsync(cancellationToken).ConfigureAwait(false);
                    if (last != null && last.Succeeded)
                    {
                        return last;
                    }
                }
            }

            return last ?? new UpdateCheckResult
            {
                Succeeded = false,
                HasUpdate = false,
                Message = "检查更新失败。"
            };
        }
    }
}
