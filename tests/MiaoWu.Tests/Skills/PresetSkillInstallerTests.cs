using System;
using System.IO;
using System.Linq;
using System.Text;
using MiaoWu.Core.Skills;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Skills;
using Xunit;

namespace MiaoWu.Tests.Skills
{
    /// <summary>
    /// 程序预设技能：资源是否真的嵌进程序集、释放 / 幂等 / 删除后补回 / 同名用户技能不覆盖 / 认领旧导入。
    /// 用真实资源跑，构建时漏掉文件会在这里直接失败。
    /// </summary>
    public sealed class PresetSkillInstallerTests : IDisposable
    {
        private const string PresetId = "office-wps";

        private readonly string _root;
        private readonly string _workspace;
        private readonly string _userSkills;

        public PresetSkillInstallerTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "miaowu-presets-" + Guid.NewGuid().ToString("N"));
            _workspace = Path.Combine(_root, "workspace");
            _userSkills = Path.Combine(_root, "user-skills");
            Directory.CreateDirectory(_workspace);
            Directory.CreateDirectory(_userSkills);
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
        public void EveryPresetFileIsEmbedded()
        {
            var assembly = typeof(PresetSkillInstaller).Assembly;
            foreach (PresetSkillPackage package in PresetSkills.All)
            {
                Assert.NotEmpty(package.Files);
                foreach (PresetSkillFile file in package.Files)
                {
                    using (Stream stream = assembly.GetManifestResourceStream(file.ResourceName))
                    {
                        Assert.True(stream != null, "缺少资源：" + file.ResourceName);
                        Assert.True(stream.Length > 0, "资源为空：" + file.ResourceName);
                    }
                }
            }
        }

        [Fact]
        public void InstallDropsSkillIntoUserDirectory()
        {
            PresetSkillInstallReport report = new PresetSkillInstaller(_userSkills).Install();

            PresetSkillEntry entry = report.Entries.Single(item => item.Id == PresetId);
            Assert.Equal(PresetSkillAction.Installed, entry.Action);
            Assert.True(report.Changed);

            string target = Path.Combine(_userSkills, PresetId);
            Assert.True(File.Exists(Path.Combine(target, "SKILL.md")));
            Assert.True(File.Exists(Path.Combine(target, SkillDescriptor.PresetMarkerFileName)));
            Assert.True(File.Exists(Path.Combine(target, "examples", "word-table.json")));

            var exe = new FileInfo(Path.Combine(target, "bin", "wps_bridge.exe"));
            Assert.True(exe.Exists);
            Assert.True(exe.Length > 50 * 1024, "WPS 桥 exe 太小：" + exe.Length);
        }

        [Fact]
        public void SecondInstallKeepsUserEdits()
        {
            var installer = new PresetSkillInstaller(_userSkills);
            installer.Install();

            string body = Path.Combine(_userSkills, PresetId, "SKILL.md");
            File.AppendAllText(body, "\n\n<!-- 用户补充 -->\n", new UTF8Encoding(false));

            PresetSkillEntry entry = installer.Install().Entries.Single(item => item.Id == PresetId);

            Assert.Equal(PresetSkillAction.Skipped, entry.Action);
            Assert.Contains("用户补充", File.ReadAllText(body));
        }

        [Fact]
        public void DeletingTheSkillFolderIsRestoredOnNextStart()
        {
            var installer = new PresetSkillInstaller(_userSkills);
            installer.Install();
            Directory.Delete(Path.Combine(_userSkills, PresetId), true);

            PresetSkillEntry entry = installer.Install().Entries.Single(item => item.Id == PresetId);

            Assert.Equal(PresetSkillAction.Installed, entry.Action);
            Assert.True(File.Exists(Path.Combine(_userSkills, PresetId, "SKILL.md")));
        }

        [Fact]
        public void InstallExistingDoesNotBringBackDeactivatedPreset()
        {
            var installer = new PresetSkillInstaller(_userSkills);
            installer.Install();
            Directory.Delete(Path.Combine(_userSkills, PresetId), true);

            PresetSkillEntry entry = installer.InstallExisting().Entries.Single(item => item.Id == PresetId);

            Assert.Equal(PresetSkillAction.NotInstalled, entry.Action);
            Assert.False(Directory.Exists(Path.Combine(_userSkills, PresetId)));
        }

        [Fact]
        public void InstallExistingStillUpdatesTheActiveCopy()
        {
            var installer = new PresetSkillInstaller(_userSkills);
            installer.Install();
            string target = Path.Combine(_userSkills, PresetId);
            File.WriteAllText(
                Path.Combine(target, SkillDescriptor.PresetMarkerFileName),
                "{\"id\":\"office-wps\",\"version\":\"1.0.0\",\"hash\":\"旧内容\",\"managed\":true}\n",
                new UTF8Encoding(false));

            PresetSkillEntry entry = installer.InstallExisting().Entries.Single(item => item.Id == PresetId);

            Assert.Equal(PresetSkillAction.Updated, entry.Action);
            Assert.True(File.Exists(Path.Combine(target, "bin", "wps_bridge.exe")));
        }

        [Fact]
        public void ForeignSkillWithSameNameIsLeftAlone()
        {
            string target = Path.Combine(_userSkills, PresetId);
            Directory.CreateDirectory(target);
            File.WriteAllText(
                Path.Combine(target, "SKILL.md"),
                "---\nname: office-wps\ndescription: 我自己的版本。\n---\n",
                new UTF8Encoding(false));

            PresetSkillEntry entry = new PresetSkillInstaller(_userSkills).Install()
                .Entries.Single(item => item.Id == PresetId);

            Assert.Equal(PresetSkillAction.Conflict, entry.Action);
            Assert.Contains("我自己的版本", File.ReadAllText(Path.Combine(target, "SKILL.md")));
            Assert.False(File.Exists(Path.Combine(target, SkillDescriptor.PresetMarkerFileName)));
            Assert.False(Directory.Exists(Path.Combine(target, "bin")));
        }

        [Fact]
        public void IdenticalImportIsAdoptedAndCompleted()
        {
            string target = Path.Combine(_userSkills, PresetId);
            Directory.CreateDirectory(target);
            byte[] body = ReadResource("MiaoWu.Presets.office-wps.SKILL.md");
            File.WriteAllBytes(Path.Combine(target, "SKILL.md"), body);

            PresetSkillEntry entry = new PresetSkillInstaller(_userSkills).Install()
                .Entries.Single(item => item.Id == PresetId);

            Assert.Equal(PresetSkillAction.Adopted, entry.Action);
            Assert.True(File.Exists(Path.Combine(target, SkillDescriptor.PresetMarkerFileName)));
            Assert.True(File.Exists(Path.Combine(target, "bin", "wps_bridge.exe")));
        }

        [Fact]
        public void RenamedExecutableIsDeletedWhenThePresetUpdates()
        {
            // 模拟 1.0.0 释放过的目录：旧标记 + 旧名字的 exe。
            string target = Path.Combine(_userSkills, PresetId);
            Directory.CreateDirectory(Path.Combine(target, "bin"));
            File.WriteAllText(
                Path.Combine(target, "SKILL.md"),
                "---\nname: office-wps\ndescription: 旧版正文。\n---\n",
                new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(target, "bin", "miaowu_office.exe"), new byte[] { 1, 2, 3 });
            File.WriteAllText(
                Path.Combine(target, SkillDescriptor.PresetMarkerFileName),
                "{\"id\":\"office-wps\",\"version\":\"1.0.0\",\"hash\":\"旧内容\",\"managed\":true}\n",
                new UTF8Encoding(false));

            PresetSkillEntry entry = new PresetSkillInstaller(_userSkills).Install()
                .Entries.Single(item => item.Id == PresetId);

            Assert.Equal(PresetSkillAction.Updated, entry.Action);
            Assert.False(File.Exists(Path.Combine(target, "bin", "miaowu_office.exe")));
            Assert.True(File.Exists(Path.Combine(target, "bin", "wps_bridge.exe")));
        }

        [Fact]
        public void UserFilesInPresetFolderSurviveTheUpdate()
        {
            var installer = new PresetSkillInstaller(_userSkills);
            installer.Install();
            string target = Path.Combine(_userSkills, PresetId);
            string pdfium = Path.Combine(target, "bin", "pdfium.dll");
            File.WriteAllBytes(pdfium, new byte[] { 1 });
            File.WriteAllText(
                Path.Combine(target, SkillDescriptor.PresetMarkerFileName),
                "{\"id\":\"office-wps\",\"version\":\"1.0.0\",\"hash\":\"旧内容\",\"managed\":true}\n",
                new UTF8Encoding(false));

            PresetSkillEntry entry = installer.Install().Entries.Single(item => item.Id == PresetId);

            Assert.Equal(PresetSkillAction.Updated, entry.Action);
            Assert.True(File.Exists(pdfium), "只该删清单里写死的旧文件，用户自己放进去的要留着");
        }

        [Fact]
        public void CatalogLabelsSeededSkillAsPreset()
        {
            new PresetSkillInstaller(_userSkills).Install();
            string plain = Path.Combine(_userSkills, "release-notes");
            Directory.CreateDirectory(plain);
            File.WriteAllText(
                Path.Combine(plain, "SKILL.md"),
                "---\nname: release-notes\ndescription: 生成发布说明。\n---\n",
                new UTF8Encoding(false));

            SkillCatalog catalog = new SkillCatalogService(_userSkills).Load(_workspace);

            SkillDescriptor preset = catalog.Skills.Single(skill => skill.Name == PresetId);
            Assert.True(preset.IsPreset);
            Assert.True(preset.IsValid);
            Assert.Equal(SkillSource.User, preset.Source);
            Assert.False(catalog.Skills.Single(skill => skill.Name == "release-notes").IsPreset);
        }

        [Fact]
        public void DefaultClosedPresetIsMarkedAsNotDefaultActive()
        {
            PresetSkillPackage package = PresetSkills.All.Single(item => item.Id == "doc-coauthor");
            Assert.False(package.DefaultActive);

            PresetSkillEntry entry = new PresetSkillInstaller(_userSkills).InstallOne(package);
            Assert.Equal(PresetSkillAction.Installed, entry.Action);

            string marker = File.ReadAllText(
                Path.Combine(_userSkills, "doc-coauthor", SkillDescriptor.PresetMarkerFileName),
                new UTF8Encoding(false));
            JsonValue root = JsonParser.Parse(marker);
            Assert.False(root.Get("defaultActive").AsBoolean(true));
        }

        [Fact]
        public void DefaultActiveInstallLeavesClosedPresetsInPoolOnly()
        {
            PresetSkillInstallReport report = new PresetSkillInstaller(_userSkills).InstallDefaultActive(true);

            Assert.True(Directory.Exists(Path.Combine(_userSkills, "office-wps")));
            Assert.True(Directory.Exists(Path.Combine(_userSkills, "miaowu")));
            // 电脑操作不在能力市场展示，也不随默认激活释放；只能从设置页启用。
            Assert.False(Directory.Exists(Path.Combine(_userSkills, "computer-use")));
            Assert.False(Directory.Exists(Path.Combine(_userSkills, "doc-coauthor")));
            Assert.False(Directory.Exists(Path.Combine(_userSkills, "theme-factory")));
            Assert.DoesNotContain(report.Entries, item => item.Id == "doc-coauthor");
            Assert.DoesNotContain(report.Entries, item => item.Id == "computer-use");
        }

        [Fact]
        public void ComputerUsePresetIsHiddenFromMarketAndOnlyReleasedOnDemand()
        {
            PresetSkillPackage package = PresetSkills.All.Single(item => item.Id == "computer-use");
            Assert.False(package.DefaultActive);
            Assert.False(package.MarketVisible);
            Assert.True(PresetSkills.IsHiddenFromMarket("computer-use"));

            var installer = new PresetSkillInstaller(_userSkills);
            PresetSkillEntry skipped = installer.InstallOne(package, false);
            Assert.Equal(PresetSkillAction.NotInstalled, skipped.Action);
            Assert.False(Directory.Exists(Path.Combine(_userSkills, "computer-use")));

            // 设置页打开：释放到用户级；关闭：只撤销应用释放的那一份。
            Assert.Equal(
                PresetSkillAction.Installed,
                installer.InstallOne(package, true).Action);
            Assert.True(Directory.Exists(Path.Combine(_userSkills, "computer-use")));
            Assert.True(installer.RemoveManaged(package));
            Assert.False(Directory.Exists(Path.Combine(_userSkills, "computer-use")));
            Assert.Equal(
                PresetSkillAction.NotInstalled,
                installer
                    .InstallOne(PresetSkills.All.Single(item => item.Id == "office-wps"), false)
                    .Action);
            Assert.False(Directory.Exists(Path.Combine(_userSkills, "office-wps")));
        }

        [Fact]
        public void RemoveManagedLeavesUserOwnedComputerUseSkillAlone()
        {
            PresetSkillPackage package = PresetSkills.All.Single(item => item.Id == "computer-use");
            string target = Path.Combine(_userSkills, "computer-use");
            Directory.CreateDirectory(target);
            File.WriteAllText(
                Path.Combine(target, "SKILL.md"),
                "---\nname: computer-use\ndescription: 用户自己写的同名技能。\n---\n",
                new UTF8Encoding(false));

            var installer = new PresetSkillInstaller(_userSkills);
            Assert.False(installer.RemoveManaged(package));
            Assert.True(Directory.Exists(target));
        }

        private static byte[] ReadResource(string name)
        {
            using (Stream stream = typeof(PresetSkillInstaller).Assembly.GetManifestResourceStream(name))
            {
                Assert.True(stream != null, "缺少资源：" + name);
                using (var buffer = new MemoryStream())
                {
                    stream.CopyTo(buffer);
                    return buffer.ToArray();
                }
            }
        }
    }
}
