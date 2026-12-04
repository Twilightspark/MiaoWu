using System;
using System.Collections.Generic;
using System.IO;
using MiaoWu.Core.Workspaces;

namespace MiaoWu.Core.Versions
{
    /// <summary>
    /// 版本扫描的排除名单与路径规则。扫描器、文件索引与回退校验共用同一份规则，
    /// 避免「界面看不到、版本库却收录」这类漂移。
    /// </summary>
    /// <remarks>
    /// <para>任意层级以 <c>.</c> 开头的文件与目录一律不收录（用户已拍板），
    /// 因此 <c>.miaowu</c>、<c>.git</c>、<c>.env</c>、<c>.editorconfig</c> 都不会进历史。</para>
    /// <para>不以 <c>.</c> 开头的依赖 / 构建目录单独排除，证书与密钥类文件默认也排除，
    /// 但后者可以在设置里关闭。</para>
    /// </remarks>
    public sealed class WorkspaceScanPolicy
    {
        /// <summary>单文件默认上限 16 MB。</summary>
        public const int DefaultMaxFileBytes = 16 * 1024 * 1024;

        /// <summary>单次扫描最多收录的条目数。</summary>
        public const int MaxEntries = 50000;

        /// <summary>相对工作区根的最大扫描深度。</summary>
        public const int MaxDepth = 32;

        /// <summary>单条相对路径的长度上限（留出工作区根与 MAX_PATH 的余量）。</summary>
        public const int MaxRelativePathLength = 240;

        /// <summary>非点号的敏感文件名单；设置里可以整组关掉。</summary>
        private static readonly string[] SensitivePatterns =
        {
            "*.pem", "*.key", "*.pfx", "*.p12",
            "id_rsa*", "id_dsa*", "id_ecdsa*", "id_ed25519*",
            "secrets.json", "credentials.json"
        };

        private readonly List<string> _userExcludes;

        public WorkspaceScanPolicy()
            : this(true, null)
        {
        }

        public WorkspaceScanPolicy(bool sensitiveExcludes, IEnumerable<string> userExcludes)
        {
            SensitiveExcludes = sensitiveExcludes;
            _userExcludes = NormalizeExcludes(userExcludes);
        }

        public bool SensitiveExcludes { get; }

        /// <summary>用户在设置里填写的 glob 规则（一行一个）。</summary>
        public IReadOnlyList<string> UserExcludes
        {
            get { return _userExcludes; }
        }

        /// <summary>以 <c>.</c> 开头的项（且不是 <c>.</c> / <c>..</c>）。</summary>
        public static bool IsHiddenEntry(string name)
        {
            return !string.IsNullOrEmpty(name)
                && name[0] == '.'
                && !string.Equals(name, ".", StringComparison.Ordinal)
                && !string.Equals(name, "..", StringComparison.Ordinal);
        }

        /// <summary>非点号的依赖 / 构建 / 回收站目录；名单与文件视图、glob / grep 共用一份。</summary>
        public static bool IsExcludedDirectory(string name)
        {
            return WorkspaceIgnorePolicy.ShouldSkipDirectory(name);
        }

        /// <summary>证书、私钥、<c>secrets.json</c> 一类文件。</summary>
        public static bool IsSensitiveFile(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            for (int i = 0; i < SensitivePatterns.Length; i++)
            {
                if (GlobMatch(SensitivePatterns[i], name))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 判断一个条目是否不进版本清单。目录与文件都调用这里；
        /// <paramref name="relativePath"/> 使用 <c>/</c> 分隔。
        /// </summary>
        public bool IsExcluded(string relativePath, string name, bool isDirectory)
        {
            if (string.IsNullOrEmpty(name))
            {
                return true;
            }

            if (IsHiddenEntry(name))
            {
                return true;
            }

            if (isDirectory && IsExcludedDirectory(name))
            {
                return true;
            }

            if (!isDirectory)
            {
                if (SensitiveExcludes && IsSensitiveFile(name))
                {
                    return true;
                }

                if (IsAtomicTempFile(name))
                {
                    return true;
                }
            }

            if (_userExcludes.Count > 0)
            {
                string normalized = NormalizeRelative(relativePath);
                for (int i = 0; i < _userExcludes.Count; i++)
                {
                    string pattern = _userExcludes[i];
                    if (MatchUserExclude(pattern, normalized, name))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// 版本库自己的路径（<c>.miaowu</c> / 旧 <c>.agent</c>）。点号规则已经覆盖，
        /// 这里显式再挡一次，防止未来改规则时把历史扫进自己。
        /// </summary>
        public static bool IsVersionStorePath(string relativePath)
        {
            string normalized = NormalizeRelative(relativePath);
            return string.Equals(normalized, ".miaowu", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith(".miaowu/", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, ".agent", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith(".agent/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 清单稳定排序：先按不区分大小写比较，再按原样比较，保证同一组文件每次得到同样的顺序。
        /// </summary>
        public static int ComparePaths(string left, string right)
        {
            int primary = string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
            return primary != 0 ? primary : string.Compare(left, right, StringComparison.Ordinal);
        }

        /// <summary>
        /// 简单 glob：<c>*</c> 匹配任意字符（不跨 <c>/</c>），<c>**</c> 跨目录，
        /// <c>?</c> 匹配单个字符。大小写不敏感。
        /// </summary>
        public static bool GlobMatch(string pattern, string text)
        {
            if (pattern == null || text == null)
            {
                return false;
            }

            return GlobMatch(pattern, 0, text, 0);
        }

        /// <summary>把反斜杠统一成 <c>/</c>，去掉开头的 <c>./</c> 与结尾分隔符。</summary>
        public static string NormalizeRelative(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return string.Empty;
            }

            string value = path.Replace('\\', '/');
            while (value.StartsWith("./", StringComparison.Ordinal))
            {
                value = value.Substring(2);
            }

            return value.TrimEnd('/');
        }

        /// <summary>我们自己的原子写临时文件：<c>*.tmp-&lt;32 位十六进制&gt;</c> 与写探测文件。</summary>
        public static bool IsAtomicTempFile(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            if (name.StartsWith(".miaowu-write-test-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            int marker = name.LastIndexOf(".tmp-", StringComparison.OrdinalIgnoreCase);
            if (marker < 0 || marker + 5 + 32 != name.Length)
            {
                return false;
            }

            for (int i = marker + 5; i < name.Length; i++)
            {
                char c = name[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool MatchUserExclude(string pattern, string relativePath, string name)
        {
            string normalizedPattern = NormalizeRelative(pattern).Trim();
            if (normalizedPattern.Length == 0)
            {
                return false;
            }

            // 不含分隔符的规则只比文件名，含分隔符的规则比对整个相对路径。
            if (normalizedPattern.IndexOf('/') < 0)
            {
                return GlobMatch(normalizedPattern, name);
            }

            return GlobMatch(normalizedPattern, relativePath);
        }

        private static List<string> NormalizeExcludes(IEnumerable<string> excludes)
        {
            var list = new List<string>();
            if (excludes == null)
            {
                return list;
            }

            foreach (string raw in excludes)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                string value = NormalizeRelative(raw).Trim();
                if (value.Length > 0 && value.Length <= 260)
                {
                    list.Add(value);
                }
            }

            return list;
        }

        private static bool GlobMatch(string pattern, int patternIndex, string text, int textIndex)
        {
            while (patternIndex < pattern.Length)
            {
                char token = pattern[patternIndex];
                if (token == '*')
                {
                    bool crossDirectory = patternIndex + 1 < pattern.Length
                        && pattern[patternIndex + 1] == '*';
                    int nextPattern = patternIndex + (crossDirectory ? 2 : 1);

                    // 跳过连续的星号，避免指数级回溯。
                    while (nextPattern < pattern.Length && pattern[nextPattern] == '*')
                    {
                        crossDirectory = true;
                        nextPattern++;
                    }

                    if (nextPattern >= pattern.Length)
                    {
                        if (crossDirectory)
                        {
                            return true;
                        }

                        return text.IndexOf('/', textIndex) < 0;
                    }

                    // `**/x` 也要匹配根级的 x：跨目录通配符可以吃掉零层目录，
                    // 此时紧跟的 '/' 不应参与比较。不试这一支的话，用户写的
                    // `**/*.log`、`**/node_modules` 对根级条目会静默失效。
                    if (crossDirectory
                        && pattern[nextPattern] == '/'
                        && GlobMatch(pattern, nextPattern + 1, text, textIndex))
                    {
                        return true;
                    }

                    for (int probe = textIndex; probe <= text.Length; probe++)
                    {
                        if (GlobMatch(pattern, nextPattern, text, probe))
                        {
                            return true;
                        }

                        if (probe >= text.Length)
                        {
                            break;
                        }

                        if (!crossDirectory && text[probe] == '/')
                        {
                            break;
                        }
                    }

                    return false;
                }

                if (textIndex >= text.Length)
                {
                    return false;
                }

                if (token == '?')
                {
                    if (text[textIndex] == '/')
                    {
                        return false;
                    }
                }
                else if (char.ToUpperInvariant(token) != char.ToUpperInvariant(text[textIndex]))
                {
                    return false;
                }

                patternIndex++;
                textIndex++;
            }

            return textIndex == text.Length;
        }

        /// <summary>把绝对路径折成清单里的相对路径（<c>/</c> 分隔）；不在根下时返回 <c>null</c>。</summary>
        public static string ToRelativePath(string rootPath, string fullPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(fullPath))
            {
                return null;
            }

            string root = rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string full = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(root, full, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            string prefix = root + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return NormalizeRelative(full.Substring(prefix.Length));
        }
    }
}
