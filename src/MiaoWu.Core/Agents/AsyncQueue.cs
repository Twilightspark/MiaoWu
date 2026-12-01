using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MiaoWu.Core.Agents
{
    /// <summary>
    /// 极简异步队列。net48 的 BCL 没有 System.Threading.Channels，
    /// 这里用一个信号量 + 队列实现“有界/无界”两用队列。
    /// </summary>
    public sealed class AsyncQueue<T>
    {
        private readonly Queue<T> _items = new Queue<T>();
        private readonly SemaphoreSlim _signal = new SemaphoreSlim(0);
        private readonly object _gate = new object();
        private bool _completed;

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _items.Count;
                }
            }
        }

        public bool IsCompleted
        {
            get
            {
                lock (_gate)
                {
                    return _completed;
                }
            }
        }

        public void Enqueue(T item)
        {
            lock (_gate)
            {
                if (_completed)
                {
                    throw new InvalidOperationException("队列已关闭。");
                }

                _items.Enqueue(item);
            }

            _signal.Release();
        }

        /// <summary>返回 default(T) 表示队列已关闭且为空。</summary>
        public async Task<T> DequeueAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);

                lock (_gate)
                {
                    if (_items.Count > 0)
                    {
                        return _items.Dequeue();
                    }

                    if (_completed)
                    {
                        return default(T);
                    }
                }
            }
        }

        public bool TryDequeue(out T item)
        {
            item = default(T);
            lock (_gate)
            {
                if (_items.Count == 0)
                {
                    return false;
                }

                item = _items.Dequeue();
            }

            _signal.Wait(0);
            return true;
        }

        /// <summary>
        /// 丢弃当前排队项，但保持队列可用：暂停 / 停止之后会话还要能继续接收消息。
        /// 关闭队列只走 <see cref="Complete"/>（会话销毁）。
        /// </summary>
        public List<T> Drain()
        {
            var drained = new List<T>();
            lock (_gate)
            {
                while (_items.Count > 0)
                {
                    drained.Add(_items.Dequeue());
                }
            }

            // 每个被移除的项对应一个未被消费的信号量许可，收回它们，
            // 避免后续 DequeueAsync 被空唤醒。不能 Complete 队列，否则下次发送会抛“队列已关闭”。
            for (int i = 0; i < drained.Count; i++)
            {
                _signal.Wait(0);
            }

            return drained;
        }

        /// <summary>按入队顺序复制一份当前排队项，不做消费；用于 UI 队列条的快照。</summary>
        public List<T> Snapshot()
        {
            lock (_gate)
            {
                return new List<T>(_items);
            }
        }

        /// <summary>
        /// 移除满足条件且仍未被消费的排队项，保持其余项的原顺序。
        /// 已被 <see cref="DequeueAsync"/> 取走的项不在此列（调用方据此判断“来晚了”）。
        /// </summary>
        public List<T> RemoveWhere(Func<T, bool> match)
        {
            if (match == null)
            {
                throw new ArgumentNullException(nameof(match));
            }

            var removed = new List<T>();
            lock (_gate)
            {
                if (_items.Count == 0)
                {
                    return removed;
                }

                int count = _items.Count;
                var kept = new List<T>(count);
                while (_items.Count > 0)
                {
                    T item = _items.Dequeue();
                    if (match(item))
                    {
                        removed.Add(item);
                    }
                    else
                    {
                        kept.Add(item);
                    }
                }

                foreach (T item in kept)
                {
                    _items.Enqueue(item);
                }
            }

            // 与被移除项一一对应的许可要收回，否则下一次 DequeueAsync 会被空唤醒一次。
            for (int i = 0; i < removed.Count; i++)
            {
                _signal.Wait(0);
            }

            return removed;
        }

        /// <summary>
        /// 就地修改一条仍在排队、尚未被消费的项。返回 false 表示它已经被 <see cref="DequeueAsync"/> 取走。
        /// 修改在队列锁内完成，因此不会与领取交错。
        /// </summary>
        public bool UpdateWhere(Func<T, bool> match, Action<T> update)
        {
            if (match == null)
            {
                throw new ArgumentNullException(nameof(match));
            }

            if (update == null)
            {
                throw new ArgumentNullException(nameof(update));
            }

            lock (_gate)
            {
                foreach (T item in _items)
                {
                    if (!match(item))
                    {
                        continue;
                    }

                    update(item);
                    return true;
                }
            }

            return false;
        }

        public void Complete()
        {
            lock (_gate)
            {
                if (_completed)
                {
                    return;
                }

                _completed = true;
            }

            _signal.Release();
        }
    }
}
