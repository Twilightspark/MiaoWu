using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MiaoWu.Core.Knowledge
{
    /// <summary>
    /// 页面 slug 与 id 生成规则：英文标题取 kebab-case，中文标题取 SHA-256 前 6 位十六进制；
    /// 撞名追加哈希前 4 位。id 一旦生成不再随标题变化，重命名只改 title。
    /// </summary>
    public static class KnowledgeSlug
    {
        private static readonly Regex NonSlug = new Regex("[^a-z0-9]+", RegexOptions.Compiled);
        private static readonly Regex AsciiWord = new Regex("[A-Za-z0-9]", RegexOptions.Compiled);

        /// <summary>标题 → slug。纯符号 / 空白标题回落到哈希。</summary>
        public static string FromTitle(string title)
        {
            string text = (title ?? string.Empty).Trim();
            string ascii = NormalizeAscii(text);
            if (ascii.Length >= 2)
            {
                return ascii;
            }

            return "p" + ShortHash(text, 6);
        }

        /// <summary>生成全库唯一 slug：基础 slug 已被占用时追加哈希前 4 位，再冲突就继续加长。</summary>
        public static string Unique(string title, ISet<string> existingSlugs)
        {
            string baseSlug = FromTitle(title);
            if (existingSlugs == null || !existingSlugs.Contains(baseSlug))
            {
                return baseSlug;
            }

            string hash = ShortHash((title ?? string.Empty) + "|" + baseSlug, 8);
            for (int length = 4; length <= 8; length += 2)
            {
                string candidate = baseSlug + "-" + hash.Substring(0, length);
                if (!existingSlugs.Contains(candidate))
                {
                    return candidate;
                }
            }

            return baseSlug + "-" + hash;
        }

        public static string BuildId(KnowledgePageType type, string slug)
        {
            return "kn_" + KnowledgePageTypes.ToText(type) + "_" + (slug ?? string.Empty);
        }

        /// <summary>从 id 里取 slug；格式不符返回 null。</summary>
        public static string SlugFromId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            string text = id.Trim();
            if (!text.StartsWith("kn_", StringComparison.Ordinal))
            {
                return null;
            }

            int second = text.IndexOf('_', 3);
            if (second < 0 || second == text.Length - 1)
            {
                return null;
            }

            return text.Substring(second + 1);
        }

        /// <summary>从 id 里取类型；格式不符返回 false。</summary>
        public static bool TryParseId(string id, out KnowledgePageType type, out string slug)
        {
            type = KnowledgePageType.Overview;
            slug = null;
            if (string.IsNullOrWhiteSpace(id) || !id.StartsWith("kn_", StringComparison.Ordinal))
            {
                return false;
            }

            int second = id.IndexOf('_', 3);
            if (second < 0)
            {
                return false;
            }

            string typeText = id.Substring(3, second - 3);
            if (!KnowledgePageTypes.TryParse(typeText, out type))
            {
                return false;
            }

            slug = id.Substring(second + 1);
            return slug.Length > 0;
        }

        public static string ShortHash(string text, int hexLength)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? string.Empty));
                var builder = new StringBuilder(digest.Length * 2);
                foreach (byte value in digest)
                {
                    builder.Append(value.ToString("x2", CultureInfo.InvariantCulture));
                }

                string hex = builder.ToString();
                return hex.Length <= hexLength ? hex : hex.Substring(0, hexLength);
            }
        }

        private static string NormalizeAscii(string text)
        {
            var builder = new StringBuilder();
            foreach (char c in text)
            {
                char lower = char.ToLowerInvariant(c);
                bool ascii = (lower >= 'a' && lower <= 'z') || (lower >= '0' && lower <= '9');
                builder.Append(ascii ? lower : ' ');
            }

            string collapsed = NonSlug.Replace(builder.ToString(), "-").Trim('-');
            if (collapsed.Length == 0)
            {
                return string.Empty;
            }

            // 只有一两个字母的英文标题信息量太低，让中文 / 符号标题统一走哈希。
            return AsciiWord.IsMatch(collapsed) && collapsed.Length >= 2 ? collapsed : string.Empty;
        }

        /// <summary>文件名 = slug + .md。</summary>
        public static string FileName(string slug)
        {
            return (slug ?? string.Empty) + ".md";
        }

        /// <summary>
        /// 页面相对知识根的路径（反斜杠）。实体页进 <c>entities\</c>、问答页进 <c>queries\</c>，
        /// 其余类型（含概览 / 模板）进 <c>wiki\</c> 根；<c>wiki</c> 内允许任意嵌套子文件夹，
        /// 页面放在哪一层由用户决定，类型只认 frontmatter 的 <c>type</c>。
        /// </summary>
        public static string RelativePagePath(KnowledgePageType type, string slug)
        {
            string name = FileName(slug);
            switch (type)
            {
                case KnowledgePageType.Entity:
                    return EntitiesFolder + "\\" + name;
                case KnowledgePageType.Query:
                    return QueriesFolder + "\\" + name;
                default:
                    return WikiFolder + "\\" + name;
            }
        }

        /// <summary>知识库根下的固定目录名。</summary>
        public const string WikiFolder = "wiki";

        public const string EntitiesFolder = "entities";

        public const string QueriesFolder = "queries";

        /// <summary>用户模板目录：只存放、不索引（md / txt / docx / xlsx / pptx 都允许）。</summary>
        public const string TemplateFolder = "template";

        /// <summary>从相对路径反推 slug。</summary>
        public static string SlugFromPath(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                return null;
            }

            string name = relativePath.Replace('/', '\\');
            int slash = name.LastIndexOf('\\');
            if (slash >= 0)
            {
                name = name.Substring(slash + 1);
            }

            return name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                ? name.Substring(0, name.Length - 3)
                : name;
        }

        /// <summary>把一组已有 id 转成 slug 集合，供 <see cref="Unique"/> 去重。</summary>
        public static HashSet<string> CollectSlugs(IEnumerable<KnowledgePage> pages)
        {
            var slugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (pages == null)
            {
                return slugs;
            }

            foreach (KnowledgePage page in pages)
            {
                if (page == null)
                {
                    continue;
                }

                string slug = SlugFromId(page.Id);
                if (!string.IsNullOrEmpty(slug))
                {
                    slugs.Add(slug);
                }
            }

            return slugs;
        }
    }
}
