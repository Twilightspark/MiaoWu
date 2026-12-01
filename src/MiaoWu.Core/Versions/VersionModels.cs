using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace MiaoWu.Core.Versions
{
    /// <summary>版本是怎么产生的。自动触发的空版本会被跳过，手动保存永远产生版本。</summary>
    public enum VersionTrigger
    {
        Auto = 0,
        Manual = 1,
        PreRestore = 2,
        SessionStart = 3,
        Startup = 4,
        Exit = 5,
        Edit = 6
    }

    /// <summary><see cref="VersionTrigger"/> 与清单 / 索引里的字符串拼写。</summary>
    public static class VersionTriggerText
    {
        public const string Auto = "auto";
        public const string Manual = "manual";
        public const string PreRestore = "preRestore";
        public const string SessionStart = "sessionStart";
        public const string Startup = "startup";
        public const string Exit = "exit";
        public const string Edit = "edit";

        public static string ToJson(VersionTrigger trigger)
        {
            switch (trigger)
            {
                case VersionTrigger.Manual:
                    return Manual;
                case VersionTrigger.PreRestore:
                    return PreRestore;
                case VersionTrigger.SessionStart:
                    return SessionStart;
                case VersionTrigger.Startup:
                    return Startup;
                case VersionTrigger.Exit:
                    return Exit;
                case VersionTrigger.Edit:
                    return Edit;
                default:
                    return Auto;
            }
        }

        /// <summary>未知值回落成 <see cref="VersionTrigger.Auto"/>，旧清单仍可读。</summary>
        public static VersionTrigger Parse(string text)
        {
            switch ((text ?? string.Empty).ToLowerInvariant())
            {
                case "manual":
                    return VersionTrigger.Manual;
                case "prerestore":
                    return VersionTrigger.PreRestore;
                case "sessionstart":
                    return VersionTrigger.SessionStart;
                case "startup":
                    return VersionTrigger.Startup;
                case "exit":
                    return VersionTrigger.Exit;
                case "edit":
                    return VersionTrigger.Edit;
                default:
                    return VersionTrigger.Auto;
            }
        }
    }

    /// <summary>回退模式：保留之后新建的文件，或把它们移进版本回收区。</summary>
    public enum RestoreMode
    {
        KeepNewFiles = 0,
        Exact = 1
    }

    public enum VersionChangeKind
    {
        Added = 0,
        Modified = 1,
        Deleted = 2
    }

    /// <summary>一次快照的统计。跳过与不稳定只记数量，不记敏感路径。</summary>
    public sealed class VersionStats
    {
        public int Files { get; set; }

        public long Bytes { get; set; }

        public int Added { get; set; }

        public int Modified { get; set; }

        public int Deleted { get; set; }

        public int Skipped { get; set; }

        public int Unstable { get; set; }

        public int Restored { get; set; }

        public int Moved { get; set; }

        public int Failed { get; set; }

        public VersionStats Clone()
        {
            return new VersionStats
            {
                Files = Files,
                Bytes = Bytes,
                Added = Added,
                Modified = Modified,
                Deleted = Deleted,
                Skipped = Skipped,
                Unstable = Unstable,
                Restored = Restored,
                Moved = Moved,
                Failed = Failed
            };
        }
    }

    /// <summary>未纳入版本的原因汇总；只有原因与大小，不保存路径。</summary>
    public sealed class VersionSkip
    {
        public const string TooLarge = "tooLarge";
        public const string LongPath = "longPath";
        public const string Locked = "locked";
        public const string CaseConflict = "caseConflict";
        public const string ReparsePoint = "reparsePoint";
        public const string SystemFile = "systemFile";
        public const string ReadError = "readError";
        public const string EntryLimit = "entryLimit";

        public string Reason { get; set; }

        public long Size { get; set; }

        public int Count { get; set; }

        public VersionSkip Clone()
        {
            return new VersionSkip { Reason = Reason, Size = Size, Count = Count };
        }
    }

    /// <summary>清单里的一行：相对路径 + blob 哈希 + 大小 / 时间 / 属性位。</summary>
    public sealed class VersionEntry
    {
        /// <summary>相对工作区根、以 <c>/</c> 分隔的路径。</summary>
        public string Path { get; set; }

        /// <summary>原始内容的 SHA-256 小写十六进制。</summary>
        public string Hash { get; set; }

        public long Size { get; set; }

        /// <summary>文件最后写入时间（UTC）。</summary>
        public DateTimeOffset ModifiedAt { get; set; }

        /// <summary>属性位：<c>ro</c> 只读、<c>h</c> 隐藏、<c>s</c> 系统，逗号分隔。</summary>
        public string Flags { get; set; }

        public bool IsReadOnly
        {
            get { return HasFlag(VersionFileFlags.ReadOnly); }
        }

        public bool IsHidden
        {
            get { return HasFlag(VersionFileFlags.Hidden); }
        }

        public bool IsSystem
        {
            get { return HasFlag(VersionFileFlags.System); }
        }

        public VersionEntry Clone()
        {
            return new VersionEntry
            {
                Path = Path,
                Hash = Hash,
                Size = Size,
                ModifiedAt = ModifiedAt,
                Flags = Flags
            };
        }

        private bool HasFlag(string flag)
        {
            if (string.IsNullOrEmpty(Flags) || string.IsNullOrEmpty(flag))
            {
                return false;
            }

            string[] parts = Flags.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                if (string.Equals(parts[i].Trim(), flag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>清单里文件属性位的拼写。</summary>
    public static class VersionFileFlags
    {
        public const string ReadOnly = "ro";
        public const string Hidden = "h";
        public const string System = "s";

        /// <summary>把 <see cref="FileAttributes"/> 折成清单里的属性串。</summary>
        public static string FromAttributes(FileAttributes attributes)
        {
            var parts = new List<string>(3);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                parts.Add(ReadOnly);
            }

            if ((attributes & FileAttributes.Hidden) != 0)
            {
                parts.Add(Hidden);
            }

            if ((attributes & FileAttributes.System) != 0)
            {
                parts.Add(System);
            }

            return parts.Count == 0 ? null : string.Join(",", parts);
        }
    }

    /// <summary>
    /// 一个版本。列表页只需要摘要（<see cref="Entries"/> 为空），打开详情时再读清单。
    /// </summary>
    public sealed class VersionSnapshot
    {
        public VersionSnapshot()
        {
            Stats = new VersionStats();
            Skipped = new List<VersionSkip>();
        }

        public string Id { get; set; }

        /// <summary>同一分支内的上一个版本；第一个版本为 <c>null</c>。</summary>
        public string ParentId { get; set; }

        public string Branch { get; set; }

        /// <summary>回退产生的新版本记录“从哪个版本回来”。</summary>
        public string RestoredFrom { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public VersionTrigger Trigger { get; set; }

        public string Label { get; set; }

        public string SessionId { get; set; }

        public int Turn { get; set; }

        public bool IsPinned { get; set; }

        public VersionStats Stats { get; set; }

        public List<VersionSkip> Skipped { get; set; }

        /// <summary>文件清单；摘要模式为 <c>null</c>。</summary>
        public List<VersionEntry> Entries { get; set; }

        /// <summary>清单无法解析时为 true；仍可删除，但不能回退。</summary>
        public bool IsCorrupt { get; set; }

        /// <summary>本次快照实际新写入版本库的字节数（blob + 清单），用于配额。</summary>
        public long LibraryBytes { get; set; }

        public bool HasEntries
        {
            get { return Entries != null; }
        }

        public int FileCount
        {
            get { return Stats == null ? 0 : Stats.Files; }
        }

        /// <summary>转成索引里保存的摘要（不带文件清单）。</summary>
        public VersionSnapshot ToSummary()
        {
            return new VersionSnapshot
            {
                Id = Id,
                ParentId = ParentId,
                Branch = Branch,
                RestoredFrom = RestoredFrom,
                CreatedAt = CreatedAt,
                Trigger = Trigger,
                Label = Label,
                SessionId = SessionId,
                Turn = Turn,
                IsPinned = IsPinned,
                Stats = Stats == null ? new VersionStats() : Stats.Clone(),
                Skipped = CloneSkips(Skipped),
                Entries = null,
                IsCorrupt = IsCorrupt,
                LibraryBytes = LibraryBytes
            };
        }

        private static List<VersionSkip> CloneSkips(List<VersionSkip> source)
        {
            var copy = new List<VersionSkip>();
            if (source == null)
            {
                return copy;
            }

            foreach (VersionSkip skip in source)
            {
                if (skip != null)
                {
                    copy.Add(skip.Clone());
                }
            }

            return copy;
        }
    }

    /// <summary>两个版本之间一个文件的变化。</summary>
    public sealed class VersionChange
    {
        public string Path { get; set; }

        public VersionChangeKind Kind { get; set; }

        public long OldSize { get; set; }

        public long NewSize { get; set; }

        public string OldHash { get; set; }

        public string NewHash { get; set; }
    }

    /// <summary>版本与父版本之间的差异。</summary>
    public sealed class VersionDiff
    {
        public VersionDiff()
        {
            Changes = new List<VersionChange>();
        }

        public string SnapshotId { get; set; }

        public string ParentId { get; set; }

        public List<VersionChange> Changes { get; set; }

        public int Added
        {
            get { return Count(VersionChangeKind.Added); }
        }

        public int Modified
        {
            get { return Count(VersionChangeKind.Modified); }
        }

        public int Deleted
        {
            get { return Count(VersionChangeKind.Deleted); }
        }

        private int Count(VersionChangeKind kind)
        {
            int total = 0;
            if (Changes == null)
            {
                return 0;
            }

            foreach (VersionChange change in Changes)
            {
                if (change != null && change.Kind == kind)
                {
                    total++;
                }
            }

            return total;
        }
    }

    /// <summary>
    /// 回退预演：只读算出会恢复 / 修改 / 移动多少文件。确认弹窗里的数字全部来自这里。
    /// </summary>
    public sealed class RestorePlan
    {
        public RestorePlan()
        {
            Changes = new List<VersionChange>();
            InvalidPaths = new List<string>();
        }

        public string SnapshotId { get; set; }

        public RestoreMode Mode { get; set; }

        /// <summary>只回退单个文件时为目标相对路径；整版本回退为 <c>null</c>。</summary>
        public string RelativePath { get; set; }

        public List<VersionChange> Changes { get; set; }

        public List<string> InvalidPaths { get; set; }

        /// <summary>需要从 blob 写回的文件数（新增 + 修改）。</summary>
        public int Restores { get; set; }

        public int Modifies { get; set; }

        public int Adds { get; set; }

        /// <summary>目标版本里没有、当前磁盘有的文件数。</summary>
        public int ExtraFiles { get; set; }

        /// <summary>精确还原时会被移进回收区的文件数。</summary>
        public int Moves
        {
            get { return Mode == RestoreMode.Exact ? ExtraFiles : 0; }
        }

        /// <summary>保留新文件时不动、只留在磁盘上的文件数。</summary>
        public int KeptNewFiles
        {
            get { return Mode == RestoreMode.KeepNewFiles ? ExtraFiles : 0; }
        }

        public int TotalFiles
        {
            get { return Changes == null ? 0 : Changes.Count; }
        }
    }

    /// <summary>回退过程中单个文件的失败。</summary>
    public sealed class VersionFailure
    {
        public string Path { get; set; }

        public string Reason { get; set; }
    }

    /// <summary>一次回退的结果。新版本 <see cref="SnapshotId"/> 本身可再被回退。</summary>
    public sealed class RestoreResult
    {
        public RestoreResult()
        {
            Failures = new List<VersionFailure>();
        }

        public string SnapshotId { get; set; }

        public string PreSnapshotId { get; set; }

        public string TargetSnapshotId { get; set; }

        public RestoreMode Mode { get; set; }

        public int Restored { get; set; }

        public int Modified { get; set; }

        public int Moved { get; set; }

        public int Failed { get; set; }

        public bool Cancelled { get; set; }

        /// <summary>部分文件已写盘；<see cref="SnapshotId"/> 标记为 partial。</summary>
        public bool Partial { get; set; }

        public List<VersionFailure> Failures { get; set; }
    }

    /// <summary>命名分支：只是一个指向旧版本的引用，不复制文件。</summary>
    public sealed class VersionBranch
    {
        public string Name { get; set; }

        public string HeadSnapshotId { get; set; }

        public bool IsCurrent { get; set; }

        public bool IsMain
        {
            get { return string.Equals(Name, VersionBranchNames.Main, StringComparison.Ordinal); }
        }
    }

    /// <summary>版本库状态，供设置页与右栏显示。</summary>
    public sealed class VersionsStatus
    {
        public VersionsStatus()
        {
            Branches = new List<VersionBranch>();
        }

        public bool Enabled { get; set; }

        public bool CaptureOnTurnStart { get; set; }

        public int IntervalMinutes { get; set; }

        public string LibraryPath { get; set; }

        public int SnapshotCount { get; set; }

        public int BranchCount { get; set; }

        public long LibraryBytes { get; set; }

        public long MaxBytes { get; set; }

        public string HeadBranch { get; set; }

        public string HeadSnapshotId { get; set; }

        public DateTimeOffset? LastSavedAt { get; set; }

        public bool AutoSavePaused { get; set; }

        public string PauseReason { get; set; }

        public bool IsBusy { get; set; }

        public int CorruptCount { get; set; }

        public int FileCount { get; set; }

        public List<VersionBranch> Branches { get; set; }
    }

    /// <summary>轮次与快照的绑定，写入会话 JSONL 的 <c>turn.checkpoint</c> 事件。</summary>
    public sealed class TurnCheckpoint
    {
        public string SnapshotId { get; set; }

        public int Turn { get; set; }

        public DateTimeOffset At { get; set; }
    }

    /// <summary>拍快照的输入。</summary>
    public sealed class VersionSnapshotRequest
    {
        public VersionTrigger Trigger { get; set; }

        /// <summary>用户填写的说明；只有手动保存会用到。</summary>
        public string Label { get; set; }

        public string SessionId { get; set; }

        public int Turn { get; set; }

        /// <summary>没有变化时也产生版本（手动保存 / 回退后的 S1 用）。</summary>
        public bool AllowEmpty { get; set; }
    }

    /// <summary>回退的输入。</summary>
    public sealed class VersionRestoreRequest
    {
        public string SnapshotId { get; set; }

        public RestoreMode Mode { get; set; }

        /// <summary>只回退一个文件时的相对路径；整版本回退为 <c>null</c>。</summary>
        public string RelativePath { get; set; }

        public VersionTrigger Trigger { get; set; }

        public string SessionId { get; set; }

        public int Turn { get; set; }
    }

    /// <summary>版本库操作的失败分类，供 UI 与日志给出下一步建议。</summary>
    public enum VersionErrorKind
    {
        Busy = 0,
        NotEnabled = 1,
        NotFound = 2,
        InvalidPath = 3,
        InvalidId = 4,
        Corrupt = 5,
        Io = 6,
        DiskFull = 7,
        DeleteBlocked = 8,
        DuplicateBranch = 9
    }

    /// <summary>
    /// 版本库操作失败。消息面向用户，<see cref="NextStep"/> 说明该怎么处理；
    /// 存储层不抛裸 <see cref="System.IO.IOException"/> 给 UI。
    /// </summary>
    public sealed class VersionStoreException : Exception
    {
        public VersionStoreException(VersionErrorKind kind, string message, string nextStep = null)
            : base(message)
        {
            Kind = kind;
            NextStep = nextStep;
        }

        public VersionStoreException(
            VersionErrorKind kind,
            string message,
            string nextStep,
            Exception innerException)
            : base(message, innerException)
        {
            Kind = kind;
            NextStep = nextStep;
        }

        public VersionErrorKind Kind { get; }

        public string NextStep { get; }
    }

    /// <summary>版本 id 的生成与白名单校验。格式：<c>v20261201T054500123Z-a1b2c3d4</c>。</summary>
    public static class VersionIds
    {
        private static readonly Regex Pattern = new Regex(
            "^v[0-9]{8}T[0-9]{9}Z-[0-9a-f]{8}$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>按 UTC 时间与随机后缀生成一个新版本 id。</summary>
        public static string Create(DateTimeOffset at)
        {
            string stamp = at.ToUniversalTime().ToString(
                "yyyyMMdd'T'HHmmssfff'Z'",
                CultureInfo.InvariantCulture);
            return "v" + stamp + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        }

        /// <summary>只接受固定格式的 id；清单 / 索引 / UI 输入都要先过这里。</summary>
        public static bool IsValid(string id)
        {
            return !string.IsNullOrEmpty(id) && id.Length == 29 && Pattern.IsMatch(id);
        }
    }

    /// <summary>分支名的白名单与默认名。分支只是 refs 里的一条命名引用。</summary>
    public static class VersionBranchNames
    {
        public const string Main = "main";

        private const int MaxLength = 60;

        private static readonly Regex Pattern = new Regex(
            "^[A-Za-z0-9_-]+(?:/[A-Za-z0-9_-]+)*$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>空、<c>.</c> / <c>..</c>、<c>refs/</c> 前缀、控制字符与非法字符都拒绝。</summary>
        public static bool IsValid(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > MaxLength)
            {
                return false;
            }

            string value = name.Trim();
            if (!string.Equals(value, name, StringComparison.Ordinal))
            {
                return false;
            }

            if (value == "." || value == "..")
            {
                return false;
            }

            if (value.StartsWith("refs/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return Pattern.IsMatch(value);
        }

        /// <summary>取一个不与已有分支重名的默认名：<c>分支 N</c>。</summary>
        public static string Suggest(IEnumerable<string> existing)
        {
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (existing != null)
            {
                foreach (string name in existing)
                {
                    if (!string.IsNullOrEmpty(name))
                    {
                        taken.Add(name);
                    }
                }
            }

            for (int index = 1; index < 1000; index++)
            {
                string candidate = "branch-" + index.ToString(CultureInfo.InvariantCulture);
                if (!taken.Contains(candidate))
                {
                    return candidate;
                }
            }

            return "branch-" + Guid.NewGuid().ToString("N").Substring(0, 6);
        }
    }
}
