using System;
using System.Collections.Generic;
using System.Threading;
using MiaoWu.Core.Versions;

namespace MiaoWu.Infrastructure.Versions
{
    /// <summary>
    /// 进程内的写工具改动捕获：按 <c>(sessionId, turn)</c> 累积每次 <c>write</c> 成功写入的
    /// 前后内容。同一路径在同一轮里多次写入时保留第一次的 before 与最后一次的 after，
    /// 因此统计拿到的始终是「本轮净变化」。
    /// </summary>
    /// <remarks>
    /// <para>这一层同时是版本历史关闭时的唯一来源：卡片只列 <c>write</c> / <c>edit</c>
    /// 改过的文件，看不到 shell 命令造成的改动，与 DSH 无 git 时的行为一致。</para>
    /// <para>捕获只在内存里，进程退出即消失；已经落盘的 <c>turn.changes</c> 不受影响。</para>
    /// </remarks>
    public sealed class TurnChangeCapture : ITurnChangeCapture
    {
        /// <summary>最多保留多少个会话的捕获（长时间运行的进程不会无限增长）。</summary>
        private const int MaxSessions = 16;

        /// <summary>单会话最多累积多少轮；超出的最旧轮次被丢弃（正常一轮结束就会被取走）。</summary>
        private const int MaxTurnsPerSession = 64;

        /// <summary>单轮最多记多少个文件；超出的按「未统计」处理（卡片仍显示前 maxFiles 条）。</summary>
        private const int MaxFilesPerTurn = 2000;

        private readonly object _gate = new object();
        private readonly Dictionary<string, SessionCapture> _sessions =
            new Dictionary<string, SessionCapture>(StringComparer.Ordinal);

        private long _clock;

        public void RecordWrite(
            string sessionId,
            int turn,
            string absolutePath,
            bool existed,
            byte[] before,
            byte[] after)
        {
            if (string.IsNullOrWhiteSpace(sessionId)
                || string.IsNullOrWhiteSpace(absolutePath)
                || turn <= 0)
            {
                return;
            }

            lock (_gate)
            {
                SessionCapture session = GetOrCreateSessionUnsafe(sessionId);
                Dictionary<string, CapturedWrite> files = null;
                if (!session.Turns.TryGetValue(turn, out files))
                {
                    files = new Dictionary<string, CapturedWrite>(StringComparer.OrdinalIgnoreCase);
                    session.Turns[turn] = files;
                    TrimTurnsUnsafe(session);
                }

                CapturedWrite existing;
                if (files.TryGetValue(absolutePath, out existing))
                {
                    // 同一路径再次写入：before 保留第一次，after 覆盖为最后一次。
                    existing.After = after;
                    return;
                }

                if (files.Count >= MaxFilesPerTurn)
                {
                    return;
                }

                files[absolutePath] = new CapturedWrite
                {
                    Path = absolutePath,
                    Existed = existed,
                    Before = before,
                    After = after
                };
            }
        }

        public IReadOnlyList<CapturedWrite> Take(string sessionId, int turn)
        {
            if (string.IsNullOrWhiteSpace(sessionId) || turn <= 0)
            {
                return new CapturedWrite[0];
            }

            lock (_gate)
            {
                SessionCapture session;
                if (!_sessions.TryGetValue(sessionId, out session))
                {
                    return new CapturedWrite[0];
                }

                session.Touch(Interlocked.Increment(ref _clock));
                Dictionary<string, CapturedWrite> files;
                if (!session.Turns.TryGetValue(turn, out files))
                {
                    return new CapturedWrite[0];
                }

                session.Turns.Remove(turn);
                if (session.Turns.Count == 0)
                {
                    _sessions.Remove(sessionId);
                }

                var result = new List<CapturedWrite>(files.Count);
                foreach (CapturedWrite write in files.Values)
                {
                    result.Add(write);
                }

                return result;
            }
        }

        public void Drop(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return;
            }

            lock (_gate)
            {
                _sessions.Remove(sessionId);
            }
        }

        /// <summary>当前保留的会话数（供测试断言捕获不会无限增长）。</summary>
        public int SessionCount
        {
            get
            {
                lock (_gate)
                {
                    return _sessions.Count;
                }
            }
        }

        private SessionCapture GetOrCreateSessionUnsafe(string sessionId)
        {
            SessionCapture session;
            if (_sessions.TryGetValue(sessionId, out session))
            {
                session.Touch(Interlocked.Increment(ref _clock));
                return session;
            }

            if (_sessions.Count >= MaxSessions)
            {
                string oldestId = null;
                long oldest = long.MaxValue;
                foreach (KeyValuePair<string, SessionCapture> pair in _sessions)
                {
                    if (pair.Value.LastTouched < oldest)
                    {
                        oldest = pair.Value.LastTouched;
                        oldestId = pair.Key;
                    }
                }

                if (oldestId != null)
                {
                    _sessions.Remove(oldestId);
                }
            }

            session = new SessionCapture(Interlocked.Increment(ref _clock));
            _sessions[sessionId] = session;
            return session;
        }

        private static void TrimTurnsUnsafe(SessionCapture session)
        {
            while (session.Turns.Count > MaxTurnsPerSession)
            {
                int oldest = int.MaxValue;
                foreach (int turn in session.Turns.Keys)
                {
                    if (turn < oldest)
                    {
                        oldest = turn;
                    }
                }

                session.Turns.Remove(oldest);
            }
        }

        private sealed class SessionCapture
        {
            public SessionCapture(long touched)
            {
                LastTouched = touched;
                Turns = new Dictionary<int, Dictionary<string, CapturedWrite>>();
            }

            public long LastTouched { get; private set; }

            public Dictionary<int, Dictionary<string, CapturedWrite>> Turns { get; private set; }

            public void Touch(long value)
            {
                LastTouched = value;
            }
        }
    }
}
