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

            KnowledgeLintReport report = _service.Lint("all");
            Assert.NotNull(report);
            Assert.True(File.Exists(Path.Combine(_dataDirectory, "knowledge", ".state", "lint", "latest.json")));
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
