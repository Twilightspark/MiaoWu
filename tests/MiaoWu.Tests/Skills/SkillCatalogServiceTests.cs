using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Conversations;
using MiaoWu.Core.Skills;
using MiaoWu.Infrastructure.Skills;
using MiaoWu.Infrastructure.Tools;
using Xunit;

namespace MiaoWu.Tests.Skills
{
    /// <summary>技能目录：扫描 / 优先级 / 启用名单 / 导入 / 旧式根层文件 / UTF-8。</summary>
    public sealed class SkillCatalogServiceTests : IDisposable
    {
        private readonly string _root;
        private readonly string _workspace;
        private readonly string _userSkills;
        private readonly SkillCatalogService _catalog;

        public SkillCatalogServiceTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "miaowu-skills-" + Guid.NewGuid().ToString("N"));
            _workspace = Path.Combine(_root, "workspace");
            _userSkills = Path.Combine(_root, "user-skills");
            Directory.CreateDirectory(_workspace);
            Directory.CreateDirectory(_userSkills);
            _catalog = new SkillCatalogService(_userSkills);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, true);
            }
            catch (IOException)
            {
            }
        }

        [Fact]
        public void LoadsWorkspaceAndUserSkillsAndLetsWorkspaceWin()
        {
            WriteSkill(Path.Combine(AgentWorkspaceLayout.GetSkillsDirectory(_workspace), "pdf-tools"), "pdf-tools", "读取 PDF。");
            WriteSkill(Path.Combine(_userSkills, "pdf-tools"), "pdf-tools", "用户级 PDF。");
            WriteSkill(Path.Combine(_userSkills, "release-notes"), "release-notes", "生成发布说明。");

            SkillCatalog catalog = _catalog.Load(_workspace);

            Assert.Equal(2, catalog.Skills.Count);
            SkillDescriptor pdf = catalog.Skills.Single(skill => skill.Name == "pdf-tools");
            Assert.Equal(SkillSource.Workspace, pdf.Source);
            Assert.Contains(catalog.Diagnostics, d => d.Code == "skill.duplicate");
        }

        [Fact]
        public void InvalidSkillStaysVisibleWithDiagnostic()
        {
            string folder = Path.Combine(AgentWorkspaceLayout.GetSkillsDirectory(_workspace), "broken-skill");
            Directory.CreateDirectory(folder);
            File.WriteAllText(
                Path.Combine(folder, "SKILL.md"),
                "---\nname: broken-skill\n---\n",
                new UTF8Encoding(false));

            SkillCatalog catalog = _catalog.Load(_workspace);

            SkillDescriptor broken = Assert.Single(catalog.Skills);
            Assert.False(broken.IsValid);
            Assert.Contains("description", broken.InvalidReason);
            Assert.Contains(catalog.Diagnostics, d => d.Level == SkillDiagnosticLevel.Error);
        }

        [Fact]
        public void SetEnabledWritesWorkspaceStateAndRoundTrips()
        {
            WriteSkill(Path.Combine(AgentWorkspaceLayout.GetSkillsDirectory(_workspace), "pdf-tools"), "pdf-tools", "读取 PDF。");

            Assert.True(_catalog.SetEnabled(_workspace, "pdf-tools", false));
            string statePath = Path.Combine(AgentWorkspaceLayout.GetAgentDirectory(_workspace), "skills.json");
            Assert.True(File.Exists(statePath));
            Assert.Contains("pdf-tools", File.ReadAllText(statePath));

            SkillDescriptor disabled = _catalog.Load(_workspace).Skills.Single();
            Assert.False(disabled.IsEnabled);

            Assert.True(_catalog.SetEnabled(_workspace, "pdf-tools", true));
            Assert.True(_catalog.Load(_workspace).Skills.Single().IsEnabled);
        }

        [Fact]
        public async Task SkillToolHidesDisabledSkills()
        {
            WriteSkill(Path.Combine(AgentWorkspaceLayout.GetSkillsDirectory(_workspace), "pdf-tools"), "pdf-tools", "读取 PDF。");
            WriteSkill(Path.Combine(AgentWorkspaceLayout.GetSkillsDirectory(_workspace), "release-notes"), "release-notes", "生成发布说明。");
            Assert.True(_catalog.SetEnabled(_workspace, "pdf-tools", false));

            var tool = new SkillTool(_userSkills);
            ToolResult result = await tool.ExecuteAsync(
                new ToolCall { Id = "c1", Name = "skill", ArgumentsJson = "{}" },
                new ToolContext { WorkspaceRoot = _workspace },
                CancellationToken.None);

            Assert.Equal(ToolResultStatus.Succeeded, result.Status);
            Assert.DoesNotContain("pdf-tools", result.Content);
            Assert.Contains("release-notes", result.Content);
        }

        [Fact]
        public void ImportCopiesFolderAndRejectsDuplicate()
        {
            string source = Path.Combine(_root, "import-source", "pdf-tools");
            WriteSkill(source, "pdf-tools", "读取 PDF。");
            File.WriteAllText(Path.Combine(source, "format.md"), "格式说明\n");

            SkillImportResult result = _catalog.Import(_workspace, source);

            Assert.Equal(SkillImportStatus.Imported, result.Status);
            string target = Path.Combine(AgentWorkspaceLayout.GetSkillsDirectory(_workspace), "pdf-tools");
            Assert.True(File.Exists(Path.Combine(target, "SKILL.md")));
            Assert.True(File.Exists(Path.Combine(target, "format.md")));

            SkillImportResult duplicate = _catalog.Import(_workspace, source);
            Assert.Equal(SkillImportStatus.Conflict, duplicate.Status);
        }

        [Fact]
        public void LegacyRootMarkdownIsAccepted()
        {
            string directory = AgentWorkspaceLayout.GetSkillsDirectory(_workspace);
            Directory.CreateDirectory(directory);
            File.WriteAllText(
                Path.Combine(directory, "old-skill.md"),
                "# 旧式技能\n\n兼容根层 Markdown。\n");

            SkillDescriptor skill = Assert.Single(_catalog.Load(_workspace).Skills);

            Assert.True(skill.IsLegacy);
            Assert.Equal("old-skill", skill.Name);
            Assert.True(skill.IsValid);
        }

        [Fact]
        public void NonUtf8BodyIsInvalidAndReadBodyThrows()
        {
            string folder = Path.Combine(AgentWorkspaceLayout.GetSkillsDirectory(_workspace), "gbk-skill");
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(
                Path.Combine(folder, "SKILL.md"),
                new byte[] { 0xB2, 0xE2, 0xCA, 0xD4 });

            SkillDescriptor skill = Assert.Single(_catalog.Load(_workspace).Skills);

            Assert.False(skill.IsValid);
            Assert.Contains("UTF-8", skill.InvalidReason);
            Assert.Throws<InvalidDataException>(() => _catalog.ReadBody(skill));
        }

        [Fact]
        public void ImportRequiresSkillFileAndWorkspace()
        {
            Assert.Equal(
                SkillImportStatus.NoWorkspace,
                _catalog.Import(null, _userSkills).Status);

            string plain = Path.Combine(_root, "plain");
            Directory.CreateDirectory(plain);
            Assert.Equal(
                SkillImportStatus.InvalidSource,
                _catalog.Import(_workspace, plain).Status);
        }

        [Fact]
        public void PoolListsOnlyPoolSkillsAndMarksUserActivation()
        {
            string pool = Path.Combine(_root, "skill-pool");
            WriteSkill(Path.Combine(pool, "pdf-tools"), "pdf-tools", "读取 PDF。");
            WriteSkill(Path.Combine(pool, "release-notes"), "release-notes", "生成发布说明。");
            WriteSkill(Path.Combine(_userSkills, "release-notes"), "release-notes", "生成发布说明。");
            WriteSkill(
                Path.Combine(AgentWorkspaceLayout.GetSkillsDirectory(_workspace), "only-workspace"),
                "only-workspace",
                "工作区技能。");

            var catalog = new SkillCatalogService(_userSkills, pool);
            SkillCatalog scanned = catalog.LoadPool();

            Assert.Equal(2, scanned.Skills.Count);
            Assert.DoesNotContain(scanned.Skills, skill => skill.Name == "only-workspace");
            Assert.True(scanned.Skills.Single(skill => skill.Name == "release-notes").IsUserActivated);
            Assert.False(scanned.Skills.Single(skill => skill.Name == "pdf-tools").IsUserActivated);
            Assert.All(scanned.Skills, skill => Assert.Equal(SkillSource.Pool, skill.Source));
        }

        [Fact]
        public void ActivateCopiesIntoUserDirectoryAndDeactivateRemovesCopy()
        {
            string pool = Path.Combine(_root, "skill-pool");
            WriteSkill(Path.Combine(pool, "pdf-tools"), "pdf-tools", "读取 PDF。");
            File.WriteAllText(Path.Combine(pool, "pdf-tools", "format.md"), "格式说明\n");
            var catalog = new SkillCatalogService(_userSkills, pool);
            SkillDescriptor skill = catalog.LoadPool().Skills.Single();

            Assert.False(catalog.IsActivated(skill, _userSkills));

            SkillActivationResult activated = catalog.Activate(skill, _userSkills);
            Assert.Equal(SkillActivationStatus.Activated, activated.Status);
            string target = Path.Combine(_userSkills, "pdf-tools");
            Assert.True(File.Exists(Path.Combine(target, "SKILL.md")));
            Assert.True(File.Exists(Path.Combine(target, "format.md")));
            Assert.True(catalog.IsActivated(skill, _userSkills));
            Assert.Equal(SkillActivationStatus.AlreadyActive, catalog.Activate(skill, _userSkills).Status);

            SkillActivationResult deactivated = catalog.Deactivate(skill, _userSkills);
            Assert.Equal(SkillActivationStatus.Deactivated, deactivated.Status);
            Assert.False(Directory.Exists(target));
            Assert.True(File.Exists(Path.Combine(pool, "pdf-tools", "SKILL.md")));
        }

        [Fact]
        public void DeleteFromPoolRemovesMasterAndActivatedCopies()
        {
            string pool = Path.Combine(_root, "skill-pool");
            string poolSkill = Path.Combine(pool, "pdf-tools");
            string workspaceSkills = AgentWorkspaceLayout.GetSkillsDirectory(_workspace);
            WriteSkill(poolSkill, "pdf-tools", "读取 PDF。");
            var catalog = new SkillCatalogService(_userSkills, pool);
            SkillDescriptor skill = catalog.LoadPool().Skills.Single();

            Assert.Equal(SkillActivationStatus.Activated, catalog.Activate(skill, _userSkills).Status);
            Assert.Equal(SkillActivationStatus.Activated, catalog.Activate(skill, workspaceSkills).Status);

            SkillDeleteResult result = catalog.DeleteFromPool(
                skill,
                new[] { _userSkills, workspaceSkills });

            Assert.Equal(SkillDeleteStatus.Deleted, result.Status);
            Assert.Equal(2, result.RemovedCopies);
            Assert.False(Directory.Exists(poolSkill));
            Assert.False(Directory.Exists(Path.Combine(_userSkills, "pdf-tools")));
            Assert.False(Directory.Exists(Path.Combine(workspaceSkills, "pdf-tools")));
            Assert.Empty(catalog.LoadPool().Skills);
        }

        [Fact]
        public void DeleteFromPoolRejectsPresetSkill()
        {
            string pool = Path.Combine(_root, "skill-pool");
            string presetSkill = Path.Combine(pool, "office-wps");
            WriteSkill(presetSkill, "office-wps", "WPS 桥。");
            File.WriteAllText(Path.Combine(presetSkill, "preset.json"), "{}");
            var catalog = new SkillCatalogService(_userSkills, pool);
            SkillDescriptor skill = catalog.LoadPool().Skills.Single();
            Assert.True(skill.IsPreset);

            SkillDeleteResult result = catalog.DeleteFromPool(skill, new[] { _userSkills });

            Assert.Equal(SkillDeleteStatus.PresetSkill, result.Status);
            Assert.Contains("预设", result.Message);
            Assert.True(Directory.Exists(presetSkill));
        }

        [Fact]
        public void ImportToPoolStoresSkillWithoutWorkspace()
        {
            string pool = Path.Combine(_root, "skill-pool");
            string source = Path.Combine(_root, "import-source", "pdf-tools");
            WriteSkill(source, "pdf-tools", "读取 PDF。");
            var catalog = new SkillCatalogService(_userSkills, pool);

            SkillImportResult result = catalog.ImportToPool(source);

            Assert.Equal(SkillImportStatus.Imported, result.Status);
            Assert.True(File.Exists(Path.Combine(pool, "pdf-tools", "SKILL.md")));
            Assert.Single(catalog.LoadPool().Skills);
        }

        [Fact]
        public void ImportArchiveToPoolUnwrapsSingleFolderZip()
        {
            string pool = Path.Combine(_root, "skill-pool");
            string zip = CreateZip(
                Path.Combine(_root, "import.zip"),
                "pdf-tools/SKILL.md", SkillText("pdf-tools", "读取 PDF。"),
                "pdf-tools/references/formats.md", "格式说明\n");
            var catalog = new SkillCatalogService(_userSkills, pool);

            SkillImportResult result = catalog.ImportArchiveToPool(zip);

            Assert.Equal(SkillImportStatus.Imported, result.Status);
            Assert.Equal("pdf-tools", result.Name);
            Assert.True(File.Exists(Path.Combine(pool, "pdf-tools", "SKILL.md")));
            Assert.True(File.Exists(Path.Combine(pool, "pdf-tools", "references", "formats.md")));
            Assert.Single(catalog.LoadPool().Skills);
        }

        [Fact]
        public void ImportArchiveToPoolAcceptsSkillAtArchiveRoot()
        {
            string pool = Path.Combine(_root, "skill-pool");
            string zip = CreateZip(
                Path.Combine(_root, "root-skill.zip"),
                "SKILL.md", SkillText("release-notes", "生成发布说明。"),
                "notes.md", "补充说明\n");
            var catalog = new SkillCatalogService(_userSkills, pool);

            SkillImportResult result = catalog.ImportArchiveToPool(zip);

            Assert.Equal(SkillImportStatus.Imported, result.Status);
            Assert.True(File.Exists(Path.Combine(pool, "release-notes", "notes.md")));
        }

        [Fact]
        public void ImportArchiveToPoolReportsMissingSkillFileAndMultipleSkills()
        {
            string pool = Path.Combine(_root, "skill-pool");
            var catalog = new SkillCatalogService(_userSkills, pool);

            SkillImportResult missing = catalog.ImportArchiveToPool(CreateZip(
                Path.Combine(_root, "plain.zip"),
                "readme.txt", "没有技能\n"));
            Assert.Equal(SkillImportStatus.InvalidSource, missing.Status);
            Assert.Contains("SKILL.md", missing.Message);

            SkillImportResult multiple = catalog.ImportArchiveToPool(CreateZip(
                Path.Combine(_root, "two-skills.zip"),
                "one/SKILL.md", SkillText("one", "第一个。"),
                "two/SKILL.md", SkillText("two", "第二个。")));
            Assert.Equal(SkillImportStatus.InvalidSource, multiple.Status);
            Assert.Contains("多个", multiple.Message);
        }

        [Fact]
        public void ImportArchiveToPoolRejectsTraversalEntry()
        {
            string pool = Path.Combine(_root, "skill-pool");
            string zip = CreateZip(
                Path.Combine(_root, "evil.zip"),
                "SKILL.md", SkillText("evil-skill", "越界。"),
                "../escaped.txt", "越界\n");
            var catalog = new SkillCatalogService(_userSkills, pool);

            SkillImportResult result = catalog.ImportArchiveToPool(zip);

            Assert.Equal(SkillImportStatus.Failed, result.Status);
            Assert.False(File.Exists(Path.Combine(_root, "escaped.txt")));
            Assert.False(Directory.Exists(Path.Combine(pool, "evil-skill")));
        }

        [Fact]
        public void SeederCopiesUserSkillsIntoPoolOnce()
        {
            string pool = Path.Combine(_root, "skill-pool");
            WriteSkill(Path.Combine(_userSkills, "release-notes"), "release-notes", "生成发布说明。");
            var seeder = new SkillPoolSeeder(_userSkills, pool);

            Assert.Equal(1, seeder.Seed());
            Assert.True(File.Exists(Path.Combine(pool, "release-notes", "SKILL.md")));
            Assert.Equal(0, seeder.Seed());
        }

        [Fact]
        public void ActivateExclusiveMovesTheCopyBetweenUserAndWorkspaceLevels()
        {
            string pool = Path.Combine(_root, "skill-pool");
            WriteSkill(Path.Combine(pool, "pdf-tools"), "pdf-tools", "读取 PDF。");
            var catalog = new SkillCatalogService(_userSkills, pool);
            SkillDescriptor skill = catalog.LoadPool().Skills.Single();

            string workspaceA = Path.Combine(_root, "workspace-a");
            string workspaceB = Path.Combine(_root, "workspace-b");
            Directory.CreateDirectory(workspaceA);
            Directory.CreateDirectory(workspaceB);
            string skillsA = AgentWorkspaceLayout.GetSkillsDirectory(workspaceA);
            string skillsB = AgentWorkspaceLayout.GetSkillsDirectory(workspaceB);

            Assert.Equal(SkillActivationStatus.Activated, catalog.Activate(skill, skillsA).Status);
            Assert.Equal(SkillActivationStatus.Activated, catalog.Activate(skill, skillsB).Status);

            SkillActivationResult toUser = catalog.ActivateExclusive(
                skill,
                _userSkills,
                new[] { skillsA, skillsB });

            Assert.Equal(SkillActivationStatus.Activated, toUser.Status);
            Assert.Equal(2, toUser.ExclusiveCopiesRemoved);
            Assert.True(catalog.IsActivated(skill, _userSkills));
            Assert.False(catalog.IsActivated(skill, skillsA));
            Assert.False(catalog.IsActivated(skill, skillsB));

            SkillActivationResult toWorkspace = catalog.ActivateExclusive(
                skill,
                skillsA,
                new[] { _userSkills });

            Assert.Equal(SkillActivationStatus.Activated, toWorkspace.Status);
            Assert.Equal(1, toWorkspace.ExclusiveCopiesRemoved);
            Assert.True(catalog.IsActivated(skill, skillsA));
            Assert.False(catalog.IsActivated(skill, _userSkills));
            Assert.False(catalog.IsActivated(skill, skillsB));
            Assert.True(File.Exists(Path.Combine(pool, "pdf-tools", "SKILL.md")));
        }

        [Fact]
        public void ActivateExclusiveCleansOtherLevelEvenWhenTargetWasAlreadyActive()
        {
            string pool = Path.Combine(_root, "skill-pool");
            WriteSkill(Path.Combine(pool, "pdf-tools"), "pdf-tools", "读取 PDF。");
            var catalog = new SkillCatalogService(_userSkills, pool);
            SkillDescriptor skill = catalog.LoadPool().Skills.Single();

            string workspaceRoot = Path.Combine(_root, "workspace-a");
            Directory.CreateDirectory(workspaceRoot);
            string skills = AgentWorkspaceLayout.GetSkillsDirectory(workspaceRoot);

            catalog.Activate(skill, _userSkills);
            catalog.Activate(skill, skills);

            SkillActivationResult result = catalog.ActivateExclusive(
                skill,
                _userSkills,
                new[] { skills });

            Assert.Equal(SkillActivationStatus.AlreadyActive, result.Status);
            Assert.Equal(1, result.ExclusiveCopiesRemoved);
            Assert.True(catalog.IsActivated(skill, _userSkills));
            Assert.False(catalog.IsActivated(skill, skills));
        }

        private static void WriteSkill(string directory, string name, string description)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(
                Path.Combine(directory, "SKILL.md"),
                SkillText(name, description),
                new UTF8Encoding(false));
        }

        private static string SkillText(string name, string description)
        {
            var builder = new StringBuilder();
            builder.AppendLine("---");
            builder.AppendLine("name: " + name);
            builder.AppendLine("description: " + description);
            builder.AppendLine("---");
            builder.AppendLine();
            builder.AppendLine("# " + name);
            builder.AppendLine();
            builder.AppendLine("## 步骤");
            builder.AppendLine();
            builder.AppendLine("1. 做点什么。");
            return builder.ToString();
        }

        /// <summary>按「路径, 正文, 路径, 正文…」写一个 ZIP，测试解压导入用。</summary>
        private static string CreateZip(string path, params string[] entries)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                for (int i = 0; i + 1 < entries.Length; i += 2)
                {
                    ZipArchiveEntry entry = archive.CreateEntry(entries[i]);
                    using (var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
                    {
                        writer.Write(entries[i + 1]);
                    }
                }
            }

            return path;
        }
    }
}
