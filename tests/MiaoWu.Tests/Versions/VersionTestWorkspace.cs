using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MiaoWu.Core.Versions;

namespace MiaoWu.Tests.Versions
{
    /// <summary>版本测试共用的临时工作区与快照构造。</summary>
    internal sealed class VersionTestWorkspace : IDisposable
    {
        public static readonly DateTimeOffset DefaultClock =
            new DateTimeOffset(2026, 12, 1, 5, 0, 0, TimeSpan.Zero);

        public VersionTestWorkspace(Action<MiaoWu.Core.Settings.WorkspaceVersionSettings> configure = null)
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "miaowu-versions-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Clock = new TestSupport.TestClock(DefaultClock);
            Settings = new MiaoWu.Core.Settings.WorkspaceVersionSettings();
            configure?.Invoke(Settings);
        }

        public string Root { get; }

        public TestSupport.TestClock Clock { get; }

        public MiaoWu.Core.Settings.WorkspaceVersionSettings Settings { get; }

        public string LibraryPath
        {
            get { return VersionStoreLayout.GetRoot(Root); }
        }

        public string WriteFile(string relativePath, string text)
        {
            string full = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            string directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(full, text, new UTF8Encoding(false));
            return full;
        }

        public string FullPath(string relativePath)
        {
            return Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, true);
                }
            }
            catch (Exception)
            {
            }
        }

        /// <summary>构造一个用于清单 / 索引 / 回退测试的快照。</summary>
        public static VersionSnapshot Snapshot(
            string id,
            string parent,
            string branch,
            DateTimeOffset createdAt,
            params VersionEntry[] entries)
        {
            var snapshot = new VersionSnapshot
            {
                Id = id,
                ParentId = parent,
                Branch = branch ?? VersionBranchNames.Main,
                CreatedAt = createdAt,
                Trigger = VersionTrigger.Auto,
                Entries = new List<VersionEntry>(entries ?? new VersionEntry[0]),
                Stats = new VersionStats()
            };

            long bytes = 0;
            foreach (VersionEntry entry in snapshot.Entries)
            {
                bytes += entry.Size;
            }

            snapshot.Stats.Files = snapshot.Entries.Count;
            snapshot.Stats.Bytes = bytes;
            return snapshot;
        }

        public static VersionEntry Entry(string path, string hash, long size, DateTimeOffset? modified = null)
        {
            return new VersionEntry
            {
                Path = path,
                Hash = hash,
                Size = size,
                ModifiedAt = modified ?? DefaultClock
            };
        }

        public static string FixedId(int index)
        {
            return "v20261201T0500" + index.ToString("D2") + "000Z-abcdef" + index.ToString("D2");
        }
    }
}
