using System;
using System.Collections.Generic;
using MiaoWu.Core.Knowledge;
using Xunit;

namespace MiaoWu.Tests.Knowledge
{
    public sealed class KnowledgeFrontMatterTests
    {
        [Fact]
        public void ParsesScalarsInlineListsBlockListsAndBody()
        {
            string text =
                "---\n" +
                "schema: 1\n" +
                "id: kn_concept_attention-mechanism\n" +
                "type: concept\n" +
                "title: 注意力机制\n" +
                "summary: 用 QKV 加权聚合序列信息的建模方式。\n" +
                "aliases: [Attention, 注意力]\n" +
                "tags:\n" +
                "  - 深度学习\n" +
                "  - Transformer\n" +
                "status: stable\n" +
                "confidence: high\n" +
                "created: 2026-11-20T10:12:00+08:00\n" +
                "updated: 2026-12-02T19:20:00+08:00\n" +
                "sources:\n" +
                "  - raw/2026/11/3f9c1a2b-paper.md\n" +
                "related: [kn_entity_transformer]\n" +
                "---\n\n" +
                "## 定义\n" +
                "内容。\n";

            KnowledgeFrontMatter front = KnowledgeFrontMatter.Parse(text);
            KnowledgePage page = front.ToPage("wiki/concepts/a.md", null, "hash", text.Length);

            Assert.Empty(front.Errors);
            Assert.Equal("kn_concept_attention-mechanism", page.Id);
            Assert.Equal(KnowledgePageType.Concept, page.Type);
            Assert.Equal(KnowledgePageStatus.Stable, page.Status);
            Assert.Equal(KnowledgeConfidence.High, page.Confidence);
            Assert.Equal(new[] { "Attention", "注意力" }, page.Aliases);
            Assert.Equal(new[] { "深度学习", "Transformer" }, page.Tags);
            Assert.Equal(new[] { "raw/2026/11/3f9c1a2b-paper.md" }, page.Sources);
            Assert.Equal(new[] { "kn_entity_transformer" }, page.Related);
            Assert.Equal(2026, page.Updated.Year);
            Assert.StartsWith("## 定义", page.Body);
        }

        [Fact]
        public void MissingTerminatorIsReportedAndBodyIsPreserved()
        {
            KnowledgeFrontMatter front = KnowledgeFrontMatter.Parse("---\nid: kn_x\n没有结束线");

            Assert.NotEmpty(front.Errors);
            Assert.Equal("kn_x", front.GetString("id"));
            Assert.Contains("没有结束线", front.UnknownLines);
        }

        [Fact]
        public void ComposeRoundTripsKnownFieldsAndPreservesUnknownKeys()
        {
            KnowledgePage page = new KnowledgePage
            {
                Id = "kn_concept_test",
                Type = KnowledgePageType.Concept,
                Title = "测试",
                Summary = "摘要",
                Status = KnowledgePageStatus.Draft,
                Created = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.FromHours(8)),
                Updated = new DateTimeOffset(2026, 12, 2, 9, 30, 0, TimeSpan.FromHours(8)),
                Body = "## 定义\n内容。\n",
                UnknownFrontMatter = new List<string> { "custom: keep-me" }
            };
            page.Sources.Add("raw/2026/12/abcd1234-a.md");

            string text = KnowledgeFrontMatter.Compose(page);
            KnowledgeFrontMatter parsed = KnowledgeFrontMatter.Parse(text);
            KnowledgePage again = parsed.ToPage("wiki/concepts/test.md", null, null, text.Length);

            Assert.Equal("kn_concept_test", again.Id);
            Assert.Equal("测试", again.Title);
            Assert.Equal(page.Sources, again.Sources);
            Assert.Contains("custom: keep-me", text);
            Assert.Equal("## 定义\n内容。", again.Body.Trim());
        }
    }

    public sealed class KnowledgeSlugTests
    {
        [Fact]
        public void EnglishTitlesBecomeKebabCaseAndChineseTitlesBecomeHashes()
        {
            Assert.Equal("attention-is-all-you-need", KnowledgeSlug.FromTitle("Attention Is All You Need"));
            Assert.Equal("gpt-4", KnowledgeSlug.FromTitle("GPT-4"));

            string chinese = KnowledgeSlug.FromTitle("注意力机制");
            Assert.StartsWith("p", chinese);
            Assert.Equal(7, chinese.Length);
            Assert.Matches("^p[0-9a-f]{6}$", chinese);

            Assert.Equal(chinese, KnowledgeSlug.FromTitle("注意力机制"));
        }

        [Fact]
        public void DuplicateSlugGetsHashSuffix()
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "concept" };
            string unique = KnowledgeSlug.Unique("concept", existing);

            Assert.NotEqual("concept", unique);
            Assert.StartsWith("concept-", unique);
            Assert.DoesNotContain(unique, existing);
        }

        [Fact]
        public void BuildsAndParsesIds()
        {
            string id = KnowledgeSlug.BuildId(KnowledgePageType.Entity, "transformer");
            Assert.Equal("kn_entity_transformer", id);
            Assert.Equal("transformer", KnowledgeSlug.SlugFromId(id));

            KnowledgePageType type;
            string slug;
            Assert.True(KnowledgeSlug.TryParseId(id, out type, out slug));
            Assert.Equal(KnowledgePageType.Entity, type);
            Assert.Equal("transformer", slug);
            Assert.False(KnowledgeSlug.TryParseId("bad-id", out type, out slug));
        }

        [Fact]
        public void RelativePagePathUsesRootFolders()
        {
            Assert.Equal("wiki\\a.md", KnowledgeSlug.RelativePagePath(KnowledgePageType.Concept, "a"));
            Assert.Equal("wiki\\overview.md", KnowledgeSlug.RelativePagePath(KnowledgePageType.Overview, "overview"));
            Assert.Equal("wiki\\weekly.md", KnowledgeSlug.RelativePagePath(KnowledgePageType.Template, "weekly"));
            Assert.Equal("entities\\acme.md", KnowledgeSlug.RelativePagePath(KnowledgePageType.Entity, "acme"));
            Assert.Equal("queries\\how-to.md", KnowledgeSlug.RelativePagePath(KnowledgePageType.Query, "how-to"));
        }
    }

    public sealed class KnowledgeLinksTests
    {
        [Fact]
        public void ExtractsAllLinkForms()
        {
            IReadOnlyList<KnowledgeLink> links = KnowledgeLinks.Extract(
                "见 [[kn_concept_a]]、[[kn_entity_b|实体 B]] 与 [[kn_concept_c#定义]]。");

            Assert.Equal(3, links.Count);
            Assert.Equal("kn_concept_a", links[0].Id);
            Assert.Equal(string.Empty, links[0].Label);
            Assert.Equal("实体 B", links[1].Label);
            Assert.Equal("定义", links[2].Section);
        }

        [Fact]
        public void StripsLinksToPlainTextAndIgnoresMalformed()
        {
            Assert.Equal("见 A 与 B。", KnowledgeLinks.StripToText("见 [[kn_a|A]] 与 [[kn_b|B]]。"));
            Assert.Empty(KnowledgeLinks.Extract("[[未闭合"));
            Assert.Equal("[[kn_a]]", KnowledgeLinks.Render("kn_a", null));
            Assert.Equal("[[kn_a|A]]", KnowledgeLinks.Render("kn_a", "A"));
        }
    }

    public sealed class KnowledgeRedactorTests
    {
        [Fact]
        public void MasksCredentialsBeforeSendingToModel()
        {
            bool redacted;
            string text = KnowledgeRedactor.Redact(
                "api_key: sk-abcdefghijklmnopqrstuvwx\npassword=secret123\n普通正文",
                out redacted);

            Assert.True(redacted);
            Assert.DoesNotContain("sk-abcdefghijklmnopqrstuvwx", text);
            Assert.DoesNotContain("secret123", text);
            Assert.Contains("普通正文", text);
            Assert.Contains("[已脱敏", text);
        }

        [Fact]
        public void LeavesCleanTextUntouched()
        {
            bool redacted;
            Assert.Equal("普通正文", KnowledgeRedactor.Redact("普通正文", out redacted));
            Assert.False(redacted);
        }
    }

    public sealed class KnowledgeTokenizerTests
    {
        [Fact]
        public void CjkRunsBecomeBigramsAndLatinRunsBecomeWords()
        {
            IReadOnlyList<string> tokens = KnowledgeTokenizer.Tokenize("注意力机制 Transformer 模型");

            Assert.Contains("注意", tokens);
            Assert.Contains("意力", tokens);
            Assert.Contains("transformer", tokens);
            Assert.Contains("模型", tokens);
        }

        [Fact]
        public void SingleCjkCharacterStaysWhole()
        {
            Assert.Equal(new[] { "猫" }, KnowledgeTokenizer.Tokenize("猫"));
        }
    }

    public sealed class KnowledgeSearchIndexTests
    {
        private static KnowledgeSearchDocument Document(string id, string title, string body, string tag = null)
        {
            return new KnowledgeSearchDocument
            {
                Id = id,
                Title = title,
                Summary = KnowledgeMarkdown.MakeSummary(body, 80),
                Body = body,
                Tags = tag == null ? new List<string>() : new List<string> { tag },
                Type = KnowledgePageType.Concept,
                Status = KnowledgePageStatus.Stable,
                Updated = DateTimeOffset.Now
            };
        }

        [Fact]
        public void RanksTitleMatchAboveBodyOnlyMatch()
        {
            KnowledgeSearchIndex index = KnowledgeSearchIndex.Build(new[]
            {
                Document("kn_concept_attention", "注意力机制", "用 QKV 加权聚合序列信息。"),
                Document("kn_concept_other", "序列建模", "注意力机制是其中一种做法，注意力可以并行。")
            });

            IReadOnlyList<KnowledgeSearchHit> hits = index.Search("注意力机制", null, null, 5);

            Assert.Equal(2, hits.Count);
            Assert.Equal("kn_concept_attention", hits[0].Id);
            Assert.True(hits[0].Score > hits[1].Score);
            Assert.Equal("注意力机制", hits[0].Title);
        }

        [Fact]
        public void FiltersByTypeAndTag()
        {
            KnowledgeSearchDocument concept = Document("kn_concept_a", "注意力", "注意力机制", "深度学习");
            KnowledgeSearchDocument entity = Document("kn_entity_b", "注意力公司", "注意力产品");
            entity.Type = KnowledgePageType.Entity;

            KnowledgeSearchIndex index = KnowledgeSearchIndex.Build(new[] { concept, entity });

            Assert.Single(index.Search("注意力", new[] { KnowledgePageType.Entity }, null, 5));
            Assert.Single(index.Search("注意力", null, new[] { "深度学习" }, 5));
            Assert.Empty(index.Search("不存在的词", null, null, 5));
        }
    }

    public sealed class KnowledgeLintKeysTests
    {
        [Fact]
        public void BuildsStableKeyAndNormalizesWhitespace()
        {
            string key = KnowledgeLintKeys.For("kn_a", "KL-06", "index.md 里\n没有这一页。");
            Assert.Equal("kn_a|KL-06|index.md 里 没有这一页。", key);
            Assert.Equal(key, KnowledgeLintKeys.For(" kn_a ", " KL-06 ", "index.md 里  没有这一页。 "));
        }

        [Fact]
        public void MatchesExactPageRuleAndBareRuleKeys()
        {
            var finding = new KnowledgeLintFinding
            {
                Code = "KL-06",
                PageId = "kn_a",
                Detail = "index.md 里没有这一页。"
            };

            Assert.True(KnowledgeLintKeys.Matches(KnowledgeLintKeys.For(finding), finding));
            Assert.True(KnowledgeLintKeys.Matches("kn_a|KL-06", finding));
            Assert.True(KnowledgeLintKeys.Matches("KL-06", finding));
            Assert.False(KnowledgeLintKeys.Matches("kn_b|KL-06", finding));
            Assert.False(KnowledgeLintKeys.Matches(string.Empty, finding));
        }
    }
}
