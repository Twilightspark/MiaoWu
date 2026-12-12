using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Knowledge;
using MiaoWu.Core.Settings;
using MiaoWu.Infrastructure.Knowledge;
using Xunit;

namespace MiaoWu.Tests.Knowledge
{
    public sealed class KnowledgeServiceTests : IDisposable
    {
        private readonly string _dataDirectory;
        private readonly KnowledgeSettings _settings;
        private readonly KnowledgeService _service;

        public KnowledgeServiceTests()
        {
            _dataDirectory = Path.Combine(Path.GetTempPath(), "miaowu-kn-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dataDirectory);
            _settings = new KnowledgeSettings { Enabled = true };
            _service = new KnowledgeService(new KnowledgeServiceOptions
            {
                DataDirectory = _dataDirectory,
                BackupsDirectory = Path.Combine(_dataDirectory, "backups"),
                Settings = () => _settings,
                ModelClient = new FakeModelClient(),
                Log = null
            });
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_dataDirectory))
                {
                    Directory.Delete(_dataDirectory, true);
                }
            }
            catch (Exception)
            {
            }
        }

        [Fact]
        public async Task IngestsTextDeduplicatesAndCompilesIntoPages()
        {
            var request = new KnowledgeIngestRequest
            {
                Text = "# Attention\n\n注意力机制用 QKV 加权聚合序列信息。\n",
                Title = "Attention Is All You Need",
                Tags = new List<string> { "Transformer" }
            };

            KnowledgeIngestResult first = await _service.IngestAsync(request, CancellationToken.None);
            Assert.Equal(KnowledgeIngestStatus.Ingested, first.Status);
            Assert.NotNull(first.Primary);
            Assert.StartsWith("raw\\", first.Primary.RawPath.Replace('/', '\\'));
            Assert.True(File.Exists(Path.Combine(_dataDirectory, "knowledge", first.Primary.RawPath.Replace('/', '\\'))));

            KnowledgeIngestResult second = await _service.IngestAsync(request, CancellationToken.None);
            Assert.Equal(KnowledgeIngestStatus.Duplicate, second.Status);
            Assert.True(second.Primary.Duplicate);

            KnowledgeCompileResult result = await _service.CompileAsync(
                new KnowledgeCompileRequest { RawPath = first.Primary.RawPath },
                CancellationToken.None);

            Assert.True(result.Success, result.Message);
            Assert.Contains(result.PagesCreated, id => id.StartsWith("kn_source_"));
            Assert.Contains(result.PagesCreated, id => id.StartsWith("kn_entity_"));

            IReadOnlyList<KnowledgePageSummary> pages = _service.List(new KnowledgeQuery());
            Assert.Contains(pages, page => page.Id == result.SourcePageId);

            IReadOnlyList<KnowledgeSearchHit> hits = _service.Search(new KnowledgeSearchRequest
            {
                Query = "Transformer",
                Limit = 8
            });
            Assert.Contains(hits, hit => hit.Title.Contains("Transformer"));

            KnowledgePage source = _service.Read(result.SourcePageId);
            Assert.Contains("来源", source.Body);
            Assert.NotEmpty(source.Sources);
        }

        [Fact]
        public async Task RejectsWritesWithStaleHashAndProtectsUserSections()
        {
            KnowledgeIngestResult ingest = await _service.IngestAsync(
                new KnowledgeIngestRequest { Text = "正文", Title = "冲突测试" },
                CancellationToken.None);
            KnowledgeCompileResult compile = await _service.CompileAsync(
                new KnowledgeCompileRequest { RawPath = ingest.Primary.RawPath },
                CancellationToken.None);

            KnowledgePage page = _service.Read(compile.SourcePageId);
            KnowledgeWriteResult conflict = await _service.WriteAsync(new KnowledgeWriteRequest
            {
                PageId = page.Id,
                BaseHash = "sha256:deadbeef",
                Operations = new List<KnowledgePatchOperation>
                {
                    new KnowledgePatchOperation
                    {
                        Kind = KnowledgePatchOperation.AppendSection,
                        Section = "要点",
                        Markdown = "- 新要点"
                    }
                }
            }, CancellationToken.None);

            Assert.False(conflict.Success);
            Assert.Equal("knowledge_conflict", conflict.ErrorCode);
            Assert.False(string.IsNullOrEmpty(conflict.CurrentHash));

            KnowledgeWriteResult userSection = await _service.WriteAsync(new KnowledgeWriteRequest
            {
                PageId = page.Id,
                BaseHash = page.Hash,
                Operations = new List<KnowledgePatchOperation>
                {
                    new KnowledgePatchOperation
                    {
                        Kind = KnowledgePatchOperation.ReplaceSection,
                        Section = "笔记",
                        Markdown = "覆盖"
                    }
                }
            }, CancellationToken.None);

            Assert.False(userSection.Success);
            Assert.Equal("knowledge_user_section", userSection.ErrorCode);
        }

        [Fact]
        public void DisabledLibraryIsUnavailableButReadable()
        {
            _settings.Enabled = false;

            KnowledgeLibraryInfo info = _service.GetInfo();
            Assert.False(info.Enabled);
            Assert.False(info.Available);

            Assert.Throws<KnowledgeException>(() => _service.List(new KnowledgeQuery()));
        }

        [Fact]
        public void EnsuresBuiltInTemplatesAndLintRuns()
        {
            Assert.True(_service.EnsureTemplates() >= 4);
            Assert.True(_service.EnsureTemplates() == 0);

            // 模板落在根目录 template\，只存放不索引：不参与页面列表与 index.md。
            string templatePath = Path.Combine(_dataDirectory, "knowledge", "template", "weekly-report.md");
            Assert.True(File.Exists(templatePath));

            string indexPath = Path.Combine(_dataDirectory, "knowledge", "wiki", "index.md");
            string index = File.ReadAllText(indexPath);
            Assert.Contains("kn_overview_overview", index);
            Assert.DoesNotContain("kn_template_weekly-report", index);

            KnowledgeLintReport report = _service.Lint("all");
            Assert.NotNull(report);
            Assert.True(File.Exists(Path.Combine(_dataDirectory, "knowledge", ".state", "lint", "latest.json")));
            Assert.Empty(report.Findings);

            KnowledgeStats stats = _service.GetStats();
            Assert.Equal(0, stats.LastLintFindings);
            Assert.False(stats.HasUnresolvedLint);
        }

        [Fact]
        public void RebuildsStaleWikiIndexOnlyWhenItDiffers()
        {
            _service.EnsureTemplates();
            string indexPath = Path.Combine(_dataDirectory, "knowledge", "wiki", "index.md");
            File.WriteAllText(indexPath, "# 知识索引\n\n> 由编译器维护；请勿手工编辑本文件。\n");

            Assert.True(_service.EnsurePageIndex());
            Assert.Contains("kn_overview_overview", File.ReadAllText(indexPath));
            Assert.DoesNotContain("kn_template_weekly-report", File.ReadAllText(indexPath));
            Assert.False(_service.EnsurePageIndex());
        }

        [Fact]
        public void ScansRootEntitiesAndQueriesButNotTemplates()
        {
            _service.EnsureTemplates();
            string root = Path.Combine(_dataDirectory, "knowledge");
            Directory.CreateDirectory(Path.Combine(root, "entities"));
            Directory.CreateDirectory(Path.Combine(root, "queries"));

            var entity = new KnowledgePage
            {
                Id = "kn_entity_acme",
                RawType = "entity",
                Type = KnowledgePageType.Entity,
                Title = "Acme",
                Summary = "一家公司。",
                RawStatus = "stable",
                Status = KnowledgePageStatus.Stable,
                Review = KnowledgeReviewState.Approved,
                Created = DateTimeOffset.Now,
                Updated = DateTimeOffset.Now,
                RelativePath = "entities\\acme.md",
                Body = "## 是什么\n公司。\n## 关键事实\n…\n## 关系\n…\n## 来源\n（来源：raw/2026/12/x.md）"
            };
            entity.Sources.Add("raw/2026/12/x.md");
            File.WriteAllText(Path.Combine(root, "entities", "acme.md"), KnowledgeFrontMatter.Compose(entity));

            var query = new KnowledgePage
            {
                Id = "kn_query_how",
                RawType = "query",
                Type = KnowledgePageType.Query,
                Title = "怎么用",
                Summary = "问答。",
                RawStatus = "stable",
                Status = KnowledgePageStatus.Stable,
                Review = KnowledgeReviewState.Approved,
                Created = DateTimeOffset.Now,
                Updated = DateTimeOffset.Now,
                RelativePath = "queries\\how.md",
                Body = "## 问题\n怎么用？\n## 回答\n……\n## 引用\n…\n## 生成时间\n2026-12-09"
            };
            File.WriteAllText(Path.Combine(root, "queries", "how.md"), KnowledgeFrontMatter.Compose(query));

            // 服务有页面缓存：直接落盘的文件要先重建索引才可读（手改文件后重启应用同理）。
            _service.RebuildIndex();
            IReadOnlyList<KnowledgePageSummary> pages = _service.List(new KnowledgeQuery { Limit = 50 });

            Assert.Contains(pages, p => p.Id == "kn_entity_acme");
            Assert.Contains(pages, p => p.Id == "kn_query_how");
            Assert.DoesNotContain(pages, p => p.Type == KnowledgePageType.Template);
        }

        [Fact]
        public void IgnoredLintFindingsPersistAndClearAttention()
        {
            _service.EnsureTemplates();

            // 把索引换回空壳：概览页产生一条 KL-06 警告。
            string indexPath = Path.Combine(_dataDirectory, "knowledge", "wiki", "index.md");
            File.WriteAllText(indexPath, "# 知识索引\n");

            KnowledgeLintReport report = _service.Lint("all");
            Assert.Equal(1, report.WarningCount);

            KnowledgeStats before = _service.GetStats();
            Assert.True(before.HasUnresolvedLint);
            Assert.Equal(1, before.UnresolvedLintFindings);
            Assert.Equal(0, before.IgnoredLintFindings);

            for (int i = 0; i < report.Findings.Count; i++)
            {
                _service.IgnoreLintFinding(report.Findings[i]);
            }

            KnowledgeStats after = _service.GetStats();
            Assert.False(after.HasUnresolvedLint);
            Assert.Equal(0, after.UnresolvedLintFindings);
            Assert.Equal(1, after.IgnoredLintFindings);

            // 重启（新建服务实例）后忽略项仍然生效。
            var restarted = new KnowledgeService(new KnowledgeServiceOptions
            {
                DataDirectory = _dataDirectory,
                BackupsDirectory = Path.Combine(_dataDirectory, "backups"),
                Settings = () => _settings,
                ModelClient = new FakeModelClient(),
                Log = null
            });

            Assert.Single(restarted.GetIgnoredLintKeys());
            Assert.False(restarted.GetStats().HasUnresolvedLint);
            Assert.Empty(restarted.Lint("all").Findings);
        }

        [Fact]
        public void InfoOnlyFindingsDoNotRaiseAttention()
        {
            _service.EnsureTemplates();

            string rawDirectory = Path.Combine(_dataDirectory, "knowledge", "raw");
            Directory.CreateDirectory(rawDirectory);
            File.WriteAllText(Path.Combine(rawDirectory, "todo.md"), "# 还没编译的来源\n");

            KnowledgeLintReport report = _service.Lint("all");
            Assert.Equal(1, report.InfoCount);
            Assert.Equal(0, report.WarningCount);
            Assert.Equal(0, report.ErrorCount);

            KnowledgeStats stats = _service.GetStats();
            Assert.Equal(1, stats.LastLintFindings);
            Assert.Equal(0, stats.UnresolvedLintFindings);
            Assert.False(stats.HasUnresolvedLint);
        }

        private sealed class FakeModelClient : IKnowledgeModelClient
        {
            public Task<KnowledgeModelResponse> CompleteAsync(
                string systemPrompt,
                string userPrompt,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(new KnowledgeModelResponse
                {
                    Success = true,
                    Text = "{\"summary\":\"注意力机制简介\",\"entities\":[{\"name\":\"Transformer\",\"type\":\"entity\",\"summary\":\"序列建模架构\",\"facts\":[\"基于自注意力\"]}],\"claims\":[\"注意力可并行\"],\"questions\":[]}",
                    TokensIn = 100,
                    TokensOut = 50
                });
            }
        }
    }
}
