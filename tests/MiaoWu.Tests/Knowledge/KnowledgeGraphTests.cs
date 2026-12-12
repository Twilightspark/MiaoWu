using System;
using System.Collections.Generic;
using System.Linq;
using MiaoWu.Core.Knowledge;
using Xunit;

namespace MiaoWu.Tests.Knowledge
{
    public sealed class KnowledgeGraphTests
    {
        [Fact]
        public void BuildsNodesEdgesMissingOrphansAndSkipsTemplates()
        {
            var pages = new List<KnowledgePage>
            {
                Page("kn_concept_alpha", KnowledgePageType.Concept, "Alpha",
                    "见 [[kn_entity_beta]]、[[kn_entity_beta|Beta]] 与 [[kn_concept_missing]]，还有 [[kn_concept_alpha]]。\n"
                    + "写法示例：`[[kn_inline_code_only]]`。\n"
                    + "```\n[[kn_fence_code_only]]\n```\n"),
                Page("kn_entity_beta", KnowledgePageType.Entity, "Beta", "回到 [[kn_concept_alpha]]。"),
                Page("kn_query_lonely", KnowledgePageType.Query, "Lonely", "没有内链。"),
                Page("kn_template_weekly", KnowledgePageType.Template, "Weekly", "模板正文。")
            };
            pages[0].Related.Add("kn_entity_beta");
            pages[2].Body = "只指向模板：[[kn_template_weekly]]。";

            KnowledgeGraph graph = KnowledgeGraphBuilder.Build(pages);

            Assert.Equal(3, graph.PageCount);
            Assert.Equal(4, graph.Nodes.Count);
            Assert.Equal(3, graph.LinkCount);
            Assert.Equal(1, graph.MissingCount);

            KnowledgeGraphNode alpha = graph.Nodes.Single(n => n.Id == "kn_concept_alpha");
            Assert.Equal(2, alpha.OutboundCount);
            Assert.Equal(1, alpha.InboundCount);
            Assert.Equal(3, alpha.Degree);
            Assert.False(alpha.IsOrphan);

            KnowledgeGraphNode beta = graph.Nodes.Single(n => n.Id == "kn_entity_beta");
            Assert.Equal(1, beta.OutboundCount);
            Assert.Equal(1, beta.InboundCount);

            KnowledgeGraphNode lonely = graph.Nodes.Single(n => n.Id == "kn_query_lonely");
            Assert.True(lonely.IsOrphan);
            Assert.Equal(1, graph.OrphanCount);

            KnowledgeGraphNode missing = graph.Nodes.Single(n => n.IsMissing);
            Assert.Equal("kn_concept_missing", missing.Id);
            Assert.Equal(1, missing.InboundCount);
            Assert.False(missing.IsOrphan);

            Assert.DoesNotContain(graph.Nodes, n => n.Id == "kn_template_weekly");
            Assert.DoesNotContain(graph.Edges, e => e.TargetId == "kn_template_weekly");
            Assert.DoesNotContain(graph.Nodes, n => n.Id == "kn_inline_code_only");
            Assert.DoesNotContain(graph.Nodes, n => n.Id == "kn_fence_code_only");

            KnowledgeGraphEdge alphaBeta = graph.Edges.Single(e =>
                e.SourceId == "kn_concept_alpha" && e.TargetId == "kn_entity_beta");
            Assert.Equal(3, alphaBeta.Weight);
            Assert.Equal(KnowledgeGraphEdge.BodyKind, alphaBeta.Kind);

            // 自链接不生成边。
            Assert.DoesNotContain(graph.Edges, e =>
                e.SourceId == "kn_concept_alpha" && e.TargetId == "kn_concept_alpha");
        }

        [Fact]
        public void CanIncludeTemplatesAndHideMissingNodes()
        {
            var pages = new List<KnowledgePage>
            {
                Page("kn_concept_alpha", KnowledgePageType.Concept, "Alpha", "见 [[kn_template_weekly]]。"),
                Page("kn_template_weekly", KnowledgePageType.Template, "Weekly", "")
            };

            KnowledgeGraph withoutMissing = KnowledgeGraphBuilder.Build(pages, includeMissing: false);
            Assert.Single(withoutMissing.Nodes);
            Assert.Empty(withoutMissing.Edges);

            KnowledgeGraph withTemplates = KnowledgeGraphBuilder.Build(pages, includeTemplates: true);
            Assert.Equal(2, withTemplates.PageCount);
            Assert.Equal(1, withTemplates.LinkCount);
            Assert.Equal(0, withTemplates.MissingCount);
        }

        [Fact]
        public void LayoutIsDeterministicAndStaysInsideTheUnitBox()
        {
            var pages = new List<KnowledgePage>();
            for (int index = 0; index < 12; index++)
            {
                KnowledgePage page = Page(
                    "kn_concept_p" + index.ToString("00"),
                    KnowledgePageType.Concept,
                    "P" + index,
                    index == 0 ? "见 [[kn_concept_p01]] 与 [[kn_concept_p02]]。" : "见 [[kn_concept_p00]]。");
                pages.Add(page);
            }

            KnowledgeGraph graph = KnowledgeGraphBuilder.Build(pages);
            IReadOnlyDictionary<string, KnowledgeGraphPoint> first = KnowledgeGraphLayout.Compute(graph, 60);
            IReadOnlyDictionary<string, KnowledgeGraphPoint> second = KnowledgeGraphLayout.Compute(graph, 60);

            Assert.Equal(graph.Nodes.Count, first.Count);
            foreach (KnowledgeGraphNode node in graph.Nodes)
            {
                KnowledgeGraphPoint point = first[node.Id];
                Assert.InRange(point.X, KnowledgeGraphLayout.Padding, 1 - KnowledgeGraphLayout.Padding);
                Assert.InRange(point.Y, KnowledgeGraphLayout.Padding, 1 - KnowledgeGraphLayout.Padding);
                Assert.False(double.IsNaN(point.X) || double.IsNaN(point.Y));

                KnowledgeGraphPoint again = second[node.Id];
                Assert.Equal(point.X, again.X, 9);
                Assert.Equal(point.Y, again.Y, 9);
            }

            Assert.True(first.Values.Select(p => Math.Round(p.X, 3) + "/" + Math.Round(p.Y, 3)).Distinct().Count() > 6);
        }

        [Fact]
        public void LayoutCentersSingleNodeAndHandlesEmptyGraph()
        {
            var pages = new List<KnowledgePage>
            {
                Page("kn_concept_only", KnowledgePageType.Concept, "Only", "")
            };

            KnowledgeGraph graph = KnowledgeGraphBuilder.Build(pages);
            IReadOnlyDictionary<string, KnowledgeGraphPoint> points = KnowledgeGraphLayout.Compute(graph);

            KnowledgeGraphPoint point = points["kn_concept_only"];
            Assert.Equal(0.5, point.X, 9);
            Assert.Equal(0.5, point.Y, 9);
            Assert.Empty(KnowledgeGraphLayout.Compute(new KnowledgeGraph()));
        }

        [Fact]
        public void UsesIdAsTitleWhenPageHasNoTitle()
        {
            KnowledgePage page = Page("kn_entity_untitled", KnowledgePageType.Entity, null, "");
            KnowledgeGraph graph = KnowledgeGraphBuilder.Build(new[] { page });

            Assert.Equal("kn_entity_untitled", graph.Nodes[0].Title);
            Assert.Equal("kn_entity_untitled", graph.Nodes[0].Id);
        }

        private static KnowledgePage Page(
            string id,
            KnowledgePageType type,
            string title,
            string body)
        {
            return new KnowledgePage
            {
                Id = id,
                Type = type,
                Title = title,
                Body = body,
                RelativePath = "wiki\\" + id + ".md",
                AbsolutePath = "C:\\knowledge\\wiki\\" + id + ".md"
            };
        }
    }
}
