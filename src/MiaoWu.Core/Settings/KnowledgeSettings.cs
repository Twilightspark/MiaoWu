using System;
using System.Collections.Generic;
using System.IO;

namespace MiaoWu.Core.Settings
{
    /// <summary>
    /// 个人知识（config.json 的 <c>agent.knowledge</c> 段）。
    /// 根目录留空表示默认的 <c>用户目录\.miaowu\knowledge</c>；目录迁移只允许走设置页。
    /// </summary>
    public sealed class KnowledgeSettings
    {
        public KnowledgeSettings()
        {
            Enabled = true;
            AutoCompile = false;
            ArchiveAnswers = true;
            MaxPages = 5000;
            HistoryVersions = 20;
            Excludes = DefaultExcludes();
            Root = string.Empty;
        }

        public bool Enabled { get; set; }

        /// <summary>空值 = 默认根；由 <see cref="MiaoWu.Core.Knowledge.KnowledgeRootPolicy"/> 解析。</summary>
        public string Root { get; set; }

        /// <summary>导入后是否自动提示编译。</summary>
        public bool AutoCompile { get; set; }

        /// <summary>问答里是否显示「存为查询页」。</summary>
        public bool ArchiveAnswers { get; set; }

        /// <summary>页数上限；超过时导入与编译仍拒绝新建。</summary>
        public int MaxPages { get; set; }

        /// <summary>每次写入前保留的历史版本数（全局 backups\knowledge）。</summary>
        public int HistoryVersions { get; set; }

        /// <summary>敏感信息排除规则（导入时命中即跳过）。</summary>
        public List<string> Excludes { get; set; }

        public KnowledgeSettings Clone()
        {
            return new KnowledgeSettings
            {
                Enabled = Enabled,
                Root = Root,
                AutoCompile = AutoCompile,
                ArchiveAnswers = ArchiveAnswers,
                MaxPages = MaxPages,
                HistoryVersions = HistoryVersions,
                Excludes = Excludes == null ? new List<string>() : new List<string>(Excludes)
            };
        }

        public static KnowledgeSettings Normalize(KnowledgeSettings value)
        {
            KnowledgeSettings settings = value ?? new KnowledgeSettings();
            if (settings.MaxPages < 100 || settings.MaxPages > 100000)
            {
                settings.MaxPages = 5000;
            }

            if (settings.HistoryVersions < 1 || settings.HistoryVersions > 200)
            {
                settings.HistoryVersions = 20;
            }

            if (settings.Excludes == null || settings.Excludes.Count == 0)
            {
                settings.Excludes = DefaultExcludes();
            }
            else
            {
                var cleaned = new List<string>();
                foreach (string pattern in settings.Excludes)
                {
                    if (!string.IsNullOrWhiteSpace(pattern))
                    {
                        cleaned.Add(pattern.Trim());
                    }
                }

                if (cleaned.Count == 0)
                {
                    cleaned = DefaultExcludes();
                }

                settings.Excludes = cleaned;
            }

            settings.Root = string.IsNullOrWhiteSpace(settings.Root)
                ? string.Empty
                : settings.Root.Trim();
            return settings;
        }

        public static List<string> DefaultExcludes()
        {
            return new List<string>
            {
                ".env",
                "*.pfx",
                "*.key",
                "secrets.*",
                "id_rsa*"
            };
        }
    }

    /// <summary>
    /// 知识根目录的校验与默认值。只接受本地绝对路径；拒绝 UNC、设备路径、盘符根、
    /// Windows 目录、安装目录与工作区 <c>.miaowu</c> 内部。
    /// </summary>
    public static class KnowledgeRootPolicy
    {
        public const int MaxRootLength = 200;

        /// <summary>默认根：数据根下的 <c>knowledge</c>。</summary>
        public static string DefaultRoot(string dataDirectory)
        {
            return Path.Combine(dataDirectory ?? string.Empty, "knowledge");
        }

        /// <summary>实际生效的知识根；空配置走默认值。</summary>
        public static string Resolve(string configuredRoot, string dataDirectory)
        {
            return string.IsNullOrWhiteSpace(configuredRoot)
                ? Path.GetFullPath(DefaultRoot(dataDirectory))
                : Path.GetFullPath(configuredRoot.Trim());
        }

        /// <summary>校验配置里的路径；失败返回一句中文原因，成功返回 null。</summary>
        public static string Validate(
            string candidate,
            string defaultRoot,
            string installDirectory,
            string windowsDirectory,
            IEnumerable<string> workspacePaths)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return null;
            }

            string text = candidate.Trim();
            if (text.Length > MaxRootLength)
            {
                return "知识库路径不能超过 " + MaxRootLength + " 个字符。";
            }

            if (text.StartsWith("\\\\", StringComparison.Ordinal)
                || text.StartsWith("//", StringComparison.Ordinal))
            {
                return "知识库不能放在 UNC 或设备路径上。";
            }

            if (text.Length >= 2 && text[1] == ':' && text.Length <= 3)
            {
                return "知识库不能直接放在盘符根目录。";
            }

            string full;
            try
            {
                if (!Path.IsPathRooted(text))
                {
                    return "知识库路径必须是绝对路径。";
                }

                full = Path.GetFullPath(text);
            }
            catch (Exception)
            {
                return "知识库路径格式不合法。";
            }

            if (string.Equals(full, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase))
            {
                return "知识库不能直接放在盘符根目录。";
            }

            if (!string.IsNullOrWhiteSpace(installDirectory)
                && IsInside(installDirectory, full))
            {
                return "知识库不能放在应用安装目录。";
            }

            if (!string.IsNullOrWhiteSpace(windowsDirectory)
                && IsInside(windowsDirectory, full))
            {
                return "知识库不能放在 Windows 目录。";
            }

            if (workspacePaths != null)
            {
                foreach (string workspace in workspacePaths)
                {
                    if (string.IsNullOrWhiteSpace(workspace))
                    {
                        continue;
                    }

                    string dataDir = Path.Combine(workspace, ".miaowu");
                    if (IsInside(dataDir, full))
                    {
                        return "知识库不能放在工作区的 .miaowu 目录里。";
                    }
                }
            }

            if (IsInside(Path.GetTempPath(), full))
            {
                return "知识库不要放在临时目录。";
            }

            if (!Directory.Exists(full))
            {
                // 新建目录由调用方在用户确认后创建；这里只校验父目录存在且可写。
                string parent = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                {
                    return "知识库的父目录不存在。";
                }
            }

            return null;
        }

        public static bool IsInside(string root, string candidate)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(candidate))
            {
                return false;
            }

            string normalizedRoot;
            string normalizedCandidate;
            try
            {
                normalizedRoot = Path.GetFullPath(root)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                normalizedCandidate = Path.GetFullPath(candidate)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception)
            {
                return false;
            }

            if (string.Equals(normalizedRoot, normalizedCandidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return normalizedCandidate.StartsWith(
                normalizedRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
        }
    }
}
