using System;
using System.Collections.Generic;
using System.Linq;
using MiaoWu.Core.Knowledge;
using MiaoWu.Core.Settings;
using Xunit;

namespace MiaoWu.Tests.Knowledge
{
    public sealed class KnowledgeValidatorTests
    {
        private static KnowledgePage Page(
            string id,
            KnowledgePageType type,
            string title,
            string body,
            params string[] sources)
        {
            var page = new KnowledgePage
            {
                Id = id,
                Type = type,
                RawType = KnowledgePageTypes.ToText(type),
                RawStatus = "stable",
                Title = title,
                Summary = "摘要",
                Status = KnowledgePageStatus.Stable,
                Created = DateTimeOffset.Now.AddDays(-2),
                Updated = DateTimeOffset.Now.AddDays(-1),
                Body = body,
                RelativePath = "wiki/" + (KnowledgePageTypes.Folder(type).Length == 0 ? string.Empty : KnowledgePageTypes.Folder(type) + "/") + "x.md",
                SizeBytes = 1000
            };
            page.Sources.AddRange(sources);
            return page;
        }

        private static KnowledgeLibrarySnapshot Snapshot(params KnowledgePage[] pages)
        {
            var snapshot = new KnowledgeLibrarySnapshot
            {
                Pages = pages.ToList(),
                IndexMarkdown = "# 知识索引\n" + string.Join("\n", pages.Select(p => "- " + p.Id)),
                Now = DateTimeOffset.Now,
                MaxPageBytes = 65536,
                StaleAfterDays = 365
            };
            foreach (KnowledgePage page in pages)
            {
                foreach (string source in page.Sources)
                {
                    snapshot.RawPaths.Add(source);
                }
            }

            return snapshot;
        }

        private static bool Has(KnowledgeLintReport report, string code)
        {
            return report.Findings.Any(f => f.Code == code);
        }

        [Fact]
        public void ReportsMissingFrontMatterFieldsAndBrokenLinks()
        {
            KnowledgePage page = Page(
                "kn_concept_a",
                KnowledgePageType.Concept,
                "A",
                "## 定义\n见 [[kn_missing]]。\n## 要点\n…\n## 争议与冲突\n…\n## 相关\n…\n## 来源\n（来源：raw/a.md）",
                "raw/a.md");
            page.Summary = null;
            page.RawStatus = null;

            KnowledgeLintReport report = KnowledgeValidator.Validate(Snapshot(page));

            Assert.True(Has(report, KnowledgeValidator.FrontMatter));
            Assert.True(Has(report, KnowledgeValidator.BrokenLink));
        }

        [Fact]
        public void ReportsMissingRawDuplicateTitleAndSelfLink()
        {
            KnowledgePage one = Page(
                "kn_concept_a",
                KnowledgePageType.Concept,
                "同名",
                "## 定义\n见 [[kn_concept_a]] 与 [[kn_concept_b]]。\n## 要点\n…\n## 争议与冲突\n…\n## 相关\n…\n## 来源\n…",
                "raw/missing.md");
            KnowledgePage two = Page(
                "kn_concept_b",
                KnowledgePageType.Concept,
                "同名",
                "## 定义\n…\n## 要点\n…\n## 争议与冲突\n…\n## 相关\n…\n## 来源\n…",
                "raw/b.md");

            KnowledgeLibrarySnapshot snapshot = Snapshot(one, two);
            snapshot.RawPaths.Remove("raw/missing.md");
            KnowledgeLintReport report = KnowledgeValidator.Validate(snapshot);

            Assert.True(Has(report, KnowledgeValidator.MissingRaw));
            Assert.True(Has(report, KnowledgeValidator.DuplicateTitle));
            Assert.True(Has(report, KnowledgeValidator.SelfLink));
        }

        [Fact]
        public void ReportsOrphanWrongDirectoryAndIndexDamage()
        {
            KnowledgePage page = Page(
                "kn_entity_a",
                KnowledgePageType.Entity,
                "A",
                "## 是什么\n…\n## 关键事实\n…\n## 关系\n…\n## 来源\n…",
                "raw/a.md");
            page.RelativePath = "wiki/concepts/a.md";

            KnowledgeLibrarySnapshot snapshot = Snapshot(page);
            snapshot.IndexMarkdown = string.Empty;
            KnowledgeLintReport report = KnowledgeValidator.Validate(snapshot);

            Assert.True(Has(report, KnowledgeValidator.Orphan));
            Assert.True(Has(report, KnowledgeValidator.WrongDirectory));
            Assert.True(Has(report, KnowledgeValidator.IndexDamaged));
        }

        [Fact]
        public void ReportsTemplateVariableMismatch()
        {
            KnowledgePage template = Page(
                "kn_template_weekly",
                KnowledgePageType.Template,
                "周报",
                "## 结构\n# {{period_start}} 至 {{period_missing}}\n");
            template.Variables.Add("period_start");
            template.Variables.Add("unused_variable");
            template.Sources.Clear();

            KnowledgeLintReport report = KnowledgeValidator.Validate(Snapshot(template));

            Assert.True(Has(report, KnowledgeValidator.TemplateVariables));
            Assert.Contains(report.Findings, f => f.Detail.Contains("period_missing"));
            Assert.Contains(report.Findings, f => f.Detail.Contains("unused_variable"));
        }

        [Fact]
        public void IgnoredCodesAreNotReported()
        {
            KnowledgePage page = Page(
                "kn_concept_a",
                KnowledgePageType.Concept,
                "A",
                "## 定义\n见 [[kn_missing]]。\n## 要点\n…\n## 争议与冲突\n…\n## 相关\n…\n## 来源\n…",
                "raw/a.md");
            KnowledgeLibrarySnapshot snapshot = Snapshot(page);
            snapshot.IgnoredCodes.Add("kn_concept_a|KL-04");

            Assert.False(Has(KnowledgeValidator.Validate(snapshot), KnowledgeValidator.BrokenLink));
        }

        [Fact]
        public void AllRuleCodesAreDocumentedAndUnique()
        {
            Assert.Equal(21, KnowledgeValidator.AllRules.Count);
            Assert.Equal(KnowledgeValidator.AllRules.Count, KnowledgeValidator.AllRules.Distinct().Count());
        }
    }

    public sealed class KnowledgeMarkdownTests
    {
        [Fact]
        public void ReadsAndAppendsSections()
        {
            string body = "## 定义\n旧内容。\n\n## 要点\n- 一\n\n## 笔记\n我写的。";

            Assert.Equal("旧内容。", KnowledgeMarkdown.GetSection(body, "定义"));
            Assert.True(KnowledgeMarkdown.ContainsSection(body, "要点"));

            string appended = KnowledgeMarkdown.AppendToSection(body, "要点", "- 二");
            Assert.Contains("- 一\n\n- 二", appended);

            string result;
            Assert.False(KnowledgeMarkdown.TryReplaceSection(body, "笔记", "覆盖", out result));
            Assert.True(KnowledgeMarkdown.TryReplaceSection(body, "定义", "新内容。", out result));
            Assert.Contains("## 定义\n新内容。", result);
            Assert.Contains("## 笔记\n我写的。", result);
        }

        [Fact]
        public void EnsureSectionsAddsMissingRequiredOnes()
        {
            string body = KnowledgeMarkdown.EnsureSections(KnowledgePageType.Concept, "## 定义\n内容。");

            foreach (string section in KnowledgePageTypes.RequiredSections(KnowledgePageType.Concept))
            {
                Assert.True(KnowledgeMarkdown.ContainsSection(body, section), section);
            }
        }
    }

    public sealed class KnowledgeSettingsTests
    {
        [Fact]
        public void DefaultsAndNormalizeClampValues()
        {
            KnowledgeSettings defaults = KnowledgeSettings.Normalize(new KnowledgeSettings());
            Assert.True(defaults.Enabled);
            Assert.False(defaults.AutoCompile);
            Assert.True(defaults.ArchiveAnswers);
            Assert.Equal(5000, defaults.MaxPages);
            Assert.Contains(".env", defaults.Excludes);

            KnowledgeSettings broken = KnowledgeSettings.Normalize(new KnowledgeSettings
            {
                MaxPages = 1,
                HistoryVersions = 0,
                Excludes = new List<string>()
            });
            Assert.Equal(5000, broken.MaxPages);
            Assert.Equal(20, broken.HistoryVersions);
            Assert.Contains("*.key", broken.Excludes);
        }

        [Fact]
        public void RootPolicyRejectsUnsafeLocations()
        {
            string data = @"C:\Users\me\.miaowu";
            Assert.Equal(@"C:\Users\me\.miaowu\knowledge", KnowledgeRootPolicy.Resolve(null, data));
            Assert.Null(KnowledgeRootPolicy.Validate("", null, null, null, null));
            Assert.NotNull(KnowledgeRootPolicy.Validate(@"\\server\share\k", null, null, null, null));
            Assert.NotNull(KnowledgeRootPolicy.Validate(@"C:\", null, null, null, null));
            Assert.NotNull(KnowledgeRootPolicy.Validate(
                @"D:\AI\MiaoWu\proj\.miaowu\knowledge",
                null,
                @"D:\AI\MiaoWu\app",
                @"C:\Windows",
                new[] { @"D:\AI\MiaoWu\proj" }));
        }

        [Fact]
        public void IsInsideNormalizesSeparatorsAndCase()
        {
            Assert.True(KnowledgeRootPolicy.IsInside(@"C:\data", @"c:\DATA\knowledge"));
            Assert.False(KnowledgeRootPolicy.IsInside(@"C:\data", @"C:\database"));
        }
    }
}
