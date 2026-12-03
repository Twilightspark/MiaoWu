using System;
using System.IO;
using System.Text;
using System.Threading;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Infrastructure.Skills;
using MiaoWu.Infrastructure.Tools;
using Xunit;

namespace MiaoWu.Tests.Knowledge
{
    public sealed class SkillReferenceTests : IDisposable
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private readonly string _root;

        public SkillReferenceTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "miaowu-skills-" + Guid.NewGuid().ToString("N"));
            string skill = Path.Combine(_root, "miaowu");
            Directory.CreateDirectory(Path.Combine(skill, "references"));
            File.WriteAllText(
                Path.Combine(skill, "SKILL.md"),
                "---\nname: miaowu\ndescription: 手册\n---\n\n# 手册\n",
                Utf8NoBom);
            File.WriteAllText(
                Path.Combine(skill, "references", "tools.md"),
                "# 工具契约\nknowledge_search 参数……\n",
                Utf8NoBom);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, true);
                }
            }
            catch (Exception)
            {
            }
        }

        private ToolResult Run(string argumentsJson)
        {
            var tool = new SkillTool(_root);
            return tool.ExecuteAsync(
                new ToolCall { Name = ToolNames.Skill, ArgumentsJson = argumentsJson },
                new ToolContext { WorkspaceRoot = _root },
                CancellationToken.None).GetAwaiter().GetResult();
        }

        [Fact]
        public void ReadsReferenceFileInsideSkillDirectory()
        {
            ToolResult result = Run("{\"name\":\"miaowu\",\"file\":\"references/tools.md\"}");

            Assert.Equal(ToolResultStatus.Succeeded, result.Status);
            Assert.Contains("# 工具契约", result.Content);
        }

        [Fact]
        public void RejectsTraversalAndMissingReference()
        {
            ToolResult traversal = Run("{\"name\":\"miaowu\",\"file\":\"../other/SKILL.md\"}");
            Assert.Equal("skill_file_invalid", traversal.ErrorCode);

            ToolResult missing = Run("{\"name\":\"miaowu\",\"file\":\"references/none.md\"}");
            Assert.Equal(ToolResultStatus.Failed, missing.Status);
            Assert.Equal("skill_file_not_found", missing.ErrorCode);
        }

        [Fact]
        public void PresetPackageContainsMiaowuSkillAndAllResources()
        {
            PresetSkillPackage miaowu = null;
            foreach (PresetSkillPackage package in PresetSkills.All)
            {
                if (string.Equals(package.Id, "miaowu", StringComparison.Ordinal))
                {
                    miaowu = package;
                }
            }

            Assert.NotNull(miaowu);
            Assert.Equal(7, miaowu.Files.Count);

            var assembly = typeof(PresetSkillInstaller).Assembly;
            foreach (PresetSkillFile file in miaowu.Files)
            {
                using (Stream stream = assembly.GetManifestResourceStream(file.ResourceName))
                {
                    Assert.True(stream != null, file.ResourceName);
                }
            }
        }
    }
}
