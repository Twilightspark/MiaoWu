using System;
using System.IO;
using MiaoWu.Core.Conversations;

namespace MiaoWu.Core.Versions
{
    /// <summary>
    /// 工作区版本库的路径契约：<c>&lt;workspace&gt;\.miaowu\versions\</c>。
    /// </summary>
    /// <remarks>
    /// <code>
    /// versions\
    /// ├─ README.md
    /// ├─ index.json                # 派生索引
    /// ├─ objects\ab\&lt;sha256&gt;       # 内容寻址 blob
    /// ├─ snapshots\&lt;id&gt;.mwv        # 每个版本一份清单
    /// ├─ tmp\                      # 未提交的临时文件，启动时可清空
    /// └─ trash\&lt;id&gt;\...            # 精确还原移出的文件
    /// </code>
    /// 只计算路径，不创建目录；目录由基础设施层在首次写入时创建。
    /// </remarks>
    public static class VersionStoreLayout
    {
        public const string ObjectsDirectoryName = "objects";
        public const string SnapshotsDirectoryName = "snapshots";
        public const string TempDirectoryName = "tmp";
        public const string TrashDirectoryName = "trash";
        public const string IndexFileName = "index.json";
        public const string ReadmeFileName = "README.md";
        public const string ManifestExtension = ".mwv";

        /// <summary><c>&lt;workspace&gt;\.miaowu\versions</c>。</summary>
        public static string GetRoot(string workspacePath)
        {
            return AgentWorkspaceLayout.GetVersionsDirectory(workspacePath);
        }

        public static string GetObjectsDirectory(string workspacePath)
        {
            return Path.Combine(GetRoot(workspacePath), ObjectsDirectoryName);
        }

        public static string GetSnapshotsDirectory(string workspacePath)
        {
            return Path.Combine(GetRoot(workspacePath), SnapshotsDirectoryName);
        }

        public static string GetTempDirectory(string workspacePath)
        {
            return Path.Combine(GetRoot(workspacePath), TempDirectoryName);
        }

        public static string GetTrashDirectory(string workspacePath)
        {
            return Path.Combine(GetRoot(workspacePath), TrashDirectoryName);
        }

        public static string GetIndexFilePath(string workspacePath)
        {
            return Path.Combine(GetRoot(workspacePath), IndexFileName);
        }

        public static string GetReadmeFilePath(string workspacePath)
        {
            return Path.Combine(GetRoot(workspacePath), ReadmeFileName);
        }

        /// <summary>某个版本清单的完整路径；非法 id 抛 <see cref="ArgumentException"/>。</summary>
        public static string GetManifestPath(string workspacePath, string snapshotId)
        {
            if (!VersionIds.IsValid(snapshotId))
            {
                throw new ArgumentException("版本 id 格式不合法。", nameof(snapshotId));
            }

            return Path.Combine(GetSnapshotsDirectory(workspacePath), snapshotId + ManifestExtension);
        }

        /// <summary>blob 路径：<c>objects\ab\&lt;hash&gt;</c>，前两位分桶。</summary>
        public static string GetObjectPath(string workspacePath, string hash)
        {
            if (!IsValidHash(hash))
            {
                throw new ArgumentException("对象哈希必须是 64 位小写十六进制。", nameof(hash));
            }

            return Path.Combine(
                GetObjectsDirectory(workspacePath),
                hash.Substring(0, 2),
                hash);
        }

        public static string GetObjectBucketDirectory(string workspacePath, string hash)
        {
            if (!IsValidHash(hash))
            {
                throw new ArgumentException("对象哈希必须是 64 位小写十六进制。", nameof(hash));
            }

            return Path.Combine(GetObjectsDirectory(workspacePath), hash.Substring(0, 2));
        }

        /// <summary>「精确还原」移出的文件落到 <c>trash\&lt;版本 id&gt;\&lt;相对路径&gt;</c>。</summary>
        public static string GetTrashPath(string workspacePath, string snapshotId, string relativePath)
        {
            if (!VersionIds.IsValid(snapshotId))
            {
                throw new ArgumentException("版本 id 格式不合法。", nameof(snapshotId));
            }

            if (string.IsNullOrWhiteSpace(relativePath))
            {
                return Path.Combine(GetTrashDirectory(workspacePath), snapshotId);
            }

            return Path.Combine(
                GetTrashDirectory(workspacePath),
                snapshotId,
                relativePath.Replace('/', Path.DirectorySeparatorChar));
        }

        /// <summary>64 位小写十六进制。</summary>
        public static bool IsValidHash(string hash)
        {
            if (string.IsNullOrEmpty(hash) || hash.Length != 64)
            {
                return false;
            }

            for (int i = 0; i < hash.Length; i++)
            {
                char c = hash[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!ok)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>需要创建的全部目录，父目录在前。</summary>
        public static string[] GetManagedDirectories(string workspacePath)
        {
            return new[]
            {
                GetRoot(workspacePath),
                GetObjectsDirectory(workspacePath),
                GetSnapshotsDirectory(workspacePath),
                GetTempDirectory(workspacePath),
                GetTrashDirectory(workspacePath)
            };
        }
    }
}
