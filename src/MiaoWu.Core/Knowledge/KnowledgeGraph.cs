using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace MiaoWu.Core.Knowledge
{
    /// <summary>图谱里的一个页面节点；未解析的内链目标是 <see cref="IsMissing"/> 的幽灵节点。</summary>
    public sealed class KnowledgeGraphNode
    {
        public string Id { get; set; }

        public string Title { get; set; }

        public KnowledgePageType Type { get; set; }

        public KnowledgePageStatus Status { get; set; }

        public string Summary { get; set; }

        public IReadOnlyList<string> Tags { get; set; }

        /// <summary>相对知识根、反斜杠路径；幽灵节点为空。</summary>
        public string RelativePath { get; set; }

        /// <summary>打开页面用的绝对路径；幽灵节点为空。</summary>
        public string AbsolutePath { get; set; }

        public int InboundCount { get; set; }

        public int OutboundCount { get; set; }

        /// <summary>入链 + 出链；决定节点大小。</summary>
        public int Degree
        {
            get { return InboundCount + OutboundCount; }
        }

        public bool IsMissing { get; set; }

        /// <summary>没有任何连接（孤立页）；幽灵节点不算。</summary>
        public bool IsOrphan
        {
            get { return !IsMissing && Degree == 0; }
        }

        public DateTimeOffset Updated { get; set; }

        public int SizeBytes { get; set; }
    }

    /// <summary>图谱里的一条有向连接（正文内链或 related）。</summary>
    public sealed class KnowledgeGraphEdge
    {
        public const string BodyKind = "body";

        public const string RelatedKind = "related";

        public string SourceId { get; set; }

        public string TargetId { get; set; }

        /// <summary>正文内链 / related。</summary>
        public string Kind { get; set; }

        /// <summary>同一对页面的重复链接数。</summary>
        public int Weight { get; set; }
    }

    /// <summary>知识库的一张连接图。</summary>
    public sealed class KnowledgeGraph
    {
        public KnowledgeGraph()
        {
            Nodes = new List<KnowledgeGraphNode>();
            Edges = new List<KnowledgeGraphEdge>();
        }

        public IReadOnlyList<KnowledgeGraphNode> Nodes { get; set; }

        public IReadOnlyList<KnowledgeGraphEdge> Edges { get; set; }

        /// <summary>真实页面数（不含幽灵节点、不含模板）。</summary>
        public int PageCount { get; set; }

        /// <summary>连接数（去重后的边）。</summary>
        public int LinkCount
        {
            get { return Edges.Count; }
        }

        public int MissingCount { get; set; }

        public int OrphanCount { get; set; }

        public bool IsEmpty
        {
            get { return Nodes.Count == 0; }
        }
    }

    /// <summary>
    /// 把知识页与正文内链 / related 变成图谱。只做纯数据变换，不读盘；
    /// 模板页默认不进图（与文件视图一致），指向模板的内链也不生成幽灵节点。
    /// </summary>
    public static class KnowledgeGraphBuilder
    {
        /// <summary>代码块与行内代码里的 <c>[[...]]</c> 只是语法示例，不能当成页面连接。</summary>
        private static readonly Regex FencedCode = new Regex(
            "```.*?```",
            RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex InlineCode = new Regex(
            "`[^`\\r\\n]*`",
            RegexOptions.Compiled);

        public static KnowledgeGraph Build(
            IEnumerable<KnowledgePage> pages,
            bool includeTemplates = false,
            bool includeMissing = true)
        {
            var graph = new KnowledgeGraph();
            var list = new List<KnowledgePage>();
            if (pages != null)
            {
                foreach (KnowledgePage page in pages)
                {
                    if (page != null && !string.IsNullOrWhiteSpace(page.Id))
                    {
                        list.Add(page);
                    }
                }
            }

            var byId = new Dictionary<string, KnowledgePage>(StringComparer.OrdinalIgnoreCase);
            foreach (KnowledgePage page in list)
            {
                if (!byId.ContainsKey(page.Id))
                {
                    byId[page.Id] = page;
                }
            }

            var nodeById = new Dictionary<string, KnowledgeGraphNode>(StringComparer.OrdinalIgnoreCase);
            var nodeList = new List<KnowledgeGraphNode>();
            foreach (KnowledgePage page in list
                .Where(p => includeTemplates || p.Type != KnowledgePageType.Template)
                .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
            {
                var node = new KnowledgeGraphNode
                {
                    Id = page.Id,
                    Title = DisplayTitle(page),
                    Type = page.Type,
                    Status = page.Status,
                    Summary = page.Summary ?? string.Empty,
                    Tags = page.Tags == null ? new List<string>() : new List<string>(page.Tags),
                    RelativePath = page.RelativePath,
                    AbsolutePath = page.AbsolutePath,
                    Updated = page.Updated,
                    SizeBytes = page.SizeBytes
                };

                nodeById[node.Id] = node;
                nodeList.Add(node);
            }

            graph.PageCount = CountPages(nodeList);
            var edges = new Dictionary<string, KnowledgeGraphEdge>(StringComparer.OrdinalIgnoreCase);

            foreach (KnowledgePage page in list)
            {
                if (!includeTemplates && page.Type == KnowledgePageType.Template)
                {
                    continue;
                }

                KnowledgeGraphNode source;
                if (!nodeById.TryGetValue(page.Id, out source))
                {
                    continue;
                }

                var links = new List<Tuple<string, string>>();
                foreach (KnowledgeLink link in KnowledgeLinks.Extract(StripCode(page.Body)))
                {
                    links.Add(Tuple.Create(link.Id, KnowledgeGraphEdge.BodyKind));
                }

                if (page.Related != null)
                {
                    foreach (string related in page.Related)
                    {
                        if (!string.IsNullOrWhiteSpace(related))
                        {
                            links.Add(Tuple.Create(related.Trim(), KnowledgeGraphEdge.RelatedKind));
                        }
                    }
                }

                foreach (Tuple<string, string> link in links)
                {
                    string targetId = (link.Item1 ?? string.Empty).Trim();
                    if (targetId.Length == 0
                        || string.Equals(targetId, source.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    KnowledgePage targetPage;
                    if (byId.TryGetValue(targetId, out targetPage)
                        && !includeTemplates
                        && targetPage.Type == KnowledgePageType.Template)
                    {
                        // 指向模板的链接不是知识关系，安静跳过。
                        continue;
                    }

                    KnowledgeGraphNode target;
                    if (!nodeById.TryGetValue(targetId, out target))
                    {
                        if (!includeMissing)
                        {
                            continue;
                        }

                        target = new KnowledgeGraphNode
                        {
                            Id = targetId,
                            Title = MissingTitle(targetId),
                            IsMissing = true
                        };
                        nodeById[targetId] = target;
                        nodeList.Add(target);
                    }

                    string key = source.Id + "\n" + target.Id;
                    KnowledgeGraphEdge edge;
                    if (edges.TryGetValue(key, out edge))
                    {
                        edge.Weight++;
                        if (string.Equals(link.Item2, KnowledgeGraphEdge.BodyKind, StringComparison.Ordinal))
                        {
                            edge.Kind = KnowledgeGraphEdge.BodyKind;
                        }

                        continue;
                    }

                    edges[key] = new KnowledgeGraphEdge
                    {
                        SourceId = source.Id,
                        TargetId = target.Id,
                        Kind = link.Item2,
                        Weight = 1
                    };
                }
            }

            var edgeList = edges.Values
                .OrderBy(e => e.SourceId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.TargetId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (KnowledgeGraphEdge edge in edgeList)
            {
                KnowledgeGraphNode source;
                KnowledgeGraphNode target;
                if (nodeById.TryGetValue(edge.SourceId, out source))
                {
                    source.OutboundCount++;
                }

                if (nodeById.TryGetValue(edge.TargetId, out target))
                {
                    target.InboundCount++;
                }
            }

            graph.Nodes = nodeList;
            graph.Edges = edgeList;
            graph.MissingCount = nodeList.Count(n => n.IsMissing);
            graph.OrphanCount = nodeList.Count(n => n.IsOrphan);
            return graph;
        }

        /// <summary>未解析目标显示成页面 id 去掉类型前缀后的 slug，读起来比整串 id 自然。</summary>
        private static string MissingTitle(string id)
        {
            KnowledgePageType type;
            string slug;
            if (KnowledgeSlug.TryParseId(id, out type, out slug) && !string.IsNullOrWhiteSpace(slug))
            {
                return slug;
            }

            return id;
        }

        private static string StripCode(string markdown)
        {
            if (string.IsNullOrEmpty(markdown))
            {
                return string.Empty;
            }

            string text = FencedCode.Replace(markdown, " ");
            return InlineCode.Replace(text, " ");
        }

        private static int CountPages(IEnumerable<KnowledgeGraphNode> nodes)
        {
            int count = 0;
            foreach (KnowledgeGraphNode node in nodes)
            {
                if (!node.IsMissing)
                {
                    count++;
                }
            }

            return count;
        }

        private static string DisplayTitle(KnowledgePage page)
        {
            if (!string.IsNullOrWhiteSpace(page.Title))
            {
                return page.Title.Trim();
            }

            return string.IsNullOrWhiteSpace(page.Id) ? "未命名" : page.Id;
        }
    }

    /// <summary>归一化到 0–1 的画布坐标。</summary>
    public struct KnowledgeGraphPoint
    {
        public KnowledgeGraphPoint(double x, double y)
        {
            X = x;
            Y = y;
        }

        public double X { get; }

        public double Y { get; }
    }

    /// <summary>
    /// 简单的力导向布局：斥力 + 边弹簧 + 向心引力，确定性初始环（按 id 抖动），
    /// 最后等比缩放并居中到 0–1。只做数学，便于单测；节点数量由调用方限制。
    /// </summary>
    public static class KnowledgeGraphLayout
    {
        /// <summary>画布内边距（归一化），节点中心不会贴边。</summary>
        public const double Padding = 0.08;

        /// <summary>超过这个规模就减少迭代，保持打开速度。</summary>
        public const int FastNodeCount = 150;

        public static IReadOnlyDictionary<string, KnowledgeGraphPoint> Compute(
            KnowledgeGraph graph,
            int iterations = 0)
        {
            var result = new Dictionary<string, KnowledgeGraphPoint>(StringComparer.OrdinalIgnoreCase);
            if (graph == null || graph.Nodes == null || graph.Nodes.Count == 0)
            {
                return result;
            }

            IReadOnlyList<KnowledgeGraphNode> nodes = graph.Nodes;
            int count = nodes.Count;
            if (count == 1)
            {
                result[nodes[0].Id] = new KnowledgeGraphPoint(0.5, 0.5);
                return result;
            }

            var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var xs = new double[count];
            var ys = new double[count];
            for (int index = 0; index < count; index++)
            {
                indexById[nodes[index].Id] = index;
                double angle = (2 * Math.PI * index / count) - (Math.PI / 2);
                double jitter = (StableUnit(nodes[index].Id) - 0.5) * 0.06;
                double radius = 0.32 + jitter;
                xs[index] = 0.5 + (radius * Math.Cos(angle));
                ys[index] = 0.5 + (radius * Math.Sin(angle));
            }

            double k = Math.Sqrt((1.0 - (2 * Padding)) / count);
            int rounds = iterations > 0
                ? iterations
                : count <= FastNodeCount ? 260 : 150;

            var dx = new double[count];
            var dy = new double[count];

            for (int round = 0; round < rounds; round++)
            {
                // 温度线性降到 0：前半程铺开，后半程只做微调，避免一直漂移。
                double cooling = Math.Max(0.02, 1.0 - ((double)round / rounds));

                for (int i = 0; i < count; i++)
                {
                    dx[i] = 0;
                    dy[i] = 0;
                }

                // 斥力：O(n²)，节点上限由视图控制在 300 以内。
                for (int i = 0; i < count; i++)
                {
                    for (int j = i + 1; j < count; j++)
                    {
                        double deltaX = xs[i] - xs[j];
                        double deltaY = ys[i] - ys[j];
                        double distance = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
                        if (distance < 1e-4)
                        {
                            deltaX = 1e-3 * (1 + (i % 7));
                            deltaY = 1e-3 * (1 + (j % 5));
                            distance = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
                        }

                        double force = (k * k) / distance;
                        double fx = (deltaX / distance) * force;
                        double fy = (deltaY / distance) * force;
                        dx[i] += fx;
                        dy[i] += fy;
                        dx[j] -= fx;
                        dy[j] -= fy;
                    }
                }

                // 边弹簧：把相连的页拉近；权重最多算 3 次。
                foreach (KnowledgeGraphEdge edge in graph.Edges)
                {
                    int source;
                    int target;
                    if (!indexById.TryGetValue(edge.SourceId, out source)
                        || !indexById.TryGetValue(edge.TargetId, out target)
                        || source == target)
                    {
                        continue;
                    }

                    double deltaX = xs[source] - xs[target];
                    double deltaY = ys[source] - ys[target];
                    double distance = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
                    if (distance < 1e-4)
                    {
                        continue;
                    }

                    double weight = 1 + Math.Min(2, Math.Max(0, edge.Weight - 1));
                    double force = ((distance * distance) / k) * weight;
                    double fx = (deltaX / distance) * force;
                    double fy = (deltaY / distance) * force;
                    dx[source] -= fx;
                    dy[source] -= fy;
                    dx[target] += fx;
                    dy[target] += fy;
                }

                // 向心引力：防止孤立页被斥力推到画布外。
                for (int i = 0; i < count; i++)
                {
                    dx[i] += (0.5 - xs[i]) * 0.004;
                    dy[i] += (0.5 - ys[i]) * 0.004;
                }

                double limit = k * 0.9 * cooling;
                for (int i = 0; i < count; i++)
                {
                    double length = Math.Sqrt((dx[i] * dx[i]) + (dy[i] * dy[i]));
                    if (length > limit && length > 0)
                    {
                        dx[i] = (dx[i] / length) * limit;
                        dy[i] = (dy[i] / length) * limit;
                    }

                    // 始终留在单位画布内，防止个别节点飞远后把其余节点挤扁。
                    xs[i] = Math.Max(0.02, Math.Min(0.98, xs[i] + dx[i]));
                    ys[i] = Math.Max(0.02, Math.Min(0.98, ys[i] + dy[i]));
                }
            }

            Normalize(nodes, xs, ys, result);
            return result;
        }

        private static void Normalize(
            IReadOnlyList<KnowledgeGraphNode> nodes,
            double[] xs,
            double[] ys,
            Dictionary<string, KnowledgeGraphPoint> result)
        {
            double minX = double.MaxValue;
            double minY = double.MaxValue;
            double maxX = double.MinValue;
            double maxY = double.MinValue;
            for (int index = 0; index < xs.Length; index++)
            {
                minX = Math.Min(minX, xs[index]);
                minY = Math.Min(minY, ys[index]);
                maxX = Math.Max(maxX, xs[index]);
                maxY = Math.Max(maxY, ys[index]);
            }

            double extentX = maxX - minX;
            double extentY = maxY - minY;
            double extent = Math.Max(extentX, extentY);
            double available = 1.0 - (2 * Padding);
            double scale = extent > 1e-6 ? available / extent : 1;

            for (int index = 0; index < xs.Length; index++)
            {
                double x = extent > 1e-6
                    ? Padding + ((xs[index] - minX) * scale)
                    : 0.5;
                double y = extent > 1e-6
                    ? Padding + ((ys[index] - minY) * scale)
                    : 0.5;
                result[nodes[index].Id] = new KnowledgeGraphPoint(
                    Clamp(x, Padding, 1 - Padding),
                    Clamp(y, Padding, 1 - Padding));
            }
        }

        private static double Clamp(double value, double min, double max)
        {
            return value < min ? min : value > max ? max : value;
        }

        /// <summary>稳定哈希（FNV-1a）→ 0–1；不用 string.GetHashCode，跨进程可复现。</summary>
        private static double StableUnit(string text)
        {
            uint hash = 2166136261;
            foreach (char c in text ?? string.Empty)
            {
                hash ^= c;
                hash *= 16777619;
            }

            return hash / (double)uint.MaxValue;
        }
    }
}
