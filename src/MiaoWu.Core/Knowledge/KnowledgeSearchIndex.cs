using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace MiaoWu.Core.Knowledge
{
    /// <summary>
    /// 倒排索引的最小文档输入。标题 / 摘要 / 标签 / 正文分别按权重进入打分，
    /// 正文只用于统计词频与截取摘要片段。
    /// </summary>
    public sealed class KnowledgeSearchDocument
    {
        public string Id { get; set; }

        public string Title { get; set; }

        public string Summary { get; set; }

        public string Body { get; set; }

        public IReadOnlyList<string> Tags { get; set; }

        public KnowledgePageType Type { get; set; }

        public KnowledgePageStatus Status { get; set; }

        public DateTimeOffset Updated { get; set; }
    }

    /// <summary>BM25 参数与中文分词（CJK bigram + 拉丁词）。</summary>
    public static class KnowledgeTokenizer
    {
        /// <summary>
        /// 切成检索词：连续 CJK 取 bigram（单字保留单字），连续拉丁 / 数字取小写词。
        /// 标点与空白只作为分隔。
        /// </summary>
        public static IReadOnlyList<string> Tokenize(string text)
        {
            var tokens = new List<string>();
            if (string.IsNullOrEmpty(text))
            {
                return tokens;
            }

            var buffer = new StringBuilder();
            int index = 0;
            while (index < text.Length)
            {
                char c = text[index];
                if (IsCjk(c))
                {
                    buffer.Length = 0;
                    int start = index;
                    while (index < text.Length && IsCjk(text[index]))
                    {
                        buffer.Append(text[index]);
                        index++;
                    }

                    string run = buffer.ToString();
                    if (run.Length == 1)
                    {
                        tokens.Add(run);
                    }
                    else
                    {
                        for (int i = 0; i < run.Length - 1; i++)
                        {
                            tokens.Add(run.Substring(i, 2));
                        }
                    }

                    if (index == start)
                    {
                        index++;
                    }

                    continue;
                }

                if (char.IsLetterOrDigit(c))
                {
                    buffer.Length = 0;
                    while (index < text.Length && char.IsLetterOrDigit(text[index]))
                    {
                        buffer.Append(char.ToLowerInvariant(text[index]));
                        index++;
                    }

                    string word = buffer.ToString();
                    if (word.Length > 0)
                    {
                        tokens.Add(word);
                    }

                    continue;
                }

                index++;
            }

            return tokens;
        }

        public static bool HasCjk(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            for (int i = 0; i < text.Length; i++)
            {
                if (IsCjk(text[i]))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsCjk(char c)
        {
            return (c >= 0x2E80 && c <= 0x9FFF)
                || (c >= 0xF900 && c <= 0xFAFF)
                || (c >= 0xFF00 && c <= 0xFFEF);
        }
    }

    /// <summary>
    /// 页面检索的 BM25 实现。规模目标 2,000 页 / 10,000 链接，内存索引足够；
    /// 索引由宿主在写入后失效重建，不依赖外部搜索服务。
    /// </summary>
    public sealed class KnowledgeSearchIndex
    {
        private const double K1 = 1.2;
        private const double B = 0.75;
        private const double TitleWeight = 3.0;
        private const double TagWeight = 2.0;
        private const double SummaryWeight = 1.6;
        private const double BodyWeight = 1.0;

        private readonly List<KnowledgeSearchDocument> _documents;
        private readonly Dictionary<string, List<Posting>> _terms;
        private readonly int[] _lengths;
        private readonly double _averageLength;
        private readonly HashSet<string> _titles;

        private KnowledgeSearchIndex(
            List<KnowledgeSearchDocument> documents,
            Dictionary<string, List<Posting>> terms,
            int[] lengths,
            double averageLength)
        {
            _documents = documents;
            _terms = terms;
            _lengths = lengths;
            _averageLength = averageLength <= 0 ? 1 : averageLength;
            _titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KnowledgeSearchDocument document in documents)
            {
                if (!string.IsNullOrWhiteSpace(document.Title))
                {
                    _titles.Add(document.Title.Trim());
                }
            }
        }

        public int DocumentCount
        {
            get { return _documents.Count; }
        }

        public static KnowledgeSearchIndex Build(IEnumerable<KnowledgeSearchDocument> documents)
        {
            var list = new List<KnowledgeSearchDocument>();
            if (documents != null)
            {
                foreach (KnowledgeSearchDocument document in documents)
                {
                    if (document != null && !string.IsNullOrWhiteSpace(document.Id))
                    {
                        list.Add(document);
                    }
                }
            }

            var terms = new Dictionary<string, List<Posting>>(StringComparer.Ordinal);
            var lengths = new int[list.Count];
            long totalLength = 0;

            for (int index = 0; index < list.Count; index++)
            {
                KnowledgeSearchDocument document = list[index];
                var frequencies = new Dictionary<string, double>(StringComparer.Ordinal);
                int weightedLength = 0;

                Accumulate(frequencies, document.Title, TitleWeight, ref weightedLength);
                Accumulate(frequencies, document.Summary, SummaryWeight, ref weightedLength);
                if (document.Tags != null)
                {
                    foreach (string tag in document.Tags)
                    {
                        Accumulate(frequencies, tag, TagWeight, ref weightedLength);
                    }
                }

                Accumulate(frequencies, document.Body, BodyWeight, ref weightedLength);

                lengths[index] = Math.Max(1, weightedLength);
                totalLength += lengths[index];

                foreach (KeyValuePair<string, double> pair in frequencies)
                {
                    List<Posting> postings;
                    if (!terms.TryGetValue(pair.Key, out postings))
                    {
                        postings = new List<Posting>();
                        terms[pair.Key] = postings;
                    }

                    postings.Add(new Posting(index, pair.Value));
                }
            }

            double average = list.Count == 0 ? 0 : (double)totalLength / list.Count;
            return new KnowledgeSearchIndex(list, terms, lengths, average);
        }

        private static void Accumulate(
            Dictionary<string, double> frequencies,
            string text,
            double weight,
            ref int weightedLength)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            IReadOnlyList<string> tokens = KnowledgeTokenizer.Tokenize(text);
            weightedLength += tokens.Count;
            foreach (string token in tokens)
            {
                double current;
                frequencies.TryGetValue(token, out current);
                frequencies[token] = current + weight;
            }
        }

        /// <summary>
        /// 检索。标题命中给额外加权（BM25 里标题已经是 3 倍词频，这里再按完整词命中加一点）；
        /// 返回按分数降序、最多 <paramref name="limit"/> 条。
        /// </summary>
        public IReadOnlyList<KnowledgeSearchHit> Search(
            string query,
            IEnumerable<KnowledgePageType> types,
            IEnumerable<string> tags,
            int limit)
        {
            var results = new List<KnowledgeSearchHit>();
            if (_documents.Count == 0 || string.IsNullOrWhiteSpace(query))
            {
                return results;
            }

            var typeFilter = new HashSet<KnowledgePageType>();
            if (types != null)
            {
                foreach (KnowledgePageType type in types)
                {
                    typeFilter.Add(type);
                }
            }

            var tagFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (tags != null)
            {
                foreach (string tag in tags)
                {
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        tagFilter.Add(tag.Trim());
                    }
                }
            }

            IReadOnlyList<string> tokens = KnowledgeTokenizer.Tokenize(query);
            if (tokens.Count == 0)
            {
                return results;
            }

            var scores = new double[_documents.Count];
            int documentCount = _documents.Count;
            foreach (string token in Distinct(tokens))
            {
                List<Posting> postings;
                if (!_terms.TryGetValue(token, out postings) || postings.Count == 0)
                {
                    continue;
                }

                double idf = Math.Log(1 + (documentCount - postings.Count + 0.5) / (postings.Count + 0.5));
                foreach (Posting posting in postings)
                {
                    double tf = posting.Frequency;
                    double denominator = tf + K1 * (1 - B + B * _lengths[posting.Document] / _averageLength);
                    scores[posting.Document] += idf * (tf * (K1 + 1) / denominator);
                }
            }

            // 完整查询串出现在标题 / 别名里时给固定加成，保证「注意力机制」这种短标题稳定排前。
            string trimmedQuery = query.Trim();
            for (int index = 0; index < _documents.Count; index++)
            {
                KnowledgeSearchDocument document = _documents[index];
                if (!string.IsNullOrWhiteSpace(document.Title)
                    && document.Title.IndexOf(trimmedQuery, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    scores[index] += 6.0;
                }
            }

            for (int index = 0; index < _documents.Count; index++)
            {
                if (scores[index] <= 0)
                {
                    continue;
                }

                KnowledgeSearchDocument document = _documents[index];
                if (typeFilter.Count > 0 && !typeFilter.Contains(document.Type))
                {
                    continue;
                }

                if (tagFilter.Count > 0 && !MatchesTags(document, tagFilter))
                {
                    continue;
                }

                results.Add(new KnowledgeSearchHit
                {
                    Id = document.Id,
                    Title = document.Title,
                    Summary = document.Summary,
                    Type = document.Type,
                    Status = document.Status,
                    Updated = document.Updated,
                    Snippet = BuildSnippet(document, tokens),
                    Score = Math.Round(scores[index], 3),
                    MatchedBy = "bm25"
                });
            }

            results.Sort((left, right) => right.Score.CompareTo(left.Score));
            int take = limit <= 0 ? 8 : limit;
            if (results.Count > take)
            {
                results.RemoveRange(take, results.Count - take);
            }

            return results;
        }

        private static bool MatchesTags(KnowledgeSearchDocument document, HashSet<string> tags)
        {
            if (document.Tags == null)
            {
                return false;
            }

            foreach (string tag in document.Tags)
            {
                if (!string.IsNullOrWhiteSpace(tag) && tags.Contains(tag.Trim()))
                {
                    return true;
                }
            }

            return false;
        }

        private static IEnumerable<string> Distinct(IReadOnlyList<string> tokens)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string token in tokens)
            {
                if (seen.Add(token))
                {
                    yield return token;
                }
            }
        }

        private static string BuildSnippet(KnowledgeSearchDocument document, IReadOnlyList<string> tokens)
        {
            string body = document.Body ?? string.Empty;
            if (body.Length == 0)
            {
                return document.Summary ?? string.Empty;
            }

            int best = -1;
            foreach (string token in tokens)
            {
                int position = body.IndexOf(token, StringComparison.OrdinalIgnoreCase);
                if (position >= 0 && (best < 0 || position < best))
                {
                    best = position;
                }
            }

            if (best < 0)
            {
                return KnowledgeMarkdown.MakeSummary(body, 140);
            }

            int start = Math.Max(0, best - 40);
            int length = Math.Min(140, body.Length - start);
            string snippet = body.Substring(start, length)
                .Replace("\r", " ")
                .Replace('\n', ' ')
                .Trim();
            if (start > 0)
            {
                snippet = "…" + snippet;
            }

            if (start + length < body.Length)
            {
                snippet += "…";
            }

            return snippet;
        }

        /// <summary>别名精确命中在服务层补一条结果；这里提供标题集合避免重复。</summary>
        public bool HasTitle(string title)
        {
            return !string.IsNullOrWhiteSpace(title) && _titles.Contains(title.Trim());
        }

        private sealed class Posting
        {
            public Posting(int document, double frequency)
            {
                Document = document;
                Frequency = frequency;
            }

            public int Document { get; }

            public double Frequency { get; }
        }
    }
}
