using System;
using System.IO;

namespace MiaoWu.Infrastructure.Skills
{
    /// <summary>
    /// 技能池引导：把用户级技能目录里已经存在的技能复制一份到池里。
    /// 用于旧版本升级（此前技能直接放在用户级目录）与程序预设技能，
    /// 保证能力市场在引入技能池后仍能看到这些技能。只补池里缺失的同名项，
    /// 不覆盖已有母本，也不删除用户级目录里的任何文件。
    /// </summary>
    public sealed class SkillPoolSeeder
    {
        private readonly string _userSkillsDirectory;
        private readonly string _poolDirectory;

        public SkillPoolSeeder(string userSkillsDirectory, string poolDirectory)
        {
            _userSkillsDirectory = string.IsNullOrWhiteSpace(userSkillsDirectory)
                ? string.Empty
                : Path.GetFullPath(userSkillsDirectory);
            _poolDirectory = string.IsNullOrWhiteSpace(poolDirectory)
                ? string.Empty
                : Path.GetFullPath(poolDirectory);
        }

        /// <summary>补齐池里缺失的技能，返回新复制的技能数。</summary>
        public int Seed()
        {
            if (string.IsNullOrEmpty(_userSkillsDirectory)
                || string.IsNullOrEmpty(_poolDirectory)
                || !Directory.Exists(_userSkillsDirectory))
            {
                return 0;
            }

            int copied = 0;
            try
            {
                Directory.CreateDirectory(_poolDirectory);
            }
            catch (Exception)
            {
                return 0;
            }

            string[] folders;
            try
            {
                folders = Directory.GetDirectories(_userSkillsDirectory);
            }
            catch (Exception)
            {
                return 0;
            }

            foreach (string folder in folders)
            {
                if (!File.Exists(Path.Combine(folder, SkillCatalogService.SkillFileName)))
                {
                    continue;
                }

                string name = Path.GetFileName(folder);
                string target = Path.Combine(_poolDirectory, name);
                if (Directory.Exists(target) || File.Exists(target))
                {
                    continue;
                }

                try
                {
                    CopyDirectory(folder, target);
                    copied++;
                }
                catch (Exception)
                {
                    TryDeleteDirectory(target);
                }
            }

            // 旧式根层 .md：用户级目录里的单个文件也复制进池。
            try
            {
                foreach (string file in Directory.GetFiles(_userSkillsDirectory, "*.md", SearchOption.TopDirectoryOnly))
                {
                    if (string.Equals(
                        Path.GetFileName(file),
                        SkillCatalogService.SkillFileName,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string target = Path.Combine(_poolDirectory, Path.GetFileName(file));
                    if (File.Exists(target) || Directory.Exists(target))
                    {
                        continue;
                    }

                    try
                    {
                        File.Copy(file, target, false);
                        copied++;
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }

            return copied;
        }

        private static void CopyDirectory(string source, string target)
        {
            string normalizedSource = Path.GetFullPath(source)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(normalizedSource, "*", SearchOption.AllDirectories))
            {
                string relative = file.Substring(normalizedSource.Length)
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string destination = Path.GetFullPath(Path.Combine(target, relative));
                if (!IsInside(target, destination))
                {
                    continue;
                }

                string parent = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                File.Copy(file, destination, false);
            }
        }

        private static bool IsInside(string root, string candidate)
        {
            string prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static void TryDeleteDirectory(string directory)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, true);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
